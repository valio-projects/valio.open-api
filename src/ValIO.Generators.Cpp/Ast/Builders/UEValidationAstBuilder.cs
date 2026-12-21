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
/// <param name="library">The operation's unique symbol prefix, including in Unreal unity builds.</param>
internal sealed class UEValidationAstBuilder(UETypeMapper mapper, UENamingConvention naming, string library)
{
    /// <summary>Determines the early return used by a JSON predicate.</summary>
    private enum GuardTarget
    {
        /// <summary>The request validator returns a static diagnostic.</summary>
        Request,
        /// <summary>The response parser returns its typed failure.</summary>
        Response,
        /// <summary>A schema alternative returns false without mutating the caller's result.</summary>
        Alternative
    }

    /// <summary>Reuses equal branch predicates within one endpoint while retaining all oneOf occurrences.</summary>
    private readonly List<(IrType Schema, IdentifierExpressionNode Name)> _schemas = [];
    /// <summary>Orders matchers after their dependencies.</summary>
    private readonly List<CppFreeFunctionNode> _definitions = [];
    /// <summary>Declares recursive matchers before their first use.</summary>
    private readonly Dictionary<string, CppFreeFunctionNode> _forwards = new(StringComparer.Ordinal);

    /// <summary>Gets the endpoint's file-local JSON predicates in dependency order.</summary>
    /// <value>Only the functions actually referenced by request and response validators.</value>
    public IReadOnlyList<AstNode> Matchers => [.. _forwards.Values, .. _definitions];

    /// <summary>Indicates that at least one predicate uses an OpenAPI string pattern.</summary>
    /// <value>True when the source needs Unreal's regular expression and internationalization headers.</value>
    public bool UsesPattern { get; private set; }

