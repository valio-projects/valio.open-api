using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Utilities;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Validation;

namespace ValIO.Generators.TypeScript.Valibot.Ast.Builders;

/// <summary>
/// Builds Valibot schema expression AST from IR types.
/// </summary>
/// <param name="uuidFormat">The UUID validation mode selected for this client.</param>
public sealed partial class ValibotAstBuilder(string? uuidFormat = null)
{
    /// <summary>Normalized UUID mode shared by models, parameters and inline schemas.</summary>
    private readonly string _uuidFormat = TypeScriptOptionIds.UuidFormat.Resolve(uuidFormat);

    /// <summary>Builds a named scalar or model schema with its complete composition.</summary>
    /// <param name="model">The model being validated.</param>
    /// <returns>The complete Valibot schema expression.</returns>
    public ExpressionNode BuildSchemaFromIrModel(IrModel model)
    {
        if (model.ScalarType is { } scalar)
            return BuildSchemaFromIrType(scalar, model.Name, model.Constraints);

        return model.Composition is { Types.Count: > 0 } composition
            ? composition.Kind switch
            {
                IrCompositionKind.OneOf or IrCompositionKind.AnyOf => BuildModelUnion(model),
                IrCompositionKind.AllOf => BuildModelIntersection(model),
                _ => BuildObject(model)
            }
            : BuildObject(model);
    }

    /// <summary>Intersects sibling object constraints with a model's alternatives.</summary>
    /// <param name="model">The composed model.</param>
    /// <returns>A union schema, intersected with sibling properties when present.</returns>
    private ExpressionNode BuildModelUnion(IrModel model)
    {
        var alternatives = BuildUnion(model.Composition!.Types, model.Name, model.Constraints,
            exclusive: model.Composition.Kind == IrCompositionKind.OneOf);
        return model.Properties.Count == 0 ? alternatives : BuildIntersection([alternatives, BuildObject(model)]);
    }

    /// <summary>Reuses the emitted enum values for exact membership checks.</summary>
    /// <param name="enumModel">The enum declaration containing the values.</param>
    /// <returns>A Valibot picklist referencing the existing enum export.</returns>
    public ExpressionNode BuildEnumSchema(IrEnum enumModel)
    {
        return Call("picklist", Id($"{enumModel.Name}Values"));
    }

    /// <summary>Builds a schema while preserving constraints across nullable and optional wrappers.</summary>
    /// <param name="irType">The IR type being validated.</param>
    /// <param name="currentModelName">The containing model for recursive references.</param>
    /// <param name="constraints">Constraints applying to the current value rather than collection elements.</param>
    /// <returns>The Valibot schema expression.</returns>
    public ExpressionNode BuildSchemaFromIrType(
        IrType irType,
        string? currentModelName = null,
        IrPropertyConstraints? constraints = null)
    {
        if (irType.Constraints is { } local && constraints is not null && !ValidationConstraints.Equivalent(local, constraints))
            return BuildIntersection([
                BuildSchemaFromIrType(irType, currentModelName),
                BuildSchemaFromIrType(irType.WithConstraints(null), currentModelName, constraints)
            ]);
        constraints ??= irType.Constraints;
        return irType switch
        {
            IrPrimitiveType primitive => BuildPrimitive(primitive, constraints),
            IrModelReference reference => CheckReference(BuildModelReference(reference, currentModelName), constraints),
            IrArrayType array => CheckArray(Call("array", BuildSchemaFromIrType(array.ElementType, currentModelName)), constraints),
            IrDictionaryType dictionary => CheckObjectSize(RequireObject(Call(
                "record",
                BuildSchemaFromIrType(dictionary.KeyType, currentModelName),
                BuildSchemaFromIrType(dictionary.ValueType, currentModelName))), constraints),
            IrUnionType union => BuildUnion(union.Types, currentModelName, constraints, exclusive: union.Kind == IrUnionKind.OneOf),
            IrIntersectionType intersection => BuildIntersection(intersection.Types, currentModelName, constraints),
            IrNullableType nullable => Call("nullable", BuildSchemaFromIrType(nullable.InnerType, currentModelName, constraints)),
            IrOptionalType optional => Call("optional", BuildSchemaFromIrType(optional.InnerType, currentModelName, constraints)),
            _ => Call("unknown")
        };
    }

