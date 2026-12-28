using System.Globalization;
using System.Text.RegularExpressions;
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

/// <summary>Traverses JSON properties, collections and schema alternatives.</summary>
internal sealed partial class UEValidationAstBuilder
{
    /// <summary>Keeps schema-derived names separate from C++ keywords, platform macros and fixed parser locals.</summary>
    private const string FieldPrefix = "JsonField";

    /// <summary>Reserves property names and their conversion temporaries together, including enclosing scopes.</summary>
    private readonly HashSet<string> _fieldLocals = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gives matcher declarations and calls the same return type so conditional locals can infer a Boolean result.</summary>
    private static readonly SimpleTypeNode MatcherResult = new(new("bool"), isPrimitive: true);

    /// <summary>Creates a bounded local that retains the readable start of the path and the current leaf or role.</summary>
    /// <remarks>
    /// Fixed root names such as CandidateObject belong to separate functions or blocks. Only user-derived paths
    /// need disambiguation, for example when a property named CountInteger follows the parsed integer Count.
    /// The builder is scoped to one endpoint and emits no new file-scope symbols in a unity build.
    /// </remarks>
    /// <param name="owner">The logical parent field or an existing root variable.</param>
    /// <param name="suffix">An ASCII property name or a conversion role such as Integer, Object or Item.</param>
    /// <returns>A declaration identifier shared by all subsequent references to the local.</returns>
    private IdentifierExpressionNode JsonLocal(string owner, string suffix)
    {
        const int stemLimit = 69; // Reserve eleven characters for an underscore and an int32 collision index.
        const int head = 24;
        const int tail = stemLimit - head - 1;
        var stem = owner + suffix;
        if (stem.Length > stemLimit)
            stem = string.Concat(stem.AsSpan(0, head).TrimEnd('_'), "_", stem.AsSpan(^tail..).TrimStart('_'));
        else if (!owner.StartsWith(FieldPrefix, StringComparison.Ordinal))
            return Id(stem);

        var name = stem;
        for (var index = 2; !_fieldLocals.Add(name); index++)
            name = stem + "_" + index.ToString(CultureInfo.InvariantCulture);
        return Id(name);
    }

