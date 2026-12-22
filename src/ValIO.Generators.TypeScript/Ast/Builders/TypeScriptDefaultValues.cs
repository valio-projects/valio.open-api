using System.Collections.Immutable;
using System.Text.Json;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Builds TypeScript constants from explicit JSON defaults shared by models and parameters.</summary>
internal static class TypeScriptDefaultValues
{
    /// <summary>Exports explicit defaults, retaining null while omitting absent keywords.</summary>
    /// <param name="name">The constant name.</param>
    /// <param name="entries">The property names and IR default values.</param>
    /// <param name="exactDocument">The type index for the exact codec, or null for native numeric output.</param>
    /// <returns>The declaration, or null when there are no explicit defaults.</returns>
    internal static VariableDeclarationNode? Build(string name,
        IEnumerable<(string Name, IrType? Type, JsonElement Value)> entries, IrDocumentContext? exactDocument)
    {
        var properties = entries
            .Where(e => e.Value.ValueKind != JsonValueKind.Undefined)
            .Select(e => new PropertyAssignmentNode(new IdentifierNode(e.Name), Expression(e.Value,
                e.Type is null ? [] : [e.Type], exactDocument)))
            .ToImmutableList();
        return properties.Count == 0 ? null : new VariableDeclarationNode(
            new IdentifierNode(name), VariableDeclarationKind.Const,
            initializer: new ObjectLiteralExpressionNode(properties, preferMultilineFormat: true),
            isExported: true, asConstAssertion: true);
    }

    /// <summary>Converts a JSON value recursively to an equivalent TypeScript expression.</summary>
    /// <param name="value">The JSON value.</param>
    /// <param name="types">The possible wire types at this position.</param>
    /// <param name="document">The type index when the lossless JSON codec is enabled.</param>
    /// <returns>The expression, retaining exact numeric types at arbitrary array and object depths.</returns>
    /// <exception cref="InvalidOperationException">The JSON value has no supported representation.</exception>
    private static ExpressionNode Expression(JsonElement value, IEnumerable<IrType> types, IrDocumentContext? document)
    {
        var shapes = document is null ? Array.Empty<IrType>() : Shapes(types, document, []).ToArray();
        return value.ValueKind switch
        {
            JsonValueKind.String => new LiteralExpressionNode(value.GetString(), LiteralKind.String),
            JsonValueKind.Number when shapes.OfType<IrPrimitiveType>().Any(TypeScriptExactJson.IsExact) =>
                new CallExpressionNode(TypeScriptExactJson.Runtime("LosslessNumber"),
                    [new LiteralExpressionNode(value.GetRawText(), LiteralKind.String)], isNewExpression: true),
            JsonValueKind.Number => new LiteralExpressionNode(value.GetRawText(), LiteralKind.Number),
            JsonValueKind.True => new LiteralExpressionNode(true, LiteralKind.Boolean),
            JsonValueKind.False => new LiteralExpressionNode(false, LiteralKind.Boolean),
            JsonValueKind.Null => new LiteralExpressionNode(null, LiteralKind.Null),
            JsonValueKind.Array => new ArrayLiteralExpressionNode(value.EnumerateArray().Select(item => Expression(item,
                shapes.OfType<IrArrayType>().Select(array => array.ElementType), document)).ToImmutableList()),
            JsonValueKind.Object => new ObjectLiteralExpressionNode(value.EnumerateObject()
                .Select(p => new PropertyAssignmentNode(new IdentifierNode(p.Name),
                    Expression(p.Value, Members(shapes, p.Name, document), document))).ToImmutableList()),
            _ => throw new InvalidOperationException("Unsupported JSON default value.")
        };
    }

    /// <summary>Resolves alternatives and named aliases only at the current JSON depth.</summary>
    /// <param name="types">The possible schema nodes for this value.</param>
    /// <param name="document">The model index.</param>
    /// <param name="visited">The aliases already expanded at this depth, bounding recursive references.</param>
    /// <returns>Concrete types and object references suitable for matching a JSON token.</returns>
    private static IEnumerable<IrType> Shapes(IEnumerable<IrType> types, IrDocumentContext document, HashSet<string> visited)
    {
        foreach (var type in types)
        {
            IReadOnlyList<IrType> nested;
            switch (type)
            {
                case IrNullableType nullable:
                    nested = [nullable.InnerType];
                    break;
                case IrOptionalType optional:
                    nested = [optional.InnerType];
                    break;
                case IrUnionType union:
                    nested = union.Types;
                    break;
                case IrIntersectionType intersection:
                    nested = intersection.Types;
                    break;
                case IrModelReference reference when visited.Add(reference.ModelName)
                    && document.ModelsByName.TryGetValue(reference.ModelName, out var model):
                    yield return reference;
                    nested = model.ScalarType is { } scalar ? [scalar] : model.Composition?.Types ?? [];
                    break;
                default:
                    yield return type;
                    continue;
            }
            foreach (var shape in Shapes(nested, document, visited))
                yield return shape;
        }
    }

    /// <summary>Matches JSON object keys to their schema fields before applying generated name affixes.</summary>
    /// <param name="shapes">The current model and dictionary declarations.</param>
    /// <param name="name">The original JSON member name.</param>
    /// <param name="document">The exact codec model index, or null for native numbers.</param>
    /// <returns>The declared property types or dictionary value types.</returns>
    private static IEnumerable<IrType> Members(IEnumerable<IrType> shapes, string name, IrDocumentContext? document)
    {
        if (document is null)
            yield break;
        foreach (var type in shapes)
        {
            if (type is IrDictionaryType dictionary)
                yield return dictionary.ValueType;
            if (type is IrModelReference reference && document.ModelsByName.TryGetValue(reference.ModelName, out var model)
                && model.Properties.FirstOrDefault(p => p.OriginalName == name || p.Name == name) is { } property)
                yield return property.Type;
        }
    }
}
