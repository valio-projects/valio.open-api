using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Services;

namespace ValIO.Generators.Cpp.Ast.Builders;

/// <summary>Builds separate Unreal guards whose diagnostics identify the schema location and failed rule.</summary>
/// <param name="mapper">The operation's type mapper and declaration indexes.</param>
/// <param name="naming">The field identifiers used by the generated parameter and model structs.</param>
internal sealed class UEValidationAstBuilder(UETypeMapper mapper, UENamingConvention naming)
{
    /// <summary>Builds checks before the HTTP request is created or any argument is serialized.</summary>
    /// <param name="operation">The operation being sent.</param>
    /// <param name="grouped">Whether the generated parameters use nested location structs.</param>
    /// <returns>One independently debuggable branch per applicable constraint.</returns>
    public IEnumerable<StatementNode> RequestChecks(IrOperation operation, bool grouped)
    {
        var result = naming.ResultStructName(operation.MethodName);
        foreach (var (group, location, parameters) in new[]
        {
            ("Route", "path", operation.PathParameters),
            ("Query", "query", operation.QueryParameters),
            ("Headers", "header", operation.HeaderParameters)
        })
        {
            ExpressionNode owner = grouped ? Member(Id("Params"), group) : Id("Params");
            foreach (var parameter in parameters)
            {
                var value = Member(owner, naming.PropertyName(parameter.Name));
                var path = "request." + location + "." + parameter.OriginalName;
                foreach (var check in RequestValueChecks(result, parameter.Type, parameter.Constraints, value, path, []))
                    yield return check;
            }
        }

        if (operation.RequestBody is not { } body || (!body.IsJson && !body.IsForm))
            yield break;

        var payload = Member(Id("Params"), grouped && body.IsForm ? "Form" : "Body");
        foreach (var check in RequestValueChecks(result, body.Type, body.Type.Constraints, payload, "request.body", []))
            yield return check;
    }

