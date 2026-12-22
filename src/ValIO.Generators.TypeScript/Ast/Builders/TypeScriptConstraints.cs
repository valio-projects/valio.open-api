using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Validation;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>
/// Builds the exported <c>as const</c> "constraints" objects that hold validation-rule values (string lengths,
/// numeric ranges, regex patterns) so the generated schemas reference named constants instead of inlining magic
/// numbers.
/// </summary>
/// <remarks>
/// This is the single implementation shared by model properties (<c>{Model}Constraints</c> in the model
/// interface file) and operation parameters (<c>{Op}RouteParamsConstraints</c> / <c>{Op}QueryParamsConstraints</c>
/// in the params interface file). The emitted shape is
/// <c>export const {name} = { field: { min: …, maxLength: …, pattern: "…" } as const, … } as const;</c>; only the
/// constraint kinds actually present on each entry are emitted, in a stable order.
/// </remarks>
public static class TypeScriptConstraints
{
    /// <summary>Collects the type, schema keywords and explicit default at one position.</summary>
    /// <param name="Name">The generated member name or original response header name.</param>
    /// <param name="Type">The field's wire type, when known.</param>
    /// <param name="Rules">The declaration's own constraints, before falling back to the type.</param>
    /// <param name="Default">The parameter's explicit default, including false, zero or an empty string.</param>
    internal readonly record struct Field(string Name, IrType? Type, IrPropertyConstraints? Rules = null, object? Default = null);

    /// <summary>Exports the same rule and default shapes for all schema positions.</summary>
    /// <param name="declarations">The containing module's declarations.</param>
    /// <param name="prefix">The generated name without the Constraints or DefaultValues suffix.</param>
    /// <param name="entries">Fields in their declaration order.</param>
    /// <param name="defaults">Whether the caller requested exported initialization values.</param>
    /// <param name="exactDocument">The type index for exact default tokens, or null for native numbers.</param>
    internal static void AddMetadata(List<DeclarationNode> declarations, string prefix, IEnumerable<Field> entries,
        bool defaults, IrDocumentContext? exactDocument)
    {
        var fields = entries.ToArray();
        var rules = fields.Select(BuildField).OfType<PropertyAssignmentNode>().ToImmutableList();
        if (rules.Count != 0)
            declarations.Add(new VariableDeclarationNode(new IdentifierNode(prefix + "Constraints"),
                VariableDeclarationKind.Const, initializer: new ObjectLiteralExpressionNode(rules, preferMultilineFormat: true),
                documentation: TypeScriptDoc.Block($"Validation constraints for {prefix}.", ("constant", "")),
                isExported: true, asConstAssertion: true));
        if (defaults)
        {
            var values = TypeScriptDefaultValues.Build(prefix + "DefaultValues", fields
                .Where(field => field.Default is not null || field.Rules?.HasDefault == true || field.Type?.Constraints?.HasDefault == true)
                .Select(field => (field.Name, field.Type,
                    JsonSerializer.SerializeToElement(field.Default ?? field.Rules?.DefaultValue ?? field.Type?.Constraints?.DefaultValue))),
                exactDocument);
            if (values is not null)
                declarations.Add(values);
        }
    }

    /// <summary>Preserves nested item and map rules without leaking them onto their containing schema.</summary>
    /// <param name="field">The current wire value.</param>
    /// <returns>The metadata property or null for a value with no explicit rules.</returns>
    private static PropertyAssignmentNode? BuildField(Field field)
    {
        var type = field.Type;
        var rules = field.Rules ?? type?.Constraints;
        while (type is IrNullableType or IrOptionalType)
        {
            type = type is IrNullableType nullable ? nullable.InnerType : ((IrOptionalType)type).InnerType;
            rules ??= type.Constraints;
        }
        var nested = type switch
        {
            IrArrayType array => BuildField(new("items", array.ElementType)),
            IrDictionaryType dictionary => BuildField(new("additionalProperties", dictionary.ValueType)),
            _ => null
        };
        var format = (type as IrPrimitiveType)?.Format;
        return nested is null && string.IsNullOrEmpty(format) && (rules is null || !HasAnyConstraint(rules))
            ? null : BuildEntry(field.Name, rules ?? new IrPropertyConstraints(), format, nested);
    }

    /// <summary>Whether <paramref name="constraints"/> carries any emittable validation rule.</summary>
    /// <param name="constraints">The constraints to test.</param>
    /// <returns><see langword="true"/> when at least one range/length/pattern rule is present.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="constraints"/> is null.</exception>
    public static bool HasAnyConstraint(IrPropertyConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        return constraints.Min.HasValue || constraints.Max.HasValue
            || constraints.ExclusiveMin.HasValue || constraints.ExclusiveMax.HasValue
            || constraints.MultipleOf.HasValue
            || constraints.MinItems.HasValue || constraints.MaxItems.HasValue || constraints.UniqueItems.HasValue
            || constraints.MinProperties.HasValue || constraints.MaxProperties.HasValue
            || constraints.MinLength.HasValue || constraints.MaxLength.HasValue
            || !string.IsNullOrEmpty(constraints.Pattern);
    }