    /// <summary>Checks presence independently from nullability and traverses inherited properties in wire order.</summary>
    /// <param name="model">The schema of the current object.</param>
    /// <param name="json">The shared JSON object pointer.</param>
    /// <param name="path">The parent diagnostic path.</param>
    /// <param name="ancestors">Models already expanded on this branch, preventing infinite recursion.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <param name="ownedOnly">Whether composition branches already validate inherited properties separately.</param>
    /// <param name="constraints">Limits attached at the model's use site.</param>
    /// <param name="parent">The field path before the temporary Object suffix, when validating a nested model.</param>
    /// <returns>The ordered field guards for the object.</returns>
    private IEnumerable<StatementNode> ObjectChecks(IrModel model, IdentifierExpressionNode json, string path, HashSet<string> ancestors,
        GuardTarget target = GuardTarget.Response, bool ownedOnly = false, IrPropertyConstraints? constraints = null,
        string? parent = null)
    {
        if (!ancestors.Add(model.Name))
            yield break;
        if (!ownedOnly)
        {
            foreach (var limits in ModelLimits(model, constraints))
            foreach (var check in CollectionChecks(limits, json, false, path, target, dom: true))
                yield return check;
        }
        var prefix = parent?.StartsWith(FieldPrefix, StringComparison.Ordinal) == true ? parent : FieldPrefix;
        var properties = ownedOnly ? model.Properties : IrInheritancePlan.FlattenProperties(model, mapper.DocumentContext.ModelsByName);
        foreach (var property in mapper.ResolveProperties(properties))
        {
            var segment = naming.PropertyName(Regex.Replace(property.Name, "[^a-zA-Z0-9_]+", "_"));
            var field = JsonLocal(prefix, segment.Length == 0 ? "Value" : segment);
            var fieldPath = path + "." + property.OriginalName;
            var present = Invoke(field, "IsValid");
            var required = property.IsRequired && !UETypeMapper.IsOptional(property.Type);
            var checks = ValueChecks(property.Type, property.Constraints, field, fieldPath, ancestors, target).ToList();
            if (checks.Count == 0 && !required)
                continue;

            yield return new VariableDeclarationStatementNode(field.Identifier,
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonValue"))]), isConst: true),
                new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "TryGetExactField", scope: true),
                    [json, Text(property.OriginalName)]));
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
        var checks = FieldChecks(type, constraints ?? schema.Constraints ?? type.Constraints, field, path, ancestors, target).ToList();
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
            var composition = type.Constraints is null && constraints != null ? type.WithConstraints(constraints) : type;
            yield return FailedValue(target, Not(Match(composition, field)), path + rule);
            yield break;
        }
        if (type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Any })
        {
            foreach (var check in DynamicChecks(constraints, field, path, target))
                yield return check;
            yield break;
        }
        var declaration = type switch
        {
            UEEnumType wire => wire.Declaration,
            IrModelReference reference => mapper.DocumentContext.EnumsByName.GetValueOrDefault(reference.ModelName),
            _ => null
        };
        if (declaration is not null)
        {
            foreach (var check in EnumChecks(declaration, field, constraints, path, target))
                yield return check;
            yield break;
        }
        if (type is IrModelReference nestedModel && ancestors.Contains(nestedModel.ModelName))
        {
            yield return FailedValue(target, Not(Match(type, field)), path + ".invalid_object");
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
            foreach (var check in CollectionChecks(constraints, field, true, path, target, dom: true))
                yield return check;
            var item = JsonLocal(field.Identifier.Name, "Item");
            var elements = new CallExpressionNode(Member(field, "AsArray", arrow: true));
            yield return new ForEachStatementNode(item.Identifier, elements, new BlockNode([
                FailedValue(target, Not(Invoke(item, "IsValid")), path + "[].invalid_value"),
                .. ValueChecks(array.ElementType, array.ElementType.Constraints, item, path + "[]", ancestors, target)
            ]));
        }
        if (type is IrModelReference or IrDictionaryType)
        {
            var json = JsonLocal(field.Identifier.Name, "Object");
            yield return new VariableDeclarationStatementNode(json.Identifier,
                new CppQualifiedTypeNode(new GenericTypeNode(new("TSharedPtr"), [new SimpleTypeNode(new("FJsonObject"))]), isConst: true),
                new CallExpressionNode(Member(field, "AsObject", arrow: true)));
            yield return FailedValue(target, Not(Invoke(json, "IsValid")), path + ".invalid_object");
            if (type is IrModelReference nested)
            {
                foreach (var check in ObjectChecks(mapper.DocumentContext.ModelsByName[nested.ModelName], json, path, ancestors,
                    target, constraints: constraints, parent: field.Identifier.Name))
                    yield return check;
            }
            else if (type is IrDictionaryType dictionary)
            {
                foreach (var check in CollectionChecks(constraints, json, false, path, target, dom: true))
                    yield return check;
                var pair = JsonLocal(field.Identifier.Name, "Pair");
                var item = JsonLocal(field.Identifier.Name, "Value");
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
            var guid = JsonLocal(field.Identifier.Name, "Guid");
            yield return new VariableDeclarationStatementNode(guid.Identifier, mapper.MapType(primitive));
            var parsed = new CallExpressionNode(Member(Id("FGuid"), "ParseExact", scope: true),
                [value, Member(Id("EGuidFormats"), "DigitsWithHyphens", scope: true), guid]);
            yield return FailedValue(target, Not(parsed), path + ".invalid_guid");
        }
        if (primitive.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long)
        {
            var integer = JsonLocal(field.Identifier.Name, "Integer");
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
            var number = JsonLocal(field.Identifier.Name, "Number");
            yield return new VariableDeclarationStatementNode(number.Identifier, mapper.MapType(primitive));
            var tryRead = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "TryGetDouble", scope: true), [field, number]);
            yield return FailedValue(target, Not(tryRead), path + ".invalid_number");
            value = number;
        }
        foreach (var (test, reason) in Rules(primitive, value, constraints, field))
            yield return FailedValue(target, test, path + "." + reason);
    }

    /// <summary>Applies constraints beside a composition only to the matching runtime JSON kind.</summary>
    /// <param name="constraints">Limits shared by all branches at this position.</param>
    /// <param name="field">The non-null JSON value being inspected.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <returns>Kind-specific checks without coercion of strings or integral JSON tokens.</returns>
    private IEnumerable<StatementNode> DynamicChecks(IrPropertyConstraints? constraints, IdentifierExpressionNode field,
        string path, GuardTarget target)
    {
        if (constraints is null)
            yield break;
        if (constraints.MinLength != null || constraints.MaxLength != null || constraints.Pattern?.Length > 0)
        {
            var text = new CallExpressionNode(Member(field, "AsString", arrow: true));
            var tests = Rules(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String }, text, constraints, field);
            yield return WhenKind(field, "String", tests.Select(check => FailedValue(target, check.Test, path + "." + check.Reason)));
        }
        if (constraints.MinItems != null || constraints.MaxItems != null || constraints.UniqueItems == true)
            yield return WhenKind(field, "Array", CollectionChecks(constraints, field, true, path, target, dom: true));
        if (constraints.MinProperties != null || constraints.MaxProperties != null)
        {
            var json = new CallExpressionNode(Member(field, "AsObject", arrow: true));
            yield return WhenKind(field, "Object", [
                FailedValue(target, Not(Invoke(json, "IsValid")), path + ".invalid_object"),
                .. CollectionChecks(constraints, json, false, path, target, dom: true)
            ]);
        }
        if (constraints.Min is null && constraints.Max is null && constraints.ExclusiveMin is null &&
            constraints.ExclusiveMax is null && constraints.MultipleOf is null)
            yield break;

        var fallback = new BlockNode(FieldChecks(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number },
            constraints, field, path, [], target).ToArray());
        foreach (var unsigned in new[] { true, false })
        {
            var numeric = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long, Format = unsigned ? "uint64" : "int64" };
            var role = unsigned ? "UnsignedValue" : "SignedValue";
            var local = field.Identifier.Name.StartsWith(FieldPrefix, StringComparison.Ordinal)
                ? JsonLocal(field.Identifier.Name, role) : Id(role);
            var read = new CallExpressionNode(Member(Id("FValIOJsonSerializer"), unsigned ? "TryGetUInt64" : "TryGetInt64",
                scope: true), [field, local]);
            var tests = Rules(numeric, local, constraints, field);
            fallback = new BlockNode([
                new VariableDeclarationStatementNode(local.Identifier, new SimpleTypeNode(new(unsigned ? "uint64" : "int64"))),
                new IfStatementNode(read, new BlockNode(tests.Select(check =>
                    FailedValue(target, check.Test, path + "." + check.Reason)).ToArray()), fallback)
            ]);
        }
        yield return WhenKind(field, "Number", fallback.Statements);
    }

    /// <summary>Restricts a group of shared constraints to the applicable JSON value kind.</summary>
    /// <param name="field">The inspected JSON value.</param>
    /// <param name="kind">The applicable EJson enumerator.</param>
    /// <param name="checks">Predicates for this value kind.</param>
    /// <returns>The guarded predicate group.</returns>
    private static IfStatementNode WhenKind(ExpressionNode field, string kind, IEnumerable<StatementNode> checks) =>
        new(new BinaryExpressionNode(Member(field, "Type", arrow: true), BinaryOperator.Equal,
            Member(Id("EJson"), kind, scope: true)), new BlockNode(checks.ToArray()));

    /// <summary>Checks the declared enum literals directly, even when a dynamic branch has no native enum header.</summary>
    /// <param name="declaration">The schema's string or numeric enumeration.</param>
    /// <param name="field">The current JSON value.</param>
    /// <param name="constraints">Additional bounds on wire values at the current position.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <returns>A strict JSON type check followed by a wire value membership check.</returns>
    private IEnumerable<StatementNode> EnumChecks(IrEnum declaration, IdentifierExpressionNode field,
        IrPropertyConstraints? constraints, string path, GuardTarget target)
    {
        var numeric = declaration.BaseType == IrEnumBaseType.Integer;
        yield return FailedValue(target, new BinaryExpressionNode(Member(field, "Type", arrow: true), BinaryOperator.NotEqual,
            Member(Id("EJson"), numeric ? "Number" : "String", scope: true)), path + ".enum_type");
        var item = JsonLocal(field.Identifier.Name, "Enum");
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
                ? new BinaryExpressionNode(item, BinaryOperator.NotEqual, Number(UETypeMapper.EnumNumber(entry)))
                : Not(Invoke(item, "Equals", Text(UETypeMapper.EnumText(entry)),
                    Member(Id("ESearchCase"), "CaseSensitive", scope: true)));
            excluded = excluded is null ? mismatch : new BinaryExpressionNode(excluded, BinaryOperator.LogicalAnd, mismatch);
        }
        yield return FailedValue(target, excluded ?? Boolean(true), path + ".enum_value");
        var type = new IrPrimitiveType { PrimitiveKind = numeric ? IrPrimitiveKind.Long : IrPrimitiveKind.String };
        foreach (var (test, reason) in Rules(type, item, constraints, field))
            yield return FailedValue(target, test, path + "." + reason);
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
            return new CallExpressionNode(symbol, [value], type: MatcherResult);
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
            statements.AddRange(DynamicChecks(schema.Constraints ?? concrete.Constraints, candidate, string.Empty, GuardTarget.Alternative));
            statements.AddRange(CompositionChecks(concrete, candidate));
        }
        else
        {
            statements.AddRange(ValueChecks(schema, schema.Constraints, candidate, string.Empty, [], GuardTarget.Alternative));
            statements.Add(new ReturnStatementNode(Boolean(true)));
        }
        _definitions.Add(Matcher(name.Identifier, UEConditionLocals.Rewrite(new BlockNode(statements))));
        return new CallExpressionNode(name, [value], type: MatcherResult);
    }

    /// <summary>Declares or defines one predicate using the identical JSON argument type.</summary>
    /// <param name="name">The unique operation-prefixed function name.</param>
    /// <param name="body">The predicate body, or null for a recursive forward declaration.</param>
    /// <returns>The file-local function declaration or definition.</returns>
    private static CppFreeFunctionNode Matcher(IdentifierNode name, BlockNode? body) =>
        new(name, MatcherResult,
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
                    new CallExpressionNode(Member(Id("FValIOJsonSerializer"), "TryGetExactField", scope: true),
                        [obj, Text(discriminator!)]));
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
            GuardTarget.Diagnostic => InvalidField(test, diagnostic),
            GuardTarget.Alternative => new IfStatementNode(test, new BlockNode([new ReturnStatementNode(Boolean(false))])),
            _ => FailedRead(test, diagnostic)
        };
}