    /// <summary>Checks an object before Valibot projects it to its declared properties.</summary>
    /// <param name="model">The object declaration.</param>
    /// <returns>A typed object schema rejecting arrays, even when every key is optional.</returns>
    private ExpressionNode BuildObject(IrModel model)
    {
        var properties = model.Properties
            .Select(property => new PropertyAssignmentNode(
                new IdentifierNode(property.Name),
                BuildPropertySchema(property, model.Name)))
            .ToImmutableList();

        var schema = RequireObject(Call("object", new ObjectLiteralExpressionNode(properties, preferMultilineFormat: true)));
        return CheckObjectSize(schema, model.Constraints);
    }

    /// <summary>
    /// Builds an object schema with parameter constraints and independent optionality and nullability.
    /// </summary>
    /// <param name="parameters">The operation parameters to validate.</param>
    /// <returns>The Valibot object expression.</returns>
    public ExpressionNode BuildObjectFromParameters(IReadOnlyList<IrParameter> parameters)
    {
        var properties = parameters
            .Select(parameter =>
            {
                var schema = Describe(BuildSchemaFromIrType(parameter.Type, constraints: parameter.Constraints), parameter.Description);
                return new PropertyAssignmentNode(
                    new IdentifierNode(parameter.Name),
                    parameter.IsRequired ? schema : Call("optional", schema));
            })
            .ToImmutableList();

        return RequireObject(Call("object", new ObjectLiteralExpressionNode(properties, preferMultilineFormat: true)));
    }

    /// <summary>Builds a property schema without conflating missing keys with explicit null values.</summary>
    /// <param name="property">The property and its validation constraints.</param>
    /// <param name="currentModelName">The containing model for recursive references.</param>
    /// <returns>The schema with an optional wrapper only when the property is not required.</returns>
    private ExpressionNode BuildPropertySchema(IrProperty property, string currentModelName)
    {
        var schema = Describe(BuildSchemaFromIrType(property.Type, currentModelName, property.Constraints), property.Description);
        return property.IsRequired ? schema : Call("optional", schema);
    }

    /// <summary>Combines the declared allOf branches and sibling properties.</summary>
    /// <param name="model">The composed model declaration.</param>
    /// <returns>An intersection including every declared branch.</returns>
    private ExpressionNode BuildModelIntersection(IrModel model)
    {
        var schemas = model.Composition!.Types
            .Select(type => BuildSchemaFromIrType(type, model.Name, model.Constraints))
            .ToList();

        if (model.Properties.Count > 0)
            schemas.Add(BuildObject(model));

        return BuildIntersection(schemas);
    }

    /// <summary>Combines alternatives without losing value constraints.</summary>
    /// <param name="types">The alternative types.</param>
    /// <param name="currentModelName">The containing model for recursive references.</param>
    /// <param name="constraints">Constraints applied to compatible primitive alternatives.</param>
    /// <param name="exclusive">Whether exactly one alternative must match.</param>
    /// <returns>The union schema, collapsing a single alternative.</returns>
    private ExpressionNode BuildUnion(IReadOnlyList<IrType> types, string? currentModelName, IrPropertyConstraints? constraints = null, bool exclusive = false)
    {
        var schemas = types
            .Select(type => BuildSchemaFromIrType(type, currentModelName, constraints))
            .ToImmutableList();

        if (exclusive)
            return ExclusiveUnionAst.Valibot(schemas);
        return schemas.Count switch
        {
            0 => Call("unknown"),
            1 => schemas[0],
            _ => Call("union", new ArrayLiteralExpressionNode(schemas))
        };
    }

    /// <summary>Combines intersecting types while retaining primitive constraints.</summary>
    /// <param name="types">The participating types.</param>
    /// <param name="currentModelName">The containing model for recursive references.</param>
    /// <param name="constraints">Constraints applied to compatible primitive members.</param>
    /// <returns>The intersection expression.</returns>
    private ExpressionNode BuildIntersection(IReadOnlyList<IrType> types, string? currentModelName, IrPropertyConstraints? constraints = null)
    {
        var schemas = types
            .Select(type => BuildSchemaFromIrType(type, currentModelName, constraints))
            .ToList();

        return BuildIntersection(schemas);
    }

    /// <summary>Elides unnecessary intersections for degenerate compositions.</summary>
    /// <param name="schemas">The schemas to apply to the same input.</param>
    /// <returns>An intersection or a single schema when possible.</returns>
    private static ExpressionNode BuildIntersection(IReadOnlyList<ExpressionNode> schemas)
    {
        return schemas.Count switch
        {
            0 => Call("unknown"),
            1 => schemas[0],
            _ => Call("intersect", new ArrayLiteralExpressionNode(schemas.ToImmutableList()))
        };
    }

