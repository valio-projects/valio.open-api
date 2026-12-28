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

/// <summary>Builds validation of the native request before serialization.</summary>
internal sealed partial class UEValidationAstBuilder
{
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
                    parameter.Constraints, value, path, [], json: false, parameterGroup: group))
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
    /// <param name="parameterGroup">The native HTTP parameter group, or null for a body or model member.</param>
    /// <returns>Presence guards followed by the applicable type checks.</returns>
    /// <exception cref="NotSupportedException">A field or constraint cannot be represented by the Unreal runtime.</exception>
    private IEnumerable<StatementNode> RequestFieldChecks(IrType schema, bool required,
        IrPropertyConstraints? constraints, MemberAccessExpressionNode field, string path, HashSet<string> ancestors,
        int depth = 0, bool json = true, string? wireName = null, string? parameterGroup = null)
    {
        var presence = Presence(field, schema, required, wireName);
        if (presence != null)
        {
            if (required && !UETypeMapper.IsOptional(schema) || parameterGroup == "Route")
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
        var type = UETypeMapper.ValueType(schema);
        var values = new List<StatementNode>();
        if (parameterGroup == "Route" && type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.ByteArray })
            values.Add(InvalidField(Invoke(field, "IsEmpty"), path + ".empty"));
        if (parameterGroup != null && type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.ByteArray })
            values.AddRange(EncodedByteChecks(field, parameterGroup, constraints ?? schema.Constraints ?? type.Constraints, path));
        else
            values.AddRange(RequestValueChecks(schema, constraints, field, path, ancestors, depth, json));
        foreach (var guard in WhenSupplied(presence, values))
            yield return guard;
    }

    /// <summary>Validates the Base64 text sent as an HTTP parameter before URL escaping or header insertion.</summary>
    /// <param name="field">The reflected byte buffer consumed by the request writer.</param>
    /// <param name="group">The native location that distinguishes same-named path, query and header arguments.</param>
    /// <param name="constraints">Length and pattern rules for the encoded text.</param>
    /// <param name="path">The static diagnostic path using the original parameter name.</param>
    /// <returns>One shared encoded value followed by its string checks, or no statements for an unconstrained buffer.</returns>
    /// <exception cref="NotSupportedException">A pattern cannot be embedded in the generated source.</exception>
    private IEnumerable<StatementNode> EncodedByteChecks(MemberAccessExpressionNode field, string group,
        IrPropertyConstraints? constraints, string path)
    {
        var encoded = Id($"Encoded{group}_{field.Member.Name}");
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var checks = Rules(text, encoded, constraints).ToArray();
        if (checks.Length == 0)
            yield break;

        yield return new VariableDeclarationStatementNode(encoded.Identifier,
            new CppQualifiedTypeNode(new SimpleTypeNode(new("FString")), isConst: true), UEApiAstBuilder.EncodeBytes(field));
        foreach (var (test, reason) in checks)
            yield return InvalidField(test, path + "." + reason);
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
        constraints ??= schema.Constraints ?? type.Constraints;
        if (UETypeMapper.UsesJsonValue(schema, element))
        {
            if (!element && constraints is null && type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Any or IrPrimitiveKind.Null })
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
            foreach (var check in ValueChecks(schema, constraints, dom, path, ancestors, GuardTarget.Diagnostic))
                yield return check;
            yield break;
        }
        if (type is IrPrimitiveType primitive)
        {
            if (!json && IrTypeQueries.IsFileOrBinary(type))
            {
                foreach (var check in BinaryChecks(constraints, value, path, GuardTarget.Diagnostic))
                    yield return check;
            }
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
            foreach (var guard in CollectionChecks(constraints, value, type is IrArrayType, path, GuardTarget.Diagnostic))
                yield return guard;
            var item = Id("RequestItem" + depth);
            var elementType = type is IrArrayType array ? array.ElementType : ((IrDictionaryType)type).ValueType;
            ExpressionNode access = type is IrArrayType ? item : Member(item, "Value");
            var checks = RequestValueChecks(elementType, elementType.Constraints, access,
                path + (type is IrArrayType ? "[]" : "{}"), ancestors, depth + 1, json, element: true).ToList();
            if (checks.Count > 0)
                yield return new ForEachStatementNode(item.Identifier, value, new BlockNode(checks));
            yield break;
        }
        if (type is IrModelReference enumRef && mapper.DocumentContext.EnumsByName.TryGetValue(enumRef.ModelName, out var enumeration))
        {
            var ordinal = new CastExpressionNode(new SimpleTypeNode(new("uint8")), value);
            yield return InvalidField(new BinaryExpressionNode(ordinal, BinaryOperator.GreaterThanOrEqual,
                Number(enumeration.Values.Count)), path + ".enum_value");
            if (constraints is not null)
            {
                var numeric = enumeration.BaseType == IrEnumBaseType.Integer;
                var wire = UEApiAstBuilder.EnumWireValue(enumeration, value, naming,
                    entry => numeric ? Number(UETypeMapper.EnumNumber(entry)) : Text(UETypeMapper.EnumText(entry)),
                    numeric ? Number(0) : Text(string.Empty));
                ExpressionNode literal = numeric ? new CastExpressionNode(new SimpleTypeNode(new("int64")), wire)
                    : new CallExpressionNode(Id("FString"), [wire]);
                var scalar = new IrPrimitiveType { PrimitiveKind = numeric ? IrPrimitiveKind.Long : IrPrimitiveKind.String };
                foreach (var (test, reason) in Rules(scalar, literal, constraints))
                    yield return InvalidField(test, path + "." + reason);
            }
            yield break;
        }
        if (type is not IrModelReference reference
            || !mapper.DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var model)
            || !ancestors.Add(model.Name))
            yield break;
        var properties = mapper.ResolveProperties(IrInheritancePlan.FlattenProperties(model, mapper.DocumentContext.ModelsByName));
        foreach (var limits in ModelLimits(model, constraints))
        {
            var count = SuppliedPropertyCount(value, properties);
            foreach (var guard in SizeChecks(limits, count, array: false, path, GuardTarget.Diagnostic))
                yield return guard;
        }
        foreach (var field in properties)
        {
            var member = Member(value, naming.PropertyName(field.Name));
            foreach (var check in RequestFieldChecks(field.Type, field.IsRequired, field.Constraints, member,
                path + "." + field.OriginalName, ancestors, depth, json, field.OriginalName))
                yield return check;
        }
        ancestors.Remove(model.Name);
    }

    /// <summary>Keeps independent object-size limits from references, declarations and flattened parent models.</summary>
    /// <param name="model">The ordinary reflected model being validated.</param>
    /// <param name="local">The constraints attached at the use site.</param>
    /// <returns>Each distinct object-size rule in local-to-parent order.</returns>
    private HashSet<IrPropertyConstraints> ModelLimits(IrModel model, IrPropertyConstraints? local)
    {
        var limits = new HashSet<IrPropertyConstraints>();
        if (local is { MinProperties: not null } or { MaxProperties: not null })
            limits.Add(local);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<IrModel>();
        pending.Push(model);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current.Name))
                continue;
            if (current.Constraints is { MinProperties: not null } or { MaxProperties: not null })
                limits.Add(current.Constraints);
            if (current.Composition is not { Kind: IrCompositionKind.AllOf } composition)
                continue;
            foreach (var reference in composition.Types.OfType<IrModelReference>())
            {
                if (reference.Constraints is { MinProperties: not null } or { MaxProperties: not null })
                    limits.Add(reference.Constraints);
                if (mapper.DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var parent))
                    pending.Push(parent);
            }
        }
        return limits;
    }

    /// <summary>Counts emitted model keys, including explicit nulls, without serializing the object twice.</summary>
    /// <param name="value">The request model or native array element.</param>
    /// <param name="properties">The model's declared and inherited properties.</param>
    /// <returns>The number of present JSON members.</returns>
    private ExpressionNode SuppliedPropertyCount(ExpressionNode value, IReadOnlyList<IrProperty> properties)
    {
        ExpressionNode? optional = null;
        var required = 0;
        foreach (var property in properties)
        {
            if (property.IsRequired && !UETypeMapper.IsOptional(property.Type))
            {
                required++;
                continue;
            }
            var field = Member(value, naming.PropertyName(property.Name));
            var state = Presence(field, property.Type, property.IsRequired, property.OriginalName)!;
            var item = new ConditionalExpressionNode(IsState(state, "Missing"), Number(0), Number(1));
            optional = optional is null ? item : new BinaryExpressionNode(optional, BinaryOperator.Add, item);
        }
        return optional is null ? Number(required) : new BinaryExpressionNode(Number(required), BinaryOperator.Add, optional);
    }

    /// <summary>Validates array size and uniqueness or the number of keys in a JSON object or native map.</summary>
    /// <param name="constraints">Limits for this collection.</param>
    /// <param name="value">The native container, JSON array pointer or JSON object pointer.</param>
    /// <param name="array">Whether the collection contains positional values.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <param name="dom">Whether the value is stored as a JSON pointer.</param>
    /// <returns>Applicable collection guards in their evaluation order.</returns>
    private IEnumerable<StatementNode> CollectionChecks(IrPropertyConstraints? constraints, ExpressionNode value, bool array,
        string path, GuardTarget target, bool dom = false)
    {
        if (constraints is null)
            yield break;
        ExpressionNode items = !dom ? value : array
            ? new CallExpressionNode(Member(value, "AsArray", arrow: true))
            : Member(value, "Values", arrow: true);
        foreach (var check in SizeChecks(constraints, Invoke(items, "Num"), array, path, target))
            yield return check;
        if (!array || constraints.UniqueItems != true)
            yield break;
        var unique = Member(Id("FValIOJsonSerializer"), "HasUniqueItems", scope: true);
        var arguments = new List<ExpressionNode>();
        if (dom)
            arguments.Add(value);
        else
        {
            var member = (MemberAccessExpressionNode)value;
            arguments.Add(new CallExpressionNode(Id("FindFProperty"),
                [Invoke(member.Object, "StaticStruct"), Text(member.Member.Name)],
                genericTypeArgument: new SimpleTypeNode(new("FProperty"))));
            arguments.Add(new UnaryExpressionNode(UnaryOperator.AddressOf, value));
        }
        var enabled = mapper.Rules.Reference(constraints, UEFieldRule.UniqueItems, Boolean(true));
        var uniqueCheck = FailedValue(target, Not(new CallExpressionNode(unique, arguments)), path + ".unique_items");
        yield return enabled is LiteralExpressionNode { Value: true }
            ? uniqueCheck : new IfStatementNode(enabled, new BlockNode([uniqueCheck]));
    }

    /// <summary>Applies independent lower and upper size limits to the effective wire collection.</summary>
    /// <param name="constraints">Limits for this collection.</param>
    /// <param name="count">The number of entries sent or received.</param>
    /// <param name="array">Whether item limits apply instead of object key limits.</param>
    /// <param name="path">The static diagnostic path.</param>
    /// <param name="target">The caller that handles an unsuccessful predicate.</param>
    /// <returns>Applicable collection size guards.</returns>
    private IEnumerable<StatementNode> SizeChecks(IrPropertyConstraints constraints, ExpressionNode count, bool array,
        string path, GuardTarget target)
    {
        if ((array ? constraints.MinItems : constraints.MinProperties) is { } min)
            yield return FailedValue(target, new BinaryExpressionNode(count, BinaryOperator.LessThan,
                mapper.Rules.Reference(constraints, array ? UEFieldRule.MinItems : UEFieldRule.MinProperties, Number(min))),
                path + (array ? ".min_items" : ".min_properties"));
        if ((array ? constraints.MaxItems : constraints.MaxProperties) is { } max)
            yield return FailedValue(target, new BinaryExpressionNode(count, BinaryOperator.GreaterThan,
                mapper.Rules.Reference(constraints, array ? UEFieldRule.MaxItems : UEFieldRule.MaxProperties, Number(max))),
                path + (array ? ".max_items" : ".max_properties"));
    }
}