    /// <summary>Traverses nested request structs and containers, skipping branches with no applicable limits.</summary>
    /// <param name="result">The operation result returned on failure.</param>
    /// <param name="schema">The request value's declared type.</param>
    /// <param name="constraints">Limits from the enclosing property or parameter.</param>
    /// <param name="value">The C++ expression for the value being checked.</param>
    /// <param name="path">The static diagnostic path, excluding dynamic map keys.</param>
    /// <param name="ancestors">Model names on the current branch to prevent recursive expansion.</param>
    /// <param name="depth">The number of enclosing containers, used to distinguish nested loop variables.</param>
    /// <returns>Distinct early returns for each applicable check.</returns>
    private IEnumerable<StatementNode> RequestValueChecks(string result, IrType schema, IrPropertyConstraints? constraints,
        ExpressionNode value, string path, HashSet<string> ancestors, int depth = 0)
    {
        var type = IrTypeQueries.UnwrapNullableOptional(schema);
        if (type is IrPrimitiveType primitive)
        {
            if (path.StartsWith("request.header.", StringComparison.Ordinal)
                && primitive.PrimitiveKind is IrPrimitiveKind.String or IrPrimitiveKind.Date or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime)
            {
                yield return FailedSend(result, Invoke(value, "Contains", Text("\r")), path + ".carriage_return");
                yield return FailedSend(result, Invoke(value, "Contains", Text("\n")), path + ".line_feed");
            }
            foreach (var (test, reason) in Rules(primitive, value, constraints))
                yield return FailedSend(result, test, path + "." + reason);
            yield break;
        }
        if (type is IrArrayType or IrDictionaryType)
        {
            var item = Id("RequestItem" + depth);
            var element = type is IrArrayType array ? array.ElementType : ((IrDictionaryType)type).ValueType;
            ExpressionNode access = type is IrArrayType ? item : Member(item, "Value");
            var checks = RequestValueChecks(result, element, element.Constraints, access,
                path + (type is IrArrayType ? "[]" : "{}"), ancestors, depth + 1).ToList();
            if (checks.Count > 0)
                yield return new ForEachStatementNode(item.Identifier, value, new BlockNode(checks));
            yield break;
        }
        if (type is not IrModelReference reference
            || !mapper.DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var model)
            || !ancestors.Add(model.Name))
            yield break;
        foreach (var field in IrInheritancePlan.FlattenProperties(model, mapper.DocumentContext.ModelsByName))
        {
            var member = Member(value, naming.PropertyName(field.Name));
            foreach (var check in RequestValueChecks(result, field.Type, field.Constraints, member,
                path + "." + field.OriginalName, ancestors, depth))
                yield return check;
        }
        ancestors.Remove(model.Name);
    }

    /// <summary>Detects the empty buffer produced when the runtime fails to serialize a JSON struct.</summary>
    /// <param name="result">The operation's result type name.</param>
    /// <returns>A local failure before the client can send the request.</returns>
    public static IfStatementNode SerializationCheck(string result) => FailedSend(result,
        Invoke(Member(Id("Request"), "BodyBytes"), "IsEmpty"), "request.body.serialization");

    /// <summary>Completes the same future returned by successful sends without dispatching invalid input.</summary>
    /// <param name="result">The operation result type.</param>
    /// <param name="test">The failure predicate.</param>
    /// <param name="diagnostic">The fixed field path and rule, excluding all supplied values.</param>
    /// <returns>A branch returning a fulfilled failure future.</returns>
    private static IfStatementNode FailedSend(string result, ExpressionNode test, string diagnostic)
    {
        var type = new SimpleTypeNode(new IdentifierNode(result));
        var promise = new CallExpressionNode(Id("MakeFulfilledPromise"), [Id("Invalid")], genericTypeArgument: type);
        return new IfStatementNode(test, new BlockNode([
            new VariableDeclarationStatementNode(new("Invalid"), type, new CppListInitializationNode([])),
            Assign(Member(Id("Invalid"), "ValidationError"), Text(diagnostic)),
            new ReturnStatementNode(Invoke(promise, "GetFuture"))
        ]));
    }

    /// <summary>Checks and decodes each declared response representation without exposing partial values.</summary>
    /// <param name="response">The schema for the body being decoded.</param>
    /// <param name="target">The destination property in the result struct.</param>
    /// <returns>The typed decoder or a direct assignment for raw bytes and text.</returns>
    public BlockNode ReadBody(IrResponse response, string target)
    {
        var destination = Member(Id("Out"), target);
        if (response.Type is null || response.Type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String }
            && response.ContentTypes.FirstOrDefault()?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true)
            return new BlockNode([Assign(destination, Invoke(Id("Response"), "GetBodyAsString"))]);
        var schema = IrTypeQueries.UnwrapNullableOptional(response.Type);
        if (schema is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File })
            return new BlockNode([Assign(destination, Member(Id("Response"), "BodyBytes"))]);
        if (schema is not IrModelReference reference
            || !mapper.DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var model))
            return ReadProperty(response.Type, target);

        var type = mapper.MapType(reference);
        var path = "response." + target;
        var json = Id("JsonObject");
        var dto = Id("DecodedBody");
        var convert = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "JsonObjectToStruct", scope: true), [
            json, new CallExpressionNode(Member(new CppTypeExpressionNode(type), "StaticStruct", scope: true)),
            new UnaryExpressionNode(UnaryOperator.AddressOf, dto)
        ]);
        return new BlockNode([
            FailedRead(Invoke(Member(Id("Response"), "BodyBytes"), "IsEmpty"), path + ".empty"),
            new VariableDeclarationStatementNode(new("JsonObject"),
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonObject"))]), isConst: true),
                Invoke(Id("Response"), "GetBodyAsJson")),
            FailedRead(Not(Invoke(json, "IsValid")), path + ".invalid_json_object"),
            .. ObjectChecks(model, json, path, new HashSet<string>(StringComparer.Ordinal)),
            new VariableDeclarationStatementNode(new("DecodedBody"), type, new CppListInitializationNode([])),
            FailedRead(Not(convert), path + ".conversion"),
            Assign(destination, new CallExpressionNode(Id("MoveTemp"), [dto]))
        ]);
    }

    /// <summary>Reads scalar and collection roots through reflection without requiring a UStruct on the payload.</summary>
    /// <param name="schema">The response payload type.</param>
    /// <param name="target">The reflected result field that describes the target type.</param>
    /// <returns>The guarded property decoder with a separate temporary for conversion.</returns>
    private BlockNode ReadProperty(IrType schema, string target)
    {
        var path = "response." + target;
        var value = Id("JsonValue");
        var property = Id("BodyProperty");
        var propertyType = new SimpleTypeNode(new("FProperty"));
        var readerFactory = new CppTypeExpressionNode(new GenericTypeNode(new("TJsonReaderFactory"), []));
        var reader = new CallExpressionNode(Member(readerFactory, "Create", scope: true), [Invoke(Id("Response"), "GetBodyAsString")]);
        var parse = new CallExpressionNode(Member(Id("FJsonSerializer"), "Deserialize", scope: true), [reader, value]);
        var lookup = new CallExpressionNode(Id("FindFProperty"), [Invoke(Id("Out"), "StaticStruct"), Text(target)],
            genericTypeArgument: propertyType);
        var convert = new CallExpressionNode(Member(Id("FJsonObjectConverter"), "JsonValueToUProperty", scope: true),
            [value, property, new UnaryExpressionNode(UnaryOperator.AddressOf, Id("DecodedBody"))]);
        return new BlockNode([
            FailedRead(Invoke(Member(Id("Response"), "BodyBytes"), "IsEmpty"), path + ".empty"),
            new VariableDeclarationStatementNode(value.Identifier,
                new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))])),
            FailedRead(Not(parse), path + ".invalid_json"),
            FailedRead(Not(Invoke(value, "IsValid")), path + ".invalid_value"),
            .. ValueChecks(schema, schema.Constraints, value, path, new HashSet<string>(StringComparer.Ordinal)),
            new VariableDeclarationStatementNode(property.Identifier, new CppQualifiedTypeNode(propertyType, isPointer: true), lookup),
            FailedRead(Not(property), path + ".missing_property"),
            new VariableDeclarationStatementNode(new("DecodedBody"), mapper.MapType(schema), new CppListInitializationNode([])),
            FailedRead(Not(convert), path + ".conversion"),
            Assign(Member(Id("Out"), target), new CallExpressionNode(Id("MoveTemp"), [Id("DecodedBody")]))
        ]);
    }

    /// <summary>Checks presence independently from nullability and traverses inherited properties in wire order.</summary>
    /// <param name="model">The schema of the current object.</param>
    /// <param name="json">The shared JSON object pointer.</param>
    /// <param name="path">The parent diagnostic path.</param>
    /// <param name="ancestors">Models already expanded on this branch, preventing infinite recursion.</param>
    /// <returns>The ordered field guards for the object.</returns>
    private IEnumerable<StatementNode> ObjectChecks(IrModel model, IdentifierExpressionNode json, string path, HashSet<string> ancestors)
    {
        if (!ancestors.Add(model.Name))
            yield break;
        var index = 0;
        foreach (var property in IrInheritancePlan.FlattenProperties(model, mapper.DocumentContext.ModelsByName))
        {
            var name = $"{json.Identifier.Name}Field{++index}";
            var field = Id(name);
            var fieldPath = path + "." + property.OriginalName;
            var present = Invoke(field, "IsValid");
            var required = property.IsRequired && property.Type is not IrOptionalType;
            var checks = ValueChecks(property.Type, property.Constraints, field, fieldPath, ancestors).ToList();
            if (checks.Count == 0 && !required)
                continue;

            yield return new VariableDeclarationStatementNode(new(name),
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]), isConst: true),
                new CallExpressionNode(Member(json, "TryGetField", arrow: true), [Text(property.OriginalName)]));
            if (required)
            {
                yield return FailedRead(Not(present), fieldPath + ".missing");
                foreach (var check in checks)
                    yield return check;
            }
            else
                yield return new IfStatementNode(present, new BlockNode(checks));
        }
        ancestors.Remove(model.Name);
    }

    /// <summary>Distinguishes explicit null from an absent key at each level of the response.</summary>
    /// <param name="schema">The field or element type with its presence wrappers.</param>
    /// <param name="constraints">Limits on the scalar value.</param>
    /// <param name="field">The current JSON value pointer.</param>
    /// <param name="path">The path of this value in the response.</param>
    /// <param name="ancestors">The current traversal branch.</param>
    /// <returns>Null and non-null checks for the current position.</returns>
    private IEnumerable<StatementNode> ValueChecks(IrType schema, IrPropertyConstraints? constraints,
        IdentifierExpressionNode field, string path, HashSet<string> ancestors)
    {
        var isNull = new CallExpressionNode(Member(field, "IsNull", arrow: true));
        var checks = FieldChecks(IrTypeQueries.UnwrapNullableOptional(schema), constraints, field, path, ancestors).ToList();
        if (schema is IrNullableType or IrOptionalType { InnerType: IrNullableType })
        {
            if (checks.Count > 0)
                yield return new IfStatementNode(Not(isNull), new BlockNode(checks));
            yield break;
        }
        yield return FailedRead(isNull, path + ".null");
        foreach (var check in checks)
            yield return check;
    }

    /// <summary>Emits one type check before reading a value through the corresponding JSON accessor.</summary>
    /// <param name="type">The underlying non-nullable type.</param>
    /// <param name="constraints">The enclosing field's scalar constraints.</param>
    /// <param name="field">The validated JSON value pointer.</param>
    /// <param name="path">The path of this field in the response.</param>
    /// <param name="ancestors">The current traversal branch.</param>
    /// <returns>Type, scalar constraint and nested object checks.</returns>
    private IEnumerable<StatementNode> FieldChecks(
        IrType type, IrPropertyConstraints? constraints, IdentifierExpressionNode field, string path, HashSet<string> ancestors)
    {
        var kind = type switch
        {
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Uuid or IrPrimitiveKind.Date
                or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime } => "String",
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number,
                AcceptsNumericString: false } => "Number",
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean } => "Boolean",
            IrArrayType => "Array",
            IrDictionaryType => "Object",
            IrModelReference reference when mapper.DocumentContext.ModelsByName.ContainsKey(reference.ModelName) => "Object",
            _ => null
        };
        if (kind is null)
            yield break;
        yield return FailedRead(new BinaryExpressionNode(Member(field, "Type", arrow: true), BinaryOperator.NotEqual,
            Member(Id("EJson"), kind, scope: true)), path + ".expected_" + kind.ToLowerInvariant());
        if (type is IrArrayType array)
        {
            var item = Id(field.Identifier.Name + "Item");
            var elements = new CallExpressionNode(Member(field, "AsArray", arrow: true));
            yield return new ForEachStatementNode(item.Identifier, elements, new BlockNode([
                FailedRead(Not(Invoke(item, "IsValid")), path + "[].invalid_value"),
                .. ValueChecks(array.ElementType, array.ElementType.Constraints, item, path + "[]", ancestors)
            ]));
        }
        if (type is IrModelReference or IrDictionaryType)
        {
            var json = Id(field.Identifier.Name + "Object");
            yield return new VariableDeclarationStatementNode(json.Identifier,
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonObject"))]), isConst: true),
                new CallExpressionNode(Member(field, "AsObject", arrow: true)));
            yield return FailedRead(Not(Invoke(json, "IsValid")), path + ".invalid_object");
            if (type is IrModelReference nested)
            {
                foreach (var check in ObjectChecks(mapper.DocumentContext.ModelsByName[nested.ModelName], json, path, ancestors))
                    yield return check;
            }
            else if (type is IrDictionaryType dictionary)
            {
                var pair = Id(field.Identifier.Name + "Pair");
                var item = Id(field.Identifier.Name + "Value");
                yield return new ForEachStatementNode(pair.Identifier, Member(json, "Values", arrow: true), new BlockNode([
                    new VariableDeclarationStatementNode(item.Identifier,
                        new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]),
                            isConst: true, isReference: true), Member(pair, "Value")),
                    FailedRead(Not(Invoke(item, "IsValid")), path + "{}.invalid_value"),
                    .. ValueChecks(dictionary.ValueType, dictionary.ValueType.Constraints, item, path + "{}", ancestors)
                ]));
            }
        }
        if (type is not IrPrimitiveType primitive || kind is not ("Number" or "String"))
            yield break;
        var value = new CallExpressionNode(Member(field, "As" + kind, arrow: true));
        if (primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long)
        {
            var truncate = new CallExpressionNode(Member(Id("FMath"), "TruncToDouble", scope: true), [value]);
            yield return FailedRead(new BinaryExpressionNode(truncate, BinaryOperator.NotEqual, value), path + ".fractional");
            var integer = Id(field.Identifier.Name + "Integer");
            yield return new VariableDeclarationStatementNode(integer.Identifier, mapper.MapType(primitive));
            var tryRead = new CallExpressionNode(Member(field, "TryGetNumber", arrow: true), [integer]);
            yield return FailedRead(Not(tryRead), path + ".out_of_range");
        }
        foreach (var (test, reason) in Rules(primitive, value, constraints))
            yield return FailedRead(test, path + "." + reason);
    }

    /// <summary>Builds independent numeric and length comparisons shared by requests and responses.</summary>
    /// <param name="primitive">The primitive schema of the current value.</param>
    /// <param name="value">The typed expression to validate.</param>
    /// <param name="constraints">Field-level limits overriding the underlying schema limits.</param>
    /// <returns>Failure predicates paired with stable diagnostic suffixes.</returns>
    private static IEnumerable<(ExpressionNode Test, string Reason)> Rules(
        IrPrimitiveType primitive, ExpressionNode value, IrPropertyConstraints? constraints)
    {
        constraints ??= primitive.Constraints;
        if (primitive.PrimitiveKind == IrPrimitiveKind.Number)
            yield return (Not(new CallExpressionNode(Member(Id("FMath"), "IsFinite", scope: true), [value])), "non_finite");
        if (constraints is null)
            yield break;
        if (primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number)
        {
            if (constraints.Min is { } min)
                yield return (new BinaryExpressionNode(value, BinaryOperator.LessThan, Number(min)), "minimum");
            if (constraints.Max is { } max)
                yield return (new BinaryExpressionNode(value, BinaryOperator.GreaterThan, Number(max)), "maximum");
            if (constraints.ExclusiveMin is { } lower)
                yield return (new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual, Number(lower)), "exclusive_minimum");
            if (constraints.ExclusiveMax is { } upper)
                yield return (new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual, Number(upper)), "exclusive_maximum");
        }
        if (primitive.PrimitiveKind == IrPrimitiveKind.String)
        {
            var unicode = new CallExpressionNode(Id("FTCHARToUTF32"), [new UnaryExpressionNode(UnaryOperator.Dereference, value)]);
            var length = Invoke(unicode, "Length");
            if (constraints.MinLength is { } min)
                yield return (new BinaryExpressionNode(length, BinaryOperator.LessThan, Number(min)), "min_length");
            if (constraints.MaxLength is { } max)
                yield return (new BinaryExpressionNode(length, BinaryOperator.GreaterThan, Number(max)), "max_length");
        }
    }

    /// <summary>Preserves the raw response and transport error while identifying the exact failed check.</summary>
    /// <param name="test">The failure predicate.</param>
    /// <param name="diagnostic">The fixed schema path and rule.</param>
    /// <returns>A branch returning the operation result immediately.</returns>
    private static IfStatementNode FailedRead(ExpressionNode test, string diagnostic) =>
        new(test, new BlockNode([
            Assign(Member(Id("Out"), "ValidationError"), Text(diagnostic)),
            new ExpressionStatementNode(Invoke(Member(Id("Out"), "Response"), "MarkDeserializationError")),
            new ReturnStatementNode(Id("Out"))
        ]));

    /// <summary>Builds an identifier expression without embedding C++ syntax.</summary>
    /// <param name="name">The identifier spelling.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Selects a field or method through a value, shared pointer or class scope.</summary>
    /// <param name="owner">The receiver or class.</param>
    /// <param name="name">The member identifier.</param>
    /// <param name="arrow">Whether to dereference a pointer.</param>
    /// <param name="scope">Whether to select a static member.</param>
    /// <returns>The member reference.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode owner, string name, bool arrow = false, bool scope = false) =>
        new(owner, new IdentifierNode(name), useArrowOperator: arrow, useScopeOperator: scope);

    /// <summary>Invokes a member on a value.</summary>
    /// <param name="owner">The receiver expression.</param>
    /// <param name="name">The member identifier.</param>
    /// <param name="args">The arguments in source order.</param>
    /// <returns>The invocation.</returns>
    private static CallExpressionNode Invoke(ExpressionNode owner, string name, params ExpressionNode[] args) =>
        new(Member(owner, name), args);

    /// <summary>Assigns a value only after validation has completed.</summary>
    /// <param name="target">The writable destination.</param>
    /// <param name="value">The replacement value.</param>
    /// <returns>The assignment statement.</returns>
    private static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new ExpressionStatementNode(new BinaryExpressionNode(target, BinaryOperator.Assign, value, isAssignment: true));

    /// <summary>Negates an individual success predicate.</summary>
    /// <param name="value">The predicate.</param>
    /// <returns>Its logical negation.</returns>
    private static UnaryExpressionNode Not(ExpressionNode value) => new(UnaryOperator.LogicalNot, value);

    /// <summary>Wraps a wire name or diagnostic in the Unreal platform text macro.</summary>
    /// <param name="value">The unescaped constant.</param>
    /// <returns>The macro invocation containing a string literal.</returns>
    private static CallExpressionNode Text(string value) => new(Id("TEXT"), [new LiteralExpressionNode(value, LiteralKind.String)]);

    /// <summary>Formats a schema bound independently of the current generation culture.</summary>
    /// <param name="value">The numeric bound.</param>
    /// <returns>The C++ decimal literal.</returns>
    private static LiteralExpressionNode Number(decimal value) => new(value.ToString(CultureInfo.InvariantCulture), LiteralKind.Number);
}
