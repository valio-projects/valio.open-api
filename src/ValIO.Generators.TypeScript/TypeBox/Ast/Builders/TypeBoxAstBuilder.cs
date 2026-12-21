using System.Collections.Immutable;
using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Validation;

namespace ValIO.Generators.TypeScript.TypeBox.Ast.Builders;

/// <summary>
/// Builds TypeBox schema expression AST from IR types.
/// </summary>
/// <param name="uuidFormat">The configured UUID representation or null for the standard format.</param>
public sealed class TypeBoxAstBuilder(string? uuidFormat = null)
{
    /// <summary>The effective UUID mode used by schemas and their import discovery.</summary>
    private readonly string _uuidFormat = TypeScriptOptionIds.UuidFormat.Resolve(uuidFormat);

    /// <summary>Builds a named scalar or model schema with its complete composition.</summary>
    /// <param name="model">The model being validated.</param>
    /// <returns>The complete TypeBox schema, wrapped recursively when necessary.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is null.</exception>
    public ExpressionNode BuildSchemaFromIrModel(IrModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        ExpressionNode body;
        if (model.ScalarType is { } scalar)
            body = BuildSchemaFromIrType(scalar, model.Name, model.Constraints);
        else if (model.Composition != null && model.Composition.Types.Count > 0)
        {
            var expressions = model.Composition.Types
                .Select(type => BuildSchemaFromIrType(type, model.Name))
                .ToList();

            body = model.Composition.Kind switch
            {
                IrCompositionKind.AllOf => BuildIntersection(expressions),
                IrCompositionKind.OneOf => ExclusiveUnionAst.TypeBox(expressions),
                IrCompositionKind.AnyOf => BuildUnion(expressions),
                _ => BuildObjectSchema(model)
            };

            if (model.Properties.Count > 0)
                body = BuildIntersection([body, BuildObjectSchema(model)]);
            else
                body = ConstrainReference(body, model.Constraints);
        }
        else
        {
            body = BuildObjectSchema(model);
        }

        // Type.Recursive binds self references to the callback's This schema.
        if (IsSelfRecursive(model))
        {
            var arrow = new ArrowFunctionExpressionNode(
                ImmutableList.Create(
                    new ParameterDeclarationNode(new IdentifierNode("This"), type: null, isRequired: true)),
                body);
            return Call("Recursive", arrow);
        }
        return body;
    }

