using System.Collections.Immutable;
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
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Zod.Ast.Builders;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>
/// Builds Zod schema expressions from IR types and refers to imported model validators by name.
/// </summary>
/// <param name="uuidFormat">The UUID validation mode, or the default when absent.</param>
/// <param name="exactJsonNumbers">Whether schemas receive tokens from the lossless JSON codec.</param>
/// <param name="detailedValidation">Whether to require real JSON values in untyped parameter and record positions.</param>
/// <param name="allowLocalTime">Whether the calendar profile accepts local times in request and response schemas.</param>
internal sealed class ZodSchemaExpressionBuilder(string? uuidFormat = null, bool exactJsonNumbers = false,
    bool detailedValidation = false, bool allowLocalTime = false)
{
    /// <summary>The configured UUID validation mode shared by parameter and response schemas.</summary>
    private readonly string _uuidFormat = TypeScriptOptionIds.UuidFormat.Resolve(uuidFormat);

    /// <summary>
    /// Builds a Zod schema expression from an <see cref="IrType"/>.
    /// </summary>
    /// <param name="type">The IR type to build a schema for.</param>
    /// <param name="coerceParams">
    /// When <see langword="true"/>, numeric strings are coerced and exact boolean strings are decoded.
    /// Response and body schemas pass <see langword="false"/>.
    /// </param>
    /// <param name="constraints">Constraints applying to the current value.</param>
    /// <param name="constraintsRef">An optional reference to exported constraint constants.</param>
    /// <returns>The schema expression preserving wrappers and composition context.</returns>
    public ExpressionNode Build(
        IrType type,
        bool coerceParams = false,
        IrPropertyConstraints? constraints = null,
        string? constraintsRef = null)
    {
        if (constraints == null)
            constraintsRef = null;
        constraints ??= type.Constraints;
        if (type is IrPrimitiveType constrainedPrimitive && constrainedPrimitive.Constraints is { } local
            && constraints is not null && !ValidationConstraints.Equivalent(local, constraints))
            return Call(Member(Id("z"), "intersection"),
                BuildPrimitive(constrainedPrimitive, coerceParams, local, constraintsRef: null),
                BuildPrimitive(constrainedPrimitive, coerceParams, constraints, constraintsRef));
        return type switch
        {
            IrModelReference reference => ZodExpressionBuilder.ReferenceRules(Id($"{reference.ModelName}Schema"), constraints),
            IrArrayType array => ZodExpressionBuilder.ArrayRules(Call(Member(Id("z"), "array"),
                Build(array.ElementType, coerceParams)), constraints, constraintsRef),
            IrDictionaryType dictionary => ZodExpressionBuilder.ObjectRules(Call(Member(Id("z"), "record"),
                Build(dictionary.KeyType, coerceParams), Build(dictionary.ValueType, coerceParams)), constraints, constraintsRef),
            IrNullableType nullable => Call(Member(Build(nullable.InnerType, coerceParams, constraints, constraintsRef), "nullable")),
            IrOptionalType optional => Call(Member(Build(optional.InnerType, coerceParams, constraints, constraintsRef), "optional")),
            IrUnionType union => BuildUnion(union.Types, coerceParams, constraints, constraintsRef, union.Kind == IrUnionKind.OneOf),
            IrIntersectionType intersection => BuildIntersection(intersection.Types, coerceParams, constraints, constraintsRef),
            IrPrimitiveType primitive => BuildPrimitive(primitive, coerceParams, constraints, constraintsRef),
            _ => Call(Member(Id("z"), "unknown"))
        };
    }

    /// <summary>
    /// Builds <c>z.object({...})</c> from a set of route/query parameters: numeric/boolean primitives are
    /// coerced on input and optional parameters stay absent. Defaults are exported separately so validation
    /// never changes the presence of a request parameter or relaxes a required key.
    /// </summary>
    /// <param name="parameters">The route or query parameters.</param>
    /// <param name="constraintsRefPrefix">An optional reference to the exported parameter constraints.</param>
    /// <returns>The <c>z.object(...)</c> schema expression.</returns>
    public ExpressionNode BuildObjectFromParameters(IReadOnlyList<IrParameter> parameters, string? constraintsRefPrefix = null)
    {
        var properties = parameters
            .Select(parameter =>
            {
                var schema = Build(parameter.Type, coerceParams: true, parameter.Constraints ?? parameter.Type.Constraints,
                    constraintsRefPrefix == null ? null : $"{constraintsRefPrefix}.{parameter.Name}");

                if (!parameter.IsRequired)
                    schema = Call(Member(schema, "optional"));
                if (!string.IsNullOrWhiteSpace(parameter.Description))
                    schema = Call(Member(schema, "describe"),
                        new LiteralExpressionNode(parameter.Description!, LiteralKind.String));

                return new PropertyAssignmentNode(new IdentifierNode(parameter.Name), schema);
            })
            .ToImmutableList();

        return Call(Member(Id("z"), "object"), new ObjectLiteralExpressionNode(properties, preferMultilineFormat: true));
    }

    /// <summary>Builds an alternative schema, collapsing degenerate unions.</summary>
    /// <param name="types">The alternative types.</param>
    /// <param name="coerce">Whether parameter input is coerced.</param>
    /// <param name="constraints">Constraints applying to compatible primitive alternatives.</param>
    /// <param name="constraintsRef">An optional reference to exported constraints.</param>
    /// <param name="exclusive">Whether exactly one alternative must match.</param>
    /// <returns>The combined schema expression.</returns>
    private ExpressionNode BuildUnion(IReadOnlyList<IrType> types, bool coerce, IrPropertyConstraints? constraints, string? constraintsRef, bool exclusive)
    {
        if (exclusive)
            return ExclusiveUnionAst.Zod(types.Select(type => Build(type, coerce, constraints, constraintsRef)).ToArray());
        return types.Count switch
        {
            0 => Call(Member(Id("z"), "unknown")),
            1 => Build(types[0], coerce, constraints, constraintsRef),
            _ => Call(Member(Id("z"), "union"), new ArrayLiteralExpressionNode(
                types.Select(type => Build(type, coerce, constraints, constraintsRef)).ToImmutableList()))
        };
    }

    /// <summary>Builds binary intersections while preserving parameter coercion through every arm.</summary>
    /// <param name="types">The intersecting types.</param>
    /// <param name="coerce">Whether parameter input is coerced.</param>
    /// <param name="constraints">Constraints applying to compatible primitive members.</param>
    /// <param name="constraintsRef">An optional reference to exported constraints.</param>
    /// <returns>The combined schema expression.</returns>
    private ExpressionNode BuildIntersection(IReadOnlyList<IrType> types, bool coerce, IrPropertyConstraints? constraints, string? constraintsRef)
    {
        if (types.Count == 0)
            return Call(Member(Id("z"), "unknown"));
        if (types.Count == 1)
            return Build(types[0], coerce, constraints, constraintsRef);

        var result = Call(Member(Id("z"), "intersection"),
            Build(types[0], coerce, constraints, constraintsRef), Build(types[1], coerce, constraints, constraintsRef));
        for (var i = 2; i < types.Count; i++)
            result = Call(Member(result, "and"), Build(types[i], coerce, constraints, constraintsRef));
        return result;
    }

    /// <summary>Builds primitives using the same format and constraint rules as model schemas.</summary>
    /// <param name="primitive">The primitive IR type and its format.</param>
    /// <param name="coerce">Whether parameter input is coerced.</param>
    /// <param name="constraints">Constraints on the primitive value.</param>
    /// <param name="constraintsRef">An optional reference to exported constraints.</param>
    /// <returns>The primitive schema expression.</returns>
    private ExpressionNode BuildPrimitive(IrPrimitiveType primitive, bool coerce, IrPropertyConstraints? constraints, string? constraintsRef) =>
        primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.Boolean when coerce => BuildBooleanParameter(),
            IrPrimitiveKind.Binary =>
                Call(Member(Id("z"), "instanceof"), Id("Blob")),
            IrPrimitiveKind.ByteArray =>
                Call(Member(Id("z"), "instanceof"), Id("Uint8Array")),
            IrPrimitiveKind.File =>
                Call(Member(Id("z"), "instanceof"), Id("File")),
            IrPrimitiveKind.Any => detailedValidation ? ZodJsonValue.Schema() : Call(Member(Id("z"), "unknown")),
            _ => ZodExpressionBuilder.BuildPrimitiveExpression(primitive.PrimitiveKind, useBigInt: false,
                constraints, constraintsRef, _uuidFormat, coerceNumbers: coerce,
                exactJsonType: exactJsonNumbers ? primitive : null, format: primitive.Format, allowLocalTime: allowLocalTime).Expression
        };

    /// <summary>Parses OpenAPI boolean strings without treating the nonempty string "false" as true.</summary>
    /// <returns>A boolean schema accepting booleans and the exact strings "true" and "false".</returns>
    private static ExpressionNode BuildBooleanParameter()
    {
        var strings = Call(Member(Id("z"), "enum"), new ArrayLiteralExpressionNode(
            ImmutableList.Create<ExpressionNode>(
                new LiteralExpressionNode("true", LiteralKind.String),
                new LiteralExpressionNode("false", LiteralKind.String))));
        var transform = new ArrowFunctionExpressionNode(
            ImmutableList.Create(new ParameterDeclarationNode(new IdentifierNode("value"), type: null, isRequired: true)),
            new BinaryExpressionNode(Id("value"), BinaryOperator.Equal, new LiteralExpressionNode("true", LiteralKind.String)));
        return Call(Member(Id("z"), "union"), new ArrayLiteralExpressionNode(
            ImmutableList.Create<ExpressionNode>(
                Call(Member(Id("z"), "boolean")),
                Call(Member(strings, "transform"), transform))));
    }
}