    /// <summary>
    /// Builds the exported constraints const declaration, or <see langword="null"/> when none of
    /// <paramref name="entries"/> carries a constraint (so callers can skip emitting an empty object).
    /// </summary>
    /// <param name="constName">The exported constant name (e.g. <c>CatConstraints</c>, <c>GetTreeQueryParamsConstraints</c>).</param>
    /// <param name="entries">The (field name, constraints) pairs, in the order they should appear.</param>
    /// <param name="documentation">Optional JSDoc for the declaration.</param>
    /// <returns>The exported <c>as const</c> variable declaration, or <see langword="null"/> when empty.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="constName"/> or <paramref name="entries"/> is <see langword="null"/>.</exception>
    public static VariableDeclarationNode? BuildConstraintsObject(
        string constName,
        IEnumerable<(string Name, IrPropertyConstraints Constraints)> entries,
        CommentNode? documentation)
    {
        ArgumentNullException.ThrowIfNull(constName);
        ArgumentNullException.ThrowIfNull(entries);

        var withConstraints = entries.Where(e => HasAnyConstraint(e.Constraints)).ToList();
        if (withConstraints.Count == 0)
            return null;

        var properties = withConstraints
            .Select(e => BuildEntry(e.Name, e.Constraints))
            .ToImmutableList();

        return new VariableDeclarationNode(
            new IdentifierNode(constName),
            VariableDeclarationKind.Const,
            initializer: new ObjectLiteralExpressionNode(properties, preferMultilineFormat: true),
            documentation: documentation,
            isExported: true,
            asConstAssertion: true);
    }

    /// <summary>Builds one <c>field: { … } as const</c> entry from its constraints.</summary>
    /// <param name="name">The field (property/parameter) name.</param>
    /// <param name="c">The field's constraints.</param>
    /// <param name="format">The original or normalized wire format.</param>
    /// <param name="nested">The optional item or map schema.</param>
    /// <returns>The property-assignment node for the entry.</returns>
    private static PropertyAssignmentNode BuildEntry(string name, IrPropertyConstraints c, string? format = null,
        PropertyAssignmentNode? nested = null)
    {
        var props = new List<PropertyAssignmentNode>();
        if (!string.IsNullOrEmpty(format))
            props.Add(new PropertyAssignmentNode(new IdentifierNode("format"), new LiteralExpressionNode(format, LiteralKind.String)));
        if (nested is not null)
            props.Add(nested);
        foreach (var (key, value) in new[] { ("min", c.Min), ("max", c.Max), ("exclusiveMin", c.ExclusiveMin),
                     ("exclusiveMax", c.ExclusiveMax), ("multipleOf", c.MultipleOf) })
        {
            if (value is not { } number)
                continue;
            props.Add(new PropertyAssignmentNode(new IdentifierNode(key), new LiteralExpressionNode(number, LiteralKind.Number)));
            if (key == "multipleOf" || ConstraintPredicates.NeedsExactBound(number))
                props.Add(new PropertyAssignmentNode(new IdentifierNode(key + "Exact"),
                    new LiteralExpressionNode(number.ToString(CultureInfo.InvariantCulture), LiteralKind.String)));
        }
        if (c.MinLength.HasValue)
            props.Add(new PropertyAssignmentNode(new IdentifierNode("minLength"), new LiteralExpressionNode(c.MinLength.Value, LiteralKind.Number)));
        if (c.MaxLength.HasValue)
            props.Add(new PropertyAssignmentNode(new IdentifierNode("maxLength"), new LiteralExpressionNode(c.MaxLength.Value, LiteralKind.Number)));
        if (!string.IsNullOrEmpty(c.Pattern))
            props.Add(new PropertyAssignmentNode(new IdentifierNode("pattern"), new LiteralExpressionNode(c.Pattern, LiteralKind.String)));
        foreach (var (key, value) in new[] { ("minItems", c.MinItems), ("maxItems", c.MaxItems),
                     ("minProperties", c.MinProperties), ("maxProperties", c.MaxProperties) })
            if (value.HasValue)
                props.Add(new PropertyAssignmentNode(new IdentifierNode(key), new LiteralExpressionNode(value.Value, LiteralKind.Number)));
        if (c.UniqueItems.HasValue)
            props.Add(new PropertyAssignmentNode(new IdentifierNode("uniqueItems"), new LiteralExpressionNode(c.UniqueItems.Value, LiteralKind.Boolean)));

        return new PropertyAssignmentNode(
            new IdentifierNode(name),
            new ObjectLiteralExpressionNode(
                props.ToImmutableList(),
                preferMultilineFormat: props.Count > 1,
                asConstAssertion: true));
    }
}