    /// <summary>Checks dependencies for direct references requiring Type.Recursive.</summary>
    /// <param name="model">The model being rendered.</param>
    /// <returns>True when a member or composition references the model itself.</returns>
    private static bool IsSelfRecursive(IrModel model)
    {
        var seen = new HashSet<IrType>();
        if (model.ScalarType is { } scalar && ReferencesSelf(scalar, model.Name, seen))
            return true;
        foreach (var property in model.Properties)
        {
            if (ReferencesSelf(property.Type, model.Name, seen))
                return true;
        }
        if (model.Composition != null)
        {
            foreach (var type in model.Composition.Types)
            {
                if (ReferencesSelf(type, model.Name, seen))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Identifies references bound to the current recursive callback.</summary>
    /// <param name="reference">The reference under inspection.</param>
    /// <param name="currentModelName">The model declaring the callback.</param>
    /// <returns>True when the reference must use the callback parameter.</returns>
    private static bool IsRecursiveSelfReference(IrModelReference reference, string? currentModelName) =>
        !string.IsNullOrEmpty(currentModelName)
        && string.Equals(reference.ModelName, currentModelName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Walks nested type shapes while avoiding repeated visits.</summary>
    /// <param name="type">The current type.</param>
    /// <param name="ownName">The enclosing model identifier.</param>
    /// <param name="seen">Previously visited types.</param>
    /// <returns>Whether a descendant references the enclosing model.</returns>
    private static bool ReferencesSelf(IrType type, string ownName, HashSet<IrType> seen)
    {
        if (!seen.Add(type)) return false;
        switch (type)
        {
            case IrModelReference m:
                return string.Equals(m.ModelName, ownName, StringComparison.OrdinalIgnoreCase);
            case IrArrayType a:
                return ReferencesSelf(a.ElementType, ownName, seen);
            case IrDictionaryType d:
                return ReferencesSelf(d.KeyType, ownName, seen) || ReferencesSelf(d.ValueType, ownName, seen);
            case IrNullableType n:
                return ReferencesSelf(n.InnerType, ownName, seen);
            case IrOptionalType o:
                return ReferencesSelf(o.InnerType, ownName, seen);
            case IrUnionType u:
                return u.Types.Any(t => ReferencesSelf(t, ownName, seen));
            case IrIntersectionType i:
                return i.Types.Any(t => ReferencesSelf(t, ownName, seen));
            default:
                return false;
        }
    }

    /// <summary>Reuses the generated enum values as TypeBox literals.</summary>
    /// <param name="enumModel">The enum declaration.</param>
    /// <returns>A union of the enum's wire values.</returns>
    /// <exception cref="ArgumentNullException">The declaration is null.</exception>
    public ExpressionNode BuildEnumSchema(IrEnum enumModel)
    {
        ArgumentNullException.ThrowIfNull(enumModel);

        var arrow = new ArrowFunctionExpressionNode(
            ImmutableList.Create(new ParameterDeclarationNode(new IdentifierNode("value"), type: null, isRequired: true)),
            Call("Literal", Id("value")));

        var mapCall = new CallExpressionNode(
            new MemberAccessExpressionNode(Id($"{enumModel.Name}Values"), new IdentifierNode("map")),
            ImmutableList.Create<ExpressionNode>(arrow));

        return Call("Union", mapCall);
    }

    /// <summary>Builds a schema preserving wrappers, constraints, and exact-one alternative semantics.</summary>
    /// <param name="irType">The IR type to validate.</param>
    /// <param name="currentModelName">The model for recursive self references.</param>
    /// <param name="constraints">Constraints on the current value.</param>
    /// <returns>The TypeBox schema expression.</returns>
    public ExpressionNode BuildSchemaFromIrType(
        IrType irType,
        string? currentModelName = null,
        IrPropertyConstraints? constraints = null)
    {
        constraints ??= irType.Constraints;
        if (irType.Constraints is { } local && constraints != null && !ValidationConstraints.Equivalent(local, constraints))
            return BuildIntersection([
                BuildSchemaFromIrType(irType, currentModelName),
                BuildSchemaFromIrType(irType.WithConstraints(null), currentModelName, constraints)
            ]);
        return irType switch
        {
            IrPrimitiveType primitive => BuildPrimitive(primitive, constraints),
            IrModelReference reference => ConstrainReference(IsRecursiveSelfReference(reference, currentModelName)
                ? Id("This")
                : Id($"{reference.ModelName}Schema"), constraints),
            IrArrayType array => BuildArray(BuildSchemaFromIrType(array.ElementType, currentModelName), constraints),
            IrDictionaryType dictionary => WithOptions("Record", ObjectOptions(constraints),
                BuildSchemaFromIrType(dictionary.KeyType, currentModelName), BuildSchemaFromIrType(dictionary.ValueType, currentModelName)),
            IrNullableType nullable => BuildUnion([
                BuildSchemaFromIrType(nullable.InnerType, currentModelName, constraints),
                Call("Null")
            ]),
            IrOptionalType optional => Call("Optional", BuildSchemaFromIrType(optional.InnerType, currentModelName, constraints)),
            IrUnionType union => union.Kind == IrUnionKind.OneOf
                ? ExclusiveUnionAst.TypeBox(union.Types.Select(type => BuildSchemaFromIrType(type, currentModelName, constraints)).ToArray())
                : BuildUnion(union.Types.Select(type => BuildSchemaFromIrType(type, currentModelName, constraints))),
            IrIntersectionType intersection => BuildIntersection(intersection.Types.Select(type => BuildSchemaFromIrType(type, currentModelName, constraints))),
            _ => Call("Unknown")
        };
    }

    /// <summary>Creates a model schema with object cardinality and field-level checks.</summary>
    /// <param name="model">The object or composed model.</param>
    /// <returns>The structural object schema.</returns>
    private ExpressionNode BuildObjectSchema(IrModel model)
    {
        var properties = model.Properties
            .Select(property => new PropertyAssignmentNode(
                name: new IdentifierNode(property.Name),
                value: BuildPropertySchema(property, model.Name)))
            .ToImmutableList();

        return WithOptions("Object", ObjectOptions(model.Constraints),
            new ObjectLiteralExpressionNode(properties, preferMultilineFormat: true));
    }

    /// <summary>Builds a schema for an operation's route, query or header parameters.</summary>
    /// <param name="parameters">The parameters in client declaration order.</param>
    /// <returns>The group schema with presence and value constraints.</returns>
    public ExpressionNode BuildObjectFromParameters(IReadOnlyList<IrParameter> parameters)
    {
        var properties = parameters
            .Select(parameter =>
            {
                // Thread the parameter's constraints so lengths/ranges/patterns are inlined into the schema
                // options, mirroring model-property schemas.
                var schema = BuildSchemaFromIrType(parameter.Type, currentModelName: null, constraints: parameter.Constraints);
                return new PropertyAssignmentNode(
                    name: new IdentifierNode(parameter.Name),
                    value: parameter.IsRequired ? schema : Call("Optional", schema));
            })
            .ToImmutableList();

        return Call("Object", new ObjectLiteralExpressionNode(properties, preferMultilineFormat: true));
    }

    /// <summary>Keeps optional presence separate from nullable values.</summary>
    /// <param name="property">The model field.</param>
    /// <param name="currentModelName">The owner used to bind self references.</param>
    /// <returns>The field's complete schema.</returns>
    private ExpressionNode BuildPropertySchema(IrProperty property, string currentModelName)
    {
        var expression = BuildSchemaFromIrType(property.Type, currentModelName, property.Constraints);
        return property.IsRequired ? expression : Call("Optional", expression);
    }

    /// <summary>Builds a primitive schema matching the generated runtime representation.</summary>
    /// <param name="primitive">The primitive IR kind and normalized wire format.</param>
    /// <param name="constraints">The primitive's value constraints.</param>
    /// <returns>The constrained primitive schema.</returns>
    private ExpressionNode BuildPrimitive(IrPrimitiveType primitive, IrPropertyConstraints? constraints)
    {
        return primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.String or IrPrimitiveKind.Date or IrPrimitiveKind.DateTime or
                IrPrimitiveKind.Time or IrPrimitiveKind.Uuid => BuildString(primitive, constraints),
            IrPrimitiveKind.Binary => TypeBoxInstanceAst.Build("Blob"),
            IrPrimitiveKind.File => TypeBoxInstanceAst.Build("File"),
            IrPrimitiveKind.ByteArray => Call("Uint8Array"),
            IrPrimitiveKind.Integer or IrPrimitiveKind.Long => BuildNumeric("Integer", constraints, primitive.Format),
            IrPrimitiveKind.Number => BuildNumeric("Number", constraints),
            IrPrimitiveKind.Boolean => Call("Boolean"),
            IrPrimitiveKind.Void => Call("Void"),
            IrPrimitiveKind.Null => Call("Null"),
            _ => ConstrainReference(Call("Unknown"), constraints)
        };
    }

    /// <summary>Constrains references and unknown values without excluding unrelated JSON kinds.</summary>
    /// <param name="value">An imported schema, recursive reference, composition or untyped value.</param>
    /// <param name="constraints">Sibling validation keywords.</param>
    /// <returns>The schema intersected with each applicable keyword family.</returns>
    private ExpressionNode ConstrainReference(ExpressionNode value, IrPropertyConstraints? constraints)
    {
        if (constraints == null) return value;
        var schemas = new List<ExpressionNode> { value };
        if (constraints.MinLength.HasValue || constraints.MaxLength.HasValue || constraints.Pattern != null)
            schemas.Add(BuildUnion([Call("Not", Call("String")),
                BuildString(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String }, constraints)]));
        if (constraints.Min.HasValue || constraints.Max.HasValue || constraints.ExclusiveMin.HasValue ||
            constraints.ExclusiveMax.HasValue || constraints.MultipleOf.HasValue)
            schemas.Add(BuildUnion([Call("Not", Call("Number")), BuildNumeric("Number", constraints)]));
        if (constraints.MinItems.HasValue || constraints.MaxItems.HasValue || constraints.UniqueItems.HasValue)
            schemas.Add(BuildUnion([Call("Not", Call("Array", Call("Unknown"))),
                BuildArray(Call("Unknown"), constraints)]));
        if (constraints.MinProperties.HasValue || constraints.MaxProperties.HasValue)
            schemas.Add(BuildUnion([Call("Not", Call("Object", Object())),
                WithOptions("Object", ObjectOptions(constraints), Object())]));
        return BuildIntersection(schemas);
    }

    /// <summary>Applies cardinality to the array and structural equality to its unmodified elements.</summary>
    /// <param name="element">The complete schema of one array member.</param>
    /// <param name="constraints">The enclosing array's constraints.</param>
    /// <returns>The array schema with any required uniqueness check.</returns>
    private static ExpressionNode BuildArray(ExpressionNode element, IrPropertyConstraints? constraints)
    {
        var options = new List<PropertyAssignmentNode>();
        if (constraints?.MinItems is { } min) options.Add(Property("minItems", Number(min)));
        if (constraints?.MaxItems is { } max) options.Add(Property("maxItems", Number(max)));
        var rules = new TypeBoxRuleAst();
        if (constraints?.UniqueItems is { } unique)
        {
            var flag = new LiteralExpressionNode(unique, LiteralKind.Boolean);
            if (unique) rules.Add("uniqueItems", flag, null);
            else options.Add(Property("uniqueItems", flag));
        }
        return rules.Apply(WithOptions("Array", Options(options), element));
    }

    /// <summary>Preserves object limits on both records and declared object shapes.</summary>
    /// <param name="constraints">The enclosing object's constraints.</param>
    /// <returns>Native TypeBox options, or null if both cardinalities are absent.</returns>
    private static ObjectLiteralExpressionNode? ObjectOptions(IrPropertyConstraints? constraints)
    {
        var options = new List<PropertyAssignmentNode>();
        if (constraints?.MinProperties is { } min) options.Add(Property("minProperties", Number(min)));
        if (constraints?.MaxProperties is { } max) options.Add(Property("maxProperties", Number(max)));
        return Options(options);
    }

    /// <summary>Combines the declared string format with Unicode length and pattern predicates.</summary>
    /// <param name="primitive">The string-like primitive.</param>
    /// <param name="constraints">The additional rules, including a pattern independent of a UUID pattern.</param>
    /// <returns>A string schema retaining both format and local restrictions.</returns>
    private ExpressionNode BuildString(IrPrimitiveType primitive, IrPropertyConstraints? constraints)
    {
        var format = TypeBoxFormatAst.Format(primitive, _uuidFormat);
        var schema = format != null
            ? TypeBoxFormatAst.Register(format, Call("String", Object(("format", String(format)))))
            : primitive.PrimitiveKind == IrPrimitiveKind.Uuid && _uuidFormat == TypeScriptOptionIds.UuidFormat.Regex
                ? Call("String", Object(("pattern", Id(TypeScriptOptionIds.UuidFormat.PatternConstName))))
                : Call("String");
        var rules = new TypeBoxRuleAst();
        if (constraints?.MinLength is { } min) rules.Add("minLength", Number(min), Number(min));
        if (constraints?.MaxLength is { } max) rules.Add("maxLength", Number(max), Number(max));
        if (constraints?.Pattern is { } pattern) rules.Add("pattern", String(pattern), String(pattern));
        return rules.Apply(schema);
    }

    /// <summary>Combines representable bounds and integer widths with exact decimal checks.</summary>
    /// <param name="method">The TypeBox numeric constructor.</param>
    /// <param name="constraints">The declared bounds and divisibility step.</param>
    /// <param name="format">The integer width, when present.</param>
    /// <returns>A numeric schema that preserves inclusive and exclusive endpoints independently.</returns>
    private static ExpressionNode BuildNumeric(string method, IrPropertyConstraints? constraints, string? format = null)
    {
        var options = new List<PropertyAssignmentNode>();
        var rules = new TypeBoxRuleAst();
        var range = ConstraintPredicates.IntegerRange(format);
        AddBound(options, rules, "minimum", constraints?.Min, range?.Minimum);
        AddBound(options, rules, "maximum", constraints?.Max, range?.Maximum);
        AddBound(options, rules, "exclusiveMinimum", constraints?.ExclusiveMin);
        AddBound(options, rules, "exclusiveMaximum", constraints?.ExclusiveMax);
        if (constraints?.MultipleOf is { } step) rules.AddDecimal("multipleOf", step);
        return rules.Apply(WithOptions(method, Options(options)));
    }

    /// <summary>Keeps the stricter inclusive width limit or separates a nonrepresentable schema bound.</summary>
    /// <param name="options">The native numeric constraints.</param>
    /// <param name="rules">The checks requiring decimal strings.</param>
    /// <param name="name">The JSON Schema keyword.</param>
    /// <param name="bound">The explicit endpoint.</param>
    /// <param name="width">The endpoint implied by a fixed-width integer format.</param>
    private static void AddBound(List<PropertyAssignmentNode> options, TypeBoxRuleAst rules, string name,
        decimal? bound, long? width = null)
    {
        if (bound is { } exact && ConstraintPredicates.NeedsExactBound(exact))
        {
            rules.AddDecimal(name, exact);
            bound = null;
        }
        if (width is { } limit)
            bound = bound == null ? limit : name == "minimum"
                ? Math.Max(bound.Value, limit) : Math.Min(bound.Value, limit);
        if (bound is { } value) options.Add(Property(name, Number(value)));
    }

    /// <summary>Combines alternatives while avoiding invalid empty and redundant single-member unions.</summary>
    /// <param name="expressions">The alternative schemas.</param>
    /// <returns>The union or its reduced equivalent.</returns>

    private static ExpressionNode BuildUnion(IEnumerable<ExpressionNode> expressions)
    {
        var schemas = expressions.ToImmutableList();

        return schemas.Count switch
        {
            0 => Call("Unknown"),
            1 => schemas[0],
            _ => Call("Union", new ArrayLiteralExpressionNode(schemas))
        };
    }

    /// <summary>Combines independent constraints without redundant one-member intersections.</summary>
    /// <param name="expressions">The required schemas.</param>
    /// <returns>The reduced intersection.</returns>
    private static ExpressionNode BuildIntersection(IEnumerable<ExpressionNode> expressions)
    {
        var schemas = expressions.ToImmutableList();

        return schemas.Count switch
        {
            0 => Call("Unknown"),
            1 => schemas[0],
            _ => Call("Intersect", new ArrayLiteralExpressionNode(schemas))
        };
    }

    /// <summary>Determines whether the selected representation emits registered string formats.</summary>
    /// <param name="type">The recursively inspected inline type.</param>
    /// <returns>True when a FormatRegistry runtime import is required.</returns>
    internal bool RequiresFormatRegistry(IrType type) => TypeBoxFormatAst.RequiresRegistry(type, _uuidFormat);

    /// <summary>Omits empty options so unconstrained constructors retain their standard call shape.</summary>
    /// <param name="properties">The validation keywords to emit.</param>
    /// <returns>The options literal or null if no keywords were supplied.</returns>
    private static ObjectLiteralExpressionNode? Options(List<PropertyAssignmentNode> properties) =>
        properties.Count == 0 ? null : new ObjectLiteralExpressionNode(properties);

    /// <summary>Appends schema options after all structural arguments.</summary>
    /// <param name="methodName">The TypeBox constructor name.</param>
    /// <param name="options">The optional validation keywords.</param>
    /// <param name="arguments">Structural arguments, such as a record's key and value.</param>
    /// <returns>The complete constructor call.</returns>
    private static ExpressionNode WithOptions(string methodName, ExpressionNode? options, params ExpressionNode[] arguments) =>
        options == null ? Call(methodName, arguments) : Call(methodName, [.. arguments, options]);

    /// <summary>Constructs a TypeBox namespace call.</summary>
    /// <param name="methodName">The constructor name.</param>
    /// <param name="arguments">The ordered call arguments.</param>
    /// <returns>The method invocation.</returns>
    private static CallExpressionNode Call(string methodName, params ExpressionNode[] arguments) =>
        new(new MemberAccessExpressionNode(Id("Type"), new IdentifierNode(methodName)), arguments);

    /// <summary>Builds a small inline options object.</summary>
    /// <param name="properties">The ordered name and value pairs.</param>
    /// <returns>The object literal node.</returns>
    private static ObjectLiteralExpressionNode Object(params (string Name, ExpressionNode Value)[] properties) =>
        new(properties.Select(property => Property(property.Name, property.Value)).ToImmutableList());

    /// <summary>Creates one schema option.</summary>
    /// <param name="name">The keyword name.</param>
    /// <param name="value">The value expression.</param>
    /// <returns>The property assignment.</returns>
    private static PropertyAssignmentNode Property(string name, ExpressionNode value) =>
        new(new IdentifierNode(name), value);

    /// <summary>Creates an identifier for a local or imported binding.</summary>
    /// <param name="name">The binding name.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Preserves the original value until the renderer escapes its string literal.</summary>
    /// <param name="value">The unescaped text.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode String(string value) => new(value, LiteralKind.String);

    /// <summary>Uses the invariant numeric spelling accepted by JavaScript.</summary>
    /// <param name="value">The source number.</param>
    /// <returns>The number literal.</returns>
    private static LiteralExpressionNode Number(object value) =>
        new(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0", LiteralKind.Number);
}