    /// <summary>Delays self references until the surrounding schema has initialized.</summary>
    /// <param name="reference">The named schema reference.</param>
    /// <param name="currentModelName">The model currently being declared, if any.</param>
    /// <returns>A schema identifier or a lazy reference to it.</returns>
    private static ExpressionNode BuildModelReference(IrModelReference reference, string? currentModelName)
    {
        var schemaName = $"{reference.ModelName}Schema";
        var isSelfReference = !string.IsNullOrEmpty(currentModelName)
            && string.Equals(reference.ModelName, currentModelName, StringComparison.OrdinalIgnoreCase);

        return isSelfReference
            ? Call("lazy", new ArrowFunctionExpressionNode(ImmutableList<ParameterDeclarationNode>.Empty, Id(schemaName)))
            : Id(schemaName);
    }

    /// <summary>Builds a strict primitive schema matching the generated runtime representation.</summary>
    /// <param name="primitive">The primitive and its wire format.</param>
    /// <param name="constraints">The primitive's value constraints.</param>
    /// <returns>The constrained primitive schema.</returns>
    private ExpressionNode BuildPrimitive(IrPrimitiveType primitive, IrPropertyConstraints? constraints)
    {
        var baseSchema = primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.String => StringSchema(primitive.Format),
            IrPrimitiveKind.Number => Pipe(Call("number"), Call("finite")),
            IrPrimitiveKind.Integer or IrPrimitiveKind.Long => IntegerSchema(primitive.Format),
            IrPrimitiveKind.Boolean => Call("boolean"),
            IrPrimitiveKind.DateTime => StandardFormat("date-time"),
            IrPrimitiveKind.Date => StandardFormat("date"),
            IrPrimitiveKind.Time => StandardFormat("time"),
            IrPrimitiveKind.Uuid => BuildUuidSchema(),
            IrPrimitiveKind.Any => Call("unknown"),
            IrPrimitiveKind.Void => Call("undefined"),
            IrPrimitiveKind.Null => Call("null"),
            IrPrimitiveKind.Binary => Call("instance", Id("Blob")),
            IrPrimitiveKind.ByteArray => Call("instance", Id("Uint8Array")),
            IrPrimitiveKind.File => Call("instance", Id("File")),
            _ => Call("unknown")
        };

        return ApplyConstraints(baseSchema, primitive.PrimitiveKind, constraints);
    }

    /// <summary>
    /// UUID schema per configured mode: guid uses the shared canonical text predicate; string uses v.string();
    /// regex → v.pipe(v.string(), v.regex(UUID_REGEX)).
    /// </summary>
    /// <returns>The UUID schema following the selected validation policy.</returns>
    private ExpressionNode BuildUuidSchema()
    {
        return _uuidFormat switch
        {
            TypeScriptOptionIds.UuidFormat.String => Call("string"),
            TypeScriptOptionIds.UuidFormat.Regex => Pipe(Call("string"), Call("regex", Id(TypeScriptOptionIds.UuidFormat.RegexConstName))),
            _ => StandardFormat("uuid"),
        };
    }

    /// <summary>Chains the supplied actions only when there is a refinement to perform.</summary>
    /// <param name="expressions">The base schema followed by its actions.</param>
    /// <returns>The original schema or a typed Valibot pipeline.</returns>
    private static ExpressionNode Pipe(params ExpressionNode[] expressions)
    {
        return expressions.Length == 1
            ? expressions[0]
            : Call("pipe", expressions);
    }

    /// <summary>Builds a call in the imported Valibot namespace.</summary>
    /// <param name="methodName">The exported function name.</param>
    /// <param name="arguments">The ordered function arguments.</param>
    /// <returns>A call expression for the TypeScript renderer.</returns>
    private static CallExpressionNode Call(string methodName, params ExpressionNode[] arguments)
    {
        return new CallExpressionNode(
            new MemberAccessExpressionNode(Id("v"), new IdentifierNode(methodName)),
            arguments.ToImmutableList());
    }

    /// <summary>References an existing schema or library binding.</summary>
    /// <param name="name">The binding's source name.</param>
    /// <returns>An identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name)
        => new(new IdentifierNode(name));

    /// <summary>Preserves arbitrary schema text through the renderer's string escaping.</summary>
    /// <param name="value">The unescaped source text.</param>
    /// <returns>A string literal.</returns>
    private static LiteralExpressionNode StringLiteral(string value)
        => new(value, LiteralKind.String);
}