    /// <summary>Builds checks before the HTTP request is created or any argument is serialized.</summary>
    /// <param name="operation">The operation being sent.</param>
    /// <param name="grouped">Whether the generated parameters use nested location structs.</param>
    /// <returns>One independently debuggable branch per applicable constraint.</returns>
    /// <exception cref="NotSupportedException">A field cannot be represented by the Unreal runtime.</exception>
    public IEnumerable<StatementNode> RequestChecks(IrOperation operation, bool grouped)
    {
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
                foreach (var check in RequestFieldChecks(parameter.Type, parameter.IsRequired,
                    parameter.Constraints, value, path, [], json: false))
                    yield return check;
            }
        }

        if (operation.RequestBody is not { } body)
            yield break;

        var payload = Member(Id("Params"), grouped && body.IsForm ? "Form" : "Body");
        foreach (var check in RequestFieldChecks(body.Type, body.IsRequired, body.Type.Constraints,
            payload, "request.body", [], json: UEApiAstBuilder.IsJsonBody(body)))
            yield return check;
    }

    /// <summary>Resolves the optional companion and a dynamic value's own state.</summary>
    /// <param name="field">The reflected member whose sibling can carry presence.</param>
    /// <param name="type">The declared schema with its wrappers.</param>
    /// <param name="required">Whether the containing contract requires this member.</param>
    /// <param name="wireName">The model property's original wire name, omitted for endpoint arguments.</param>
    /// <returns>The effective presence expression, or null for a mandatory native value.</returns>
    /// <exception cref="NotSupportedException">A presence companion cannot encode the supplied schema field.</exception>
    public static ExpressionNode? Presence(MemberAccessExpressionNode field, IrType type, bool required, string? wireName = null)
    {
        var name = UETypeMapper.PresenceName(field.Member.Name, type, required, wireName);
        var companion = name is null ? null : Member(field.Object, name);
        if (!UETypeMapper.UsesJsonValue(type))
            return companion;
        var inferred = new ConditionalExpressionNode(Invoke(field, "IsSet"),
            new ConditionalExpressionNode(Invoke(field, "IsNull"), State("Null"), State("Value")), State("Missing"));
        return companion is null ? inferred : new ConditionalExpressionNode(IsState(companion, "Auto"), inferred, companion);
    }

    /// <summary>References a reflected presence value without relying on its numeric ordinal.</summary>
    /// <param name="name">The runtime enum member name.</param>
    /// <returns>The qualified enum member.</returns>
    private static MemberAccessExpressionNode State(string name) => Member(Id("EValIOFieldPresence"), name, scope: true);

    /// <summary>Compares a companion field with the selected presence state.</summary>
    /// <param name="presence">The field or resolved dynamic state.</param>
    /// <param name="name">The state being checked.</param>
    /// <param name="equal">Whether the check expects equality.</param>
    /// <returns>The comparison expression.</returns>
    private static BinaryExpressionNode IsState(ExpressionNode presence, string name, bool equal = true) =>
        new(presence, equal ? BinaryOperator.Equal : BinaryOperator.NotEqual, State(name));

    /// <summary>Skips omitted fields and keeps explicit null distinct from the native zero value.</summary>
    /// <param name="state">The presence expression, or null for an unconditionally present field.</param>
    /// <param name="values">Statements applied to a supplied non-null value.</param>
    /// <param name="nulls">Optional statements for a supplied null.</param>
    /// <returns>The guarded statements, preserving the original order.</returns>
    public static IReadOnlyList<StatementNode> WhenSupplied(ExpressionNode? state, IReadOnlyList<StatementNode> values,
        IReadOnlyList<StatementNode>? nulls = null)
    {
        if (state is null || values.Count == 0 && nulls is null)
            return values;
        var dispatch = new IfStatementNode(IsState(state, "Null", equal: false),
            new BlockNode(values), nulls is null ? null : new BlockNode(nulls));
        return [new IfStatementNode(IsState(state, "Missing", equal: false), new BlockNode([dispatch]))];
    }

    /// <summary>Separates presence constraints from validation of supplied values.</summary>
    /// <param name="schema">The member type, including nullability and optionality.</param>
    /// <param name="required">Whether the contract requires the member.</param>
    /// <param name="constraints">Limits from the enclosing property or parameter.</param>
    /// <param name="field">The native member expression.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="ancestors">Model names on the current branch.</param>
    /// <param name="depth">The number of enclosing containers.</param>
    /// <param name="json">Whether this wire representation can encode an explicit null.</param>
    /// <param name="wireName">The model property's original wire name, omitted for endpoint arguments.</param>
    /// <returns>Presence guards followed by the applicable type checks.</returns>
    private IEnumerable<StatementNode> RequestFieldChecks(IrType schema, bool required,
        IrPropertyConstraints? constraints, MemberAccessExpressionNode field, string path, HashSet<string> ancestors,
        int depth = 0, bool json = true, string? wireName = null)
    {
        var presence = Presence(field, schema, required, wireName);
        if (presence != null)
        {
            if (required && !UETypeMapper.IsOptional(schema) || path.StartsWith("request.path.", StringComparison.Ordinal))
                yield return InvalidField(IsState(presence, "Missing"), path + ".missing");
            if (!json)
                yield return InvalidField(IsState(presence, "Null"), path + ".null_not_representable");
            else if (!UETypeMapper.IsNullable(schema))
                yield return InvalidField(IsState(presence, "Null"), path + ".null");
            if (UETypeMapper.ValueType(schema) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null })
            {
                yield return new IfStatementNode(IsState(presence, "Missing", equal: false), new BlockNode([
                    InvalidField(IsState(presence, "Null", equal: false), path + ".expected_null")
                ]));
                yield break;
            }
        }
        var values = RequestValueChecks(schema, constraints, field, path, ancestors, depth, json).ToList();
        foreach (var guard in WhenSupplied(presence, values))
            yield return guard;
    }

    /// <summary>Traverses nested request structs and containers, skipping branches with no applicable limits.</summary>
    /// <param name="schema">The request value's declared type.</param>
    /// <param name="constraints">Limits from the enclosing property or parameter.</param>
    /// <param name="value">The C++ expression for the value being checked.</param>
    /// <param name="path">The static diagnostic path, excluding dynamic map keys.</param>
    /// <param name="ancestors">Model names on the current branch to prevent recursive expansion.</param>
    /// <param name="depth">The number of enclosing containers, used to distinguish nested loop variables.</param>
    /// <param name="json">Whether this member is encoded in a JSON body.</param>
    /// <param name="element">Whether the current expression is an array element or dictionary value.</param>
    /// <returns>Distinct early returns for each applicable check.</returns>
    private IEnumerable<StatementNode> RequestValueChecks(IrType schema, IrPropertyConstraints? constraints,
        ExpressionNode value, string path, HashSet<string> ancestors, int depth, bool json, bool element = false)
    {
        var type = UETypeMapper.ValueType(schema);
        if (UETypeMapper.UsesJsonValue(schema, element))
        {
            if (!element && type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Any or IrPrimitiveKind.Null })
            {
                yield return InvalidField(Not(Invoke(value, "IsSet")), path + ".missing");
                yield return InvalidField(Invoke(value, "IsNull"), path + ".inconsistent_presence");
                yield break;
            }
            if (!json)
                yield return InvalidField(Invoke(value, "IsNull"), path + ".null_not_representable");
            var dom = Id("RequestJson" + depth);
            yield return new VariableDeclarationStatementNode(dom.Identifier,
                new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]), Invoke(value, "GetValue"));
            yield return InvalidField(Not(Invoke(dom, "IsValid")), path + ".missing");
            if (!element)
                yield return InvalidField(Invoke(value, "IsNull"), path + ".inconsistent_presence");
            foreach (var check in ValueChecks(schema, constraints, dom, path, ancestors, GuardTarget.Request))
                yield return check;
            yield break;
        }
        if (type is IrPrimitiveType primitive)
        {
            if (path.StartsWith("request.header.", StringComparison.Ordinal)
                && primitive.PrimitiveKind is IrPrimitiveKind.String or IrPrimitiveKind.Date or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime)
            {
                yield return InvalidField(Invoke(value, "Contains", Text("\r")), path + ".carriage_return");
                yield return InvalidField(Invoke(value, "Contains", Text("\n")), path + ".line_feed");
            }
            foreach (var (test, reason) in Rules(primitive, value, constraints))
                yield return InvalidField(test, path + "." + reason);
            yield break;
        }
        if (type is IrArrayType or IrDictionaryType)
        {
            var item = Id("RequestItem" + depth);
            var elementType = type is IrArrayType array ? array.ElementType : ((IrDictionaryType)type).ValueType;
            ExpressionNode access = type is IrArrayType ? item : Member(item, "Value");
            var checks = RequestValueChecks(elementType, elementType.Constraints, access,
                path + (type is IrArrayType ? "[]" : "{}"), ancestors, depth + 1, json, element: true).ToList();
            if (checks.Count > 0)
                yield return new ForEachStatementNode(item.Identifier, value, new BlockNode(checks));
            yield break;
        }
        if (type is not IrModelReference reference
            || !mapper.DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var model)
            || !ancestors.Add(model.Name))
            yield break;
        foreach (var field in mapper.ResolveProperties(IrInheritancePlan.FlattenProperties(model, mapper.DocumentContext.ModelsByName)))
        {
            var member = Member(value, naming.PropertyName(field.Name));
            foreach (var check in RequestFieldChecks(field.Type, field.IsRequired, field.Constraints, member,
                path + "." + field.OriginalName, ancestors, depth, json, field.OriginalName))
                yield return check;
        }
        ancestors.Remove(model.Name);
    }

    /// <summary>Returns a static schema diagnostic without allocating a DTO or copying user input.</summary>
    /// <param name="test">The failure predicate.</param>
    /// <param name="diagnostic">The fixed field path and failed check.</param>
    /// <returns>A branch returning a non-null diagnostic pointer from Validate.</returns>
    private static IfStatementNode InvalidField(ExpressionNode test, string diagnostic) =>
        new(test, new BlockNode([new ReturnStatementNode(Text(diagnostic))]));

    /// <summary>Turns the shared input validator's first diagnostic into a typed native failure.</summary>
    /// <param name="result">The operation result type.</param>
    /// <returns>An early return when the validation diagnostic is non-null.</returns>
    public static IfStatementNode ArgumentCheck(string result) => FailedSend(result, Id("InputError"), Id("InputError"));

    /// <summary>Detects an empty buffer produced when the runtime fails to serialize a JSON value.</summary>
    /// <param name="result">The operation's result type name.</param>
    /// <returns>A local failure before the client can send the request.</returns>
    public static IfStatementNode SerializationCheck(string result) => FailedSend(result,
        Invoke(Member(Id("Request"), "BodyBytes"), "IsEmpty"), Text("request.body.serialization"), serialization: true);

    /// <summary>Completes the same future returned by successful sends without dispatching invalid input.</summary>
    /// <param name="result">The operation result type.</param>
    /// <param name="test">The failure predicate.</param>
    /// <param name="diagnostic">The fixed field path and rule, excluding all supplied values.</param>
    /// <param name="serialization">Whether a built request supplies metadata for a serialization error.</param>
    /// <returns>A branch returning a fulfilled failure future.</returns>
    private static IfStatementNode FailedSend(string result, ExpressionNode test, ExpressionNode diagnostic, bool serialization = false)
    {
        var type = new SimpleTypeNode(new IdentifierNode(result));
        var promise = new CallExpressionNode(Id("MakeFulfilledPromise"), [Id("Invalid")], genericTypeArgument: type);
        var statements = new List<StatementNode>();
        if (!serialization)
        {
            statements.Add(new VariableDeclarationStatementNode(new("Meta"), new SimpleTypeNode(new("FValIORequestMeta")),
                new CppListInitializationNode([])));
            statements.Add(Assign(Member(Id("Meta"), "RequestId"), Id("RequestId")));
        }
        var failure = new CallExpressionNode(
            new MemberAccessExpressionNode(Id("FValIOResponse"), new("LocalFailure"), useScopeOperator: true),
            [serialization ? Member(Id("Request"), "Meta") : Id("Meta"),
                new MemberAccessExpressionNode(Id("EValIOErrorType"), new(serialization ? "SerializationError" : "InvalidRequest"),
                    useScopeOperator: true)]);
        statements.Add(new VariableDeclarationStatementNode(new("Invalid"), type, new CppListInitializationNode([])));
        statements.Add(Assign(Member(Id("Invalid"), "Response"), failure));
        statements.Add(Assign(Member(Id("Invalid"), "ValidationError"), diagnostic));
        statements.Add(new ReturnStatementNode(Invoke(promise, "GetFuture")));
        return new IfStatementNode(test, new BlockNode(statements));
    }

    /// <summary>Checks and decodes each declared response representation without exposing partial values.</summary>
    /// <param name="response">The schema for the body being decoded.</param>
    /// <param name="target">The destination property in the result struct.</param>
    /// <returns>The typed decoder or a direct assignment for raw bytes and text.</returns>
    /// <exception cref="NotSupportedException">The target type cannot be represented in a reflected property.</exception>
    public BlockNode ReadBody(IrResponse response, string target)
    {
        var destination = Member(Id("Out"), target);
        if (response.Type is null)
            return new BlockNode([Assign(destination, Invoke(Id("Response"), "GetBodyAsString"))]);
        var schema = UETypeMapper.ValueType(response.Type);
        var stateName = UETypeMapper.PresenceName(target, response.Type, required: true);
        var mediaType = response.ContentTypes.FirstOrDefault()?.Split(';', 2)[0].Trim();
        var text = schema is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Date
            or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime } && mediaType != null
            && (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                || mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase));
        if (text || schema is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File })
        {
            var raw = new List<StatementNode>();
            if (text && schema is IrPrimitiveType primitive)
            {
                var decoded = Id("DecodedText");
                raw.Add(new VariableDeclarationStatementNode(decoded.Identifier, mapper.MapType(schema),
                    Invoke(Id("Response"), "GetBodyAsString")));
                foreach (var (test, reason) in Rules(primitive, decoded, response.Type.Constraints))
                    raw.Add(FailedRead(test, "response." + target + "." + reason));
                raw.Add(Assign(destination, new CallExpressionNode(Id("MoveTemp"), [decoded])));
            }
            else
                raw.Add(Assign(destination, Member(Id("Response"), "BodyBytes")));
            if (stateName != null)
                raw.Add(Assign(Member(Id("Out"), stateName), State("Value")));
            return new BlockNode(raw);
        }
        if (stateName != null || schema is not IrModelReference reference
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
        var parse = Invoke(Id("Response"), "GetBodyAsJsonValue");
        var lookup = new CallExpressionNode(Id("FindFProperty"), [Invoke(Id("Out"), "StaticStruct"), Text(target)],
            genericTypeArgument: propertyType);
        var convert = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "JsonValueToProperty", scope: true),
            [value, property, new UnaryExpressionNode(UnaryOperator.AddressOf, Id("DecodedBody"))]);
        var stateName = UETypeMapper.PresenceName(target, schema, required: true);
        var statements = new List<StatementNode>();
        var empty = Invoke(Member(Id("Response"), "BodyBytes"), "IsEmpty");
        if (UETypeMapper.IsOptional(schema))
            statements.Add(new IfStatementNode(empty, new BlockNode([new ReturnStatementNode(Id("Out"))])));
        else
            statements.Add(FailedRead(empty, path + ".empty"));
        statements.Add(new VariableDeclarationStatementNode(value.Identifier,
            new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]), parse));
        statements.Add(FailedRead(Not(Invoke(value, "IsValid")), path + ".invalid_json"));
        if (stateName != null && UETypeMapper.IsNullable(schema))
        {
            var onNull = new List<StatementNode>();
            if (UETypeMapper.UsesJsonValue(schema))
                onNull.Add(Assign(Member(Id("Out"), target), new CallExpressionNode(Member(Id("FValIOJsonValue"), "Null", scope: true))));
            onNull.Add(Assign(Member(Id("Out"), stateName), State("Null")));
            onNull.Add(new ReturnStatementNode(Id("Out")));
            var isNull = new CallExpressionNode(Member(value, "IsNull", arrow: true));
            if (UETypeMapper.ValueType(schema) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null })
            {
                statements.Add(FailedRead(Not(isNull), path + ".expected_null"));
                statements.AddRange(onNull);
                return new BlockNode(statements);
            }
            statements.Add(new IfStatementNode(isNull, new BlockNode(onNull)));
        }
        statements.AddRange(ValueChecks(schema, schema.Constraints, value, path, new HashSet<string>(StringComparer.Ordinal)));
        statements.AddRange([
            new VariableDeclarationStatementNode(property.Identifier, new CppQualifiedTypeNode(propertyType, isPointer: true), lookup),
            FailedRead(Not(property), path + ".missing_property"),
            new VariableDeclarationStatementNode(new("DecodedBody"), mapper.MapType(schema), new CppListInitializationNode([])),
            FailedRead(Not(convert), path + ".conversion"),
            Assign(Member(Id("Out"), target), new CallExpressionNode(Id("MoveTemp"), [Id("DecodedBody")]))
        ]);
        if (stateName != null)
            statements.Add(Assign(Member(Id("Out"), stateName), State("Value")));
        return new BlockNode(statements);
    }

    /// <summary>Checks presence independently from nullability and traverses inherited properties in wire order.</summary>
    /// <param name="model">The schema of the current object.</param>
    /// <param name="json">The shared JSON object pointer.</param>
    /// <param name="path">The parent diagnostic path.</param>
    /// <param name="ancestors">Models already expanded on this branch, preventing infinite recursion.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <param name="ownedOnly">Whether composition branches already validate inherited properties separately.</param>
    /// <returns>The ordered field guards for the object.</returns>
    private IEnumerable<StatementNode> ObjectChecks(IrModel model, IdentifierExpressionNode json, string path, HashSet<string> ancestors,
        GuardTarget target = GuardTarget.Response, bool ownedOnly = false)
    {
        if (!ancestors.Add(model.Name))
            yield break;
        var index = 0;
        var properties = ownedOnly ? model.Properties : IrInheritancePlan.FlattenProperties(model, mapper.DocumentContext.ModelsByName);
        foreach (var property in mapper.ResolveProperties(properties))
        {
            var name = $"{json.Identifier.Name}Field{++index}";
            var field = Id(name);
            var fieldPath = path + "." + property.OriginalName;
            var present = Invoke(field, "IsValid");
            var required = property.IsRequired && !UETypeMapper.IsOptional(property.Type);
            var checks = ValueChecks(property.Type, property.Constraints, field, fieldPath, ancestors, target).ToList();
            if (checks.Count == 0 && !required)
                continue;

            yield return new VariableDeclarationStatementNode(new(name),
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]), isConst: true),
                new CallExpressionNode(Member(json, "TryGetField", arrow: true), [Text(property.OriginalName)]));
            if (required)
            {
                yield return FailedValue(target, Not(present), fieldPath + ".missing");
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
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <returns>Null and non-null checks for the current position.</returns>
    private IEnumerable<StatementNode> ValueChecks(IrType schema, IrPropertyConstraints? constraints,
        IdentifierExpressionNode field, string path, HashSet<string> ancestors, GuardTarget target = GuardTarget.Response)
    {
        var isNull = new CallExpressionNode(Member(field, "IsNull", arrow: true));
        var type = UETypeMapper.ValueType(schema);
        if (type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null })
        {
            yield return FailedValue(target, Not(isNull), path + ".expected_null");
            yield break;
        }
        var checks = FieldChecks(type, constraints, field, path, ancestors, target).ToList();
        if (UETypeMapper.IsNullable(schema))
        {
            if (checks.Count > 0)
                yield return new IfStatementNode(Not(isNull), new BlockNode(checks));
            yield break;
        }
        yield return FailedValue(target, isNull, path + ".null");
        foreach (var check in checks)
            yield return check;
    }

    /// <summary>Applies schema validation to a JSON value, with diagnostics for the current direction.</summary>
    /// <param name="type">The underlying non-nullable type.</param>
    /// <param name="constraints">The enclosing field's scalar constraints.</param>
    /// <param name="field">The validated JSON value pointer.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="ancestors">Models expanded on this branch.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <returns>Type, scalar constraint and nested object checks.</returns>
    private IEnumerable<StatementNode> FieldChecks(IrType type, IrPropertyConstraints? constraints,
        IdentifierExpressionNode field, string path, HashSet<string> ancestors, GuardTarget target)
    {
        if (type is IrUnionType or IrIntersectionType or UEVariantType)
        {
            var rule = type switch
            {
                IrIntersectionType or UEVariantType { Alternatives: IrIntersectionType } => ".all_of",
                IrUnionType { Kind: IrUnionKind.OneOf } or UEVariantType { Alternatives: IrUnionType { Kind: IrUnionKind.OneOf } } => ".one_of",
                _ => ".any_of"
            };
            yield return FailedValue(target, Not(Match(type, field)), path + rule);
            yield break;
        }
        if (type is IrModelReference enumRef && mapper.DocumentContext.EnumsByName.TryGetValue(enumRef.ModelName, out var declaration))
        {
            foreach (var check in EnumChecks(declaration, field, path, target))
                yield return check;
            yield break;
        }
        var kind = type switch
        {
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Uuid or IrPrimitiveKind.Date
                or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime or IrPrimitiveKind.ByteArray
                or IrPrimitiveKind.Binary or IrPrimitiveKind.File } => "String",
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number } => "Number",
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean } => "Boolean",
            IrArrayType => "Array",
            IrDictionaryType => "Object",
            IrModelReference reference when mapper.DocumentContext.ModelsByName.ContainsKey(reference.ModelName) => "Object",
            _ => null
        };
        if (kind is null)
            yield break;
        var mismatch = FailedValue(target, new BinaryExpressionNode(Member(field, "Type", arrow: true), BinaryOperator.NotEqual,
            Member(Id("EJson"), kind, scope: true)), path + ".expected_" + kind.ToLowerInvariant());
        if (kind == "Number" && type is IrPrimitiveType { AcceptsNumericString: true })
            yield return new IfStatementNode(new BinaryExpressionNode(Member(field, "Type", arrow: true), BinaryOperator.NotEqual,
                Member(Id("EJson"), "String", scope: true)), new BlockNode([mismatch]));
        else
            yield return mismatch;
        if (type is IrArrayType array)
        {
            var item = Id(field.Identifier.Name + "Item");
            var elements = new CallExpressionNode(Member(field, "AsArray", arrow: true));
            yield return new ForEachStatementNode(item.Identifier, elements, new BlockNode([
                FailedValue(target, Not(Invoke(item, "IsValid")), path + "[].invalid_value"),
                .. ValueChecks(array.ElementType, array.ElementType.Constraints, item, path + "[]", ancestors, target)
            ]));
        }
        if (type is IrModelReference or IrDictionaryType)
        {
            var json = Id(field.Identifier.Name + "Object");
            yield return new VariableDeclarationStatementNode(json.Identifier,
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonObject"))]), isConst: true),
                new CallExpressionNode(Member(field, "AsObject", arrow: true)));
            yield return FailedValue(target, Not(Invoke(json, "IsValid")), path + ".invalid_object");
            if (type is IrModelReference nested)
            {
                foreach (var check in ObjectChecks(mapper.DocumentContext.ModelsByName[nested.ModelName], json, path, ancestors, target))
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
                    FailedValue(target, Not(Invoke(item, "IsValid")), path + "{}.invalid_value"),
                    .. ValueChecks(dictionary.ValueType, dictionary.ValueType.Constraints, item, path + "{}", ancestors, target)
                ]));
            }
        }
        if (type is not IrPrimitiveType primitive || kind is not ("Number" or "String"))
            yield break;
        ExpressionNode value = new CallExpressionNode(Member(field, "As" + kind, arrow: true));
        if (primitive.PrimitiveKind == IrPrimitiveKind.Uuid)
        {
            var guid = Id(field.Identifier.Name + "Guid");
            yield return new VariableDeclarationStatementNode(guid.Identifier, mapper.MapType(primitive));
            var parsed = new CallExpressionNode(Member(Id("FGuid"), "ParseExact", scope: true),
                [value, Member(Id("EGuidFormats"), "DigitsWithHyphens", scope: true), guid]);
            yield return FailedValue(target, Not(parsed), path + ".invalid_guid");
        }
        if (primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long)
        {
            var integer = Id(field.Identifier.Name + "Integer");
            var unsigned = UETypeMapper.IsUInt64(primitive);
            var storage = unsigned ? new SimpleTypeNode(new("uint64"), isPrimitive: true) : mapper.MapType(primitive);
            yield return new VariableDeclarationStatementNode(integer.Identifier, storage);
            var method = unsigned ? "TryGetUInt64" : storage is SimpleTypeNode { Name.Name: "int64" } ? "TryGetInt64" : "TryGetInt32";
            var tryRead = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), method, scope: true), [field, integer]);
            yield return FailedValue(target, Not(tryRead), path + ".invalid_integer");
            value = integer;
        }
        if (primitive.PrimitiveKind == IrPrimitiveKind.Number)
        {
            var number = Id(field.Identifier.Name + "Number");
            yield return new VariableDeclarationStatementNode(number.Identifier, mapper.MapType(primitive));
            var tryRead = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "TryGetDouble", scope: true), [field, number]);
            yield return FailedValue(target, Not(tryRead), path + ".invalid_number");
            value = number;
        }
        foreach (var (test, reason) in Rules(primitive, value, constraints))
            yield return FailedValue(target, test, path + "." + reason);
    }

    /// <summary>Checks the declared enum literals directly, even when a dynamic branch has no native enum header.</summary>
    /// <param name="declaration">The schema's string or numeric enumeration.</param>
    /// <param name="field">The current JSON value.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <returns>A strict JSON type check followed by a wire value membership check.</returns>
    private static IEnumerable<StatementNode> EnumChecks(IrEnum declaration, IdentifierExpressionNode field, string path, GuardTarget target)
    {
        var numeric = declaration.BaseType == IrEnumBaseType.Integer;
        yield return FailedValue(target, new BinaryExpressionNode(Member(field, "Type", arrow: true), BinaryOperator.NotEqual,
            Member(Id("EJson"), numeric ? "Number" : "String", scope: true)), path + ".enum_type");
        var item = Id(field.Identifier.Name + "Enum");
        if (numeric)
        {
            yield return new VariableDeclarationStatementNode(item.Identifier, new SimpleTypeNode(new("int64")));
            var read = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "TryGetInt64", scope: true), [field, item]);
            yield return FailedValue(target, Not(read), path + ".invalid_integer");
        }
        else
            yield return new VariableDeclarationStatementNode(item.Identifier, new SimpleTypeNode(new("FString")),
                new CallExpressionNode(Member(field, "AsString", arrow: true)));
        ExpressionNode? excluded = null;
        foreach (var entry in declaration.Values)
        {
            ExpressionNode mismatch = numeric
                ? new BinaryExpressionNode(item, BinaryOperator.NotEqual, Number(Convert.ToInt64(entry.Value, CultureInfo.InvariantCulture)))
                : Not(Invoke(item, "Equals", Text(Convert.ToString(entry.Value, CultureInfo.InvariantCulture) ?? entry.Name),
                    Member(Id("ESearchCase"), "CaseSensitive", scope: true)));
            excluded = excluded is null ? mismatch : new BinaryExpressionNode(excluded, BinaryOperator.LogicalAnd, mismatch);
        }
        yield return FailedValue(target, excluded ?? Boolean(true), path + ".enum_value");
    }

    /// <summary>Shares a lossless DOM predicate between requests, responses and repeated alternatives.</summary>
    /// <param name="schema">The resolved branch or composition.</param>
    /// <param name="value">The JSON value to examine without conversion or mutation.</param>
    /// <returns>A call to the endpoint-local predicate.</returns>
    private CallExpressionNode Match(IrType schema, ExpressionNode value)
    {
        foreach (var (existing, symbol) in _schemas)
        {
            if (!existing.Equals(schema) && !IrTypeComparer.AreSemanticallyEqual(existing, schema, ignorePresence: false))
                continue;
            if (!_definitions.Any(definition => definition.Name.Name == symbol.Identifier.Name))
                _forwards.TryAdd(symbol.Identifier.Name, Matcher(symbol.Identifier, null));
            return new CallExpressionNode(symbol, [value]);
        }

        var name = Id(library + "Matches" + _schemas.Count);
        _schemas.Add((schema, name));
        var candidate = Id("Candidate");
        var statements = new List<StatementNode>
        {
            FailedValue(GuardTarget.Alternative, Not(Invoke(candidate, "IsValid")), string.Empty)
        };
        var concrete = UETypeMapper.ValueType(schema);
        if (concrete is IrUnionType or IrIntersectionType or UEVariantType)
        {
            statements.Add(new IfStatementNode(new CallExpressionNode(Member(candidate, "IsNull", arrow: true)),
                new BlockNode([new ReturnStatementNode(Boolean(UETypeMapper.IsNullable(schema)))])));
            statements.AddRange(CompositionChecks(concrete, candidate));
        }
        else
        {
            statements.AddRange(ValueChecks(schema, schema.Constraints, candidate, string.Empty, [], GuardTarget.Alternative));
            statements.Add(new ReturnStatementNode(Boolean(true)));
        }
        _definitions.Add(Matcher(name.Identifier, new BlockNode(statements)));
        return new CallExpressionNode(name, [value]);
    }

    /// <summary>Declares or defines one predicate using the identical JSON argument type.</summary>
    /// <param name="name">The unique operation-prefixed function name.</param>
    /// <param name="body">The predicate body, or null for a recursive forward declaration.</param>
    /// <returns>The file-local function declaration or definition.</returns>
    private static CppFreeFunctionNode Matcher(IdentifierNode name, BlockNode? body) =>
        new(name, new SimpleTypeNode(new("bool"), isPrimitive: true),
            [new CppParameterNode(new("Candidate"), new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]),
                isConst: true, isReference: true)], body, isDeclarationOnly: body is null);

    /// <summary>Combines independent structural predicates without coercing the original JSON value.</summary>
    /// <param name="type">A union, intersection or named discriminator schema.</param>
    /// <param name="candidate">The non-null JSON value being tested.</param>
    /// <returns>Common shape guards followed by the required match cardinality.</returns>
    private IEnumerable<StatementNode> CompositionChecks(IrType type, IdentifierExpressionNode candidate)
    {
        var variant = type as UEVariantType;
        var composition = variant?.Alternatives ?? type;
        var union = composition as IrUnionType;
        var alternatives = union?.Types ?? ((IrIntersectionType)composition).Types;
        var discriminator = union is null ? null : variant?.Model.Composition?.DiscriminatorPropertyName;
        var tagged = !string.IsNullOrEmpty(discriminator);
        if (variant is not null && (tagged || variant.Model.Properties.Count != 0))
        {
            yield return FailedValue(GuardTarget.Alternative, new BinaryExpressionNode(Member(candidate, "Type", arrow: true),
                BinaryOperator.NotEqual, Member(Id("EJson"), "Object", scope: true)), string.Empty);
            var obj = Id("VariantObject");
            yield return new VariableDeclarationStatementNode(obj.Identifier,
                new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonObject"))]),
                new CallExpressionNode(Member(candidate, "AsObject", arrow: true)));
            yield return FailedValue(GuardTarget.Alternative, Not(Invoke(obj, "IsValid")), string.Empty);
            foreach (var check in ObjectChecks(variant.Model, obj, string.Empty, [], GuardTarget.Alternative, ownedOnly: true))
                yield return check;
            if (tagged)
            {
                var tag = Id("TagValue");
                yield return new VariableDeclarationStatementNode(tag.Identifier,
                    new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]),
                    new CallExpressionNode(Member(obj, "TryGetField", arrow: true), [Text(discriminator!)]));
                yield return FailedValue(GuardTarget.Alternative, Not(Invoke(tag, "IsValid")), string.Empty);
                yield return FailedValue(GuardTarget.Alternative, new BinaryExpressionNode(Member(tag, "Type", arrow: true),
                    BinaryOperator.NotEqual, Member(Id("EJson"), "String", scope: true)), string.Empty);
                yield return new VariableDeclarationStatementNode(new("Tag"), new CppQualifiedTypeNode(new SimpleTypeNode(new("FString")), isConst: true),
                    new CallExpressionNode(Member(tag, "AsString", arrow: true)));
            }
        }

        var exclusive = union?.Kind == IrUnionKind.OneOf;
        ExpressionNode? matches = null;
        for (var index = 0; index < alternatives.Count; index++)
        {
            ExpressionNode test = Match(alternatives[index], candidate);
            if (tagged)
                test = new ConditionalExpressionNode(MatchesTag(variant!.Model.Composition!, index), test, Boolean(false));
            if (exclusive)
                test = new ConditionalExpressionNode(test, Number(1), Number(0));
            matches = matches is null ? test : new BinaryExpressionNode(matches,
                exclusive ? BinaryOperator.Add : union is null ? BinaryOperator.LogicalAnd : BinaryOperator.LogicalOr, test);
        }
        if (exclusive && matches != null)
        {
            yield return new VariableDeclarationStatementNode(new("Matches"), new SimpleTypeNode(new("int32")), matches);
            matches = new BinaryExpressionNode(Id("Matches"), BinaryOperator.Equal, Number(1));
        }
        yield return new ReturnStatementNode(matches ?? Boolean(union is null));
    }

    /// <summary>Tests the declared tag aliases, falling back to the component's original name.</summary>
    /// <param name="composition">The original named composition before alias expansion.</param>
    /// <param name="index">The branch position in declaration order.</param>
    /// <returns>The exact case-sensitive tag predicate.</returns>
    /// <exception cref="NotSupportedException">The discriminator points to an anonymous branch without a component identity.</exception>
    private ExpressionNode MatchesTag(IrComposition composition, int index)
    {
        var member = IrTypeQueries.UnwrapNullableOptional(composition.Types[index]);
        if (member is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null })
            return Boolean(false);
        if (member is not IrModelReference reference)
            throw new NotSupportedException("A discriminator requires named Unreal alternatives.");
        var aliases = composition.DiscriminatorMapping?.Where(item => item.Value == reference.ModelName)
            .Select(item => item.Key).Order(StringComparer.Ordinal).ToList() ?? [];
        if (aliases.Count == 0)
        {
            var name = mapper.DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var model)
                ? model.OriginalName : reference.OriginalModelName;
            if (composition.DiscriminatorMapping?.ContainsKey(name) != true)
                aliases.Add(name);
        }
        return TextMatch(Id("Tag"), aliases);
    }

    /// <summary>Builds a case-sensitive match over fixed wire strings from the schema.</summary>
    /// <param name="value">The wire value to test.</param>
    /// <param name="allowed">The declared literal values.</param>
    /// <returns>A short-circuit test that rejects an unknown value.</returns>
    private static ExpressionNode TextMatch(ExpressionNode value, IEnumerable<string> allowed)
    {
        ExpressionNode? result = null;
        foreach (var item in allowed)
        {
            var test = Invoke(value, "Equals", Text(item), Member(Id("ESearchCase"), "CaseSensitive", scope: true));
            result = result is null ? test : new BinaryExpressionNode(result, BinaryOperator.LogicalOr, test);
        }
        return result ?? Boolean(false);
    }

    /// <summary>Creates a native boolean constant for a predicate return.</summary>
    /// <param name="value">The predicate result.</param>
    /// <returns>The corresponding C++ literal.</returns>
    private static LiteralExpressionNode Boolean(bool value) => new(value, LiteralKind.Boolean);

    /// <summary>Routes a failed JSON value check to the caller's result type.</summary>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <param name="test">The failure predicate.</param>
    /// <param name="diagnostic">The static schema path and failed check.</param>
    /// <returns>A schema diagnostic for requests or a typed result for responses.</returns>
    private static IfStatementNode FailedValue(GuardTarget target, ExpressionNode test, string diagnostic) =>
        target switch
        {
            GuardTarget.Request => InvalidField(test, diagnostic),
            GuardTarget.Alternative => new IfStatementNode(test, new BlockNode([new ReturnStatementNode(Boolean(false))])),
            _ => FailedRead(test, diagnostic)
        };

    /// <summary>Applies integer wire ranges and rounds fractional schema limits without conversion to floating point.</summary>
    /// <param name="primitive">The integer schema and its declared format.</param>
    /// <param name="value">The reflected integer or losslessly parsed JSON token.</param>
    /// <param name="constraints">Additional bounds imposed by the schema.</param>
    /// <returns>Invalid range predicates, omitting bounds guaranteed by the storage type.</returns>
    private static IEnumerable<(ExpressionNode Test, string Reason)> IntegerRules(
        IrPrimitiveType primitive, ExpressionNode value, IrPropertyConstraints? constraints)
    {
        (decimal Min, decimal Max)? range = primitive.Format switch
        {
            "uint8" => (byte.MinValue, byte.MaxValue),
            "uint16" or "ushort" => (ushort.MinValue, ushort.MaxValue),
            "uint32" => (uint.MinValue, uint.MaxValue),
            "int8" or "sbyte" => (sbyte.MinValue, sbyte.MaxValue),
            "int16" or "short" => (short.MinValue, short.MaxValue),
            _ => null
        };
        if (range is { } narrow)
        {
            yield return (new BinaryExpressionNode(value, BinaryOperator.LessThan, Number(narrow.Min)), "format_minimum");
            yield return (new BinaryExpressionNode(value, BinaryOperator.GreaterThan, Number(narrow.Max)), "format_maximum");
        }
        if (constraints is null)
            yield break;
        (decimal min, decimal max) = range ?? (UETypeMapper.IsUInt64(primitive) ? (0m, (decimal)ulong.MaxValue)
            : primitive.PrimitiveKind == IrPrimitiveKind.Long ? (long.MinValue, long.MaxValue) : (int.MinValue, int.MaxValue));
        if (constraints.Min is { } minimum && minimum > min)
            yield return (minimum > max ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.LessThan,
                Number(decimal.Ceiling(minimum))), "minimum");
        if (constraints.Max is { } maximum && maximum < max)
            yield return (maximum < min ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.GreaterThan,
                Number(decimal.Floor(maximum))), "maximum");
        if (constraints.ExclusiveMin is { } lower && lower >= min)
            yield return (lower >= max ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual,
                Number(decimal.Floor(lower))), "exclusive_minimum");
        if (constraints.ExclusiveMax is { } upper && upper <= max)
            yield return (upper <= min ? Boolean(true) : new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual,
                Number(decimal.Ceiling(upper))), "exclusive_maximum");
    }

    /// <summary>Builds independent numeric and length comparisons shared by requests and responses.</summary>
    /// <param name="primitive">The primitive schema of the current value.</param>
    /// <param name="value">The typed expression to validate.</param>
    /// <param name="constraints">Field-level limits overriding the underlying schema limits.</param>
    /// <returns>Failure predicates paired with stable diagnostic suffixes.</returns>
    /// <exception cref="NotSupportedException">The schema pattern cannot be embedded as a C++ text literal.</exception>
    private IEnumerable<(ExpressionNode Test, string Reason)> Rules(
        IrPrimitiveType primitive, ExpressionNode value, IrPropertyConstraints? constraints)
    {
        constraints ??= primitive.Constraints;
        if (primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long)
        {
            foreach (var check in IntegerRules(primitive, value, constraints))
                yield return check;
            yield break;
        }
        if (primitive.PrimitiveKind == IrPrimitiveKind.Number)
            yield return (Not(new CallExpressionNode(Member(Id("FMath"), "IsFinite", scope: true), [value])), "non_finite");
        var format = primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.Date => "date",
            IrPrimitiveKind.DateTime => "date-time",
            IrPrimitiveKind.Time => "time",
            IrPrimitiveKind.String => primitive.Format?.Trim().ToLowerInvariant(),
            _ => null
        };
        if (format is "date" or "date-time" or "time" or "timespan" or "duration" or "time-span")
            yield return (Not(new CallExpressionNode(Member(Id("FValIOTemporal"), "IsValid", scope: true), [value, Text(format)])),
                "invalid_" + format.Replace('-', '_'));
        if (constraints is null)
            yield break;
        if (primitive.PrimitiveKind == IrPrimitiveKind.Number)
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
            if (constraints.Pattern is { Length: > 0 } pattern)
            {
                if (pattern.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
                    throw new NotSupportedException("Unreal requires escaped control characters in OpenAPI patterns.");
                UsesPattern = true;
                yield return (new BinaryExpressionNode(Not(Id("UE_ENABLE_ICU")), BinaryOperator.LogicalOr,
                    Not(new CallExpressionNode(Member(Id("FInternationalization"), "IsAvailable", scope: true)))),
                    "pattern_unavailable");
                var compiled = new CallExpressionNode(Id("FRegexPattern"), [Text(pattern)]);
                var matcher = new CallExpressionNode(Id("FRegexMatcher"), [compiled, value]);
                yield return (Not(Invoke(matcher, "FindNext")), "pattern");
            }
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
    private static ExpressionNode Number(decimal value)
    {
        if (value == long.MinValue)
            return Id("MIN_int64");
        var literal = value.ToString(CultureInfo.InvariantCulture);
        if (value > long.MaxValue && value <= ulong.MaxValue && decimal.Truncate(value) == value)
            literal = value.ToString("0", CultureInfo.InvariantCulture) + "ULL";
        else if ((value < long.MinValue || value > ulong.MaxValue) && decimal.Truncate(value) == value)
            literal = value.ToString("0", CultureInfo.InvariantCulture) + ".0";
        return new LiteralExpressionNode(literal, LiteralKind.Number);
    }
}
