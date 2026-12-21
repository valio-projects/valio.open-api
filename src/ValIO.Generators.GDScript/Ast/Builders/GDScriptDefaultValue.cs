using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Converts schema defaults to typed Godot literals shared by models and parameter lists.</summary>
internal static class GDScriptDefaultValue
{
    /// <summary>Builds an initializer without interpreting an ordinary string as source code.</summary>
    /// <param name="type">The expected IR type, including any presence wrappers.</param>
    /// <param name="value">The JSON-compatible default retained by the IR.</param>
    /// <param name="document">The optional index for resolving scalar and enum declarations.</param>
    /// <param name="checkObject">Validates the model dependencies that a field initializer will construct.</param>
    /// <returns>A literal tree, or null for absent or incompatible defaults.</returns>
    public static ExpressionNode? Build(IrType type, object? value, IrDocumentContext? document = null,
        Action<IrModel>? checkObject = null) =>
        value is null ? null : Read(type, JsonSerializer.SerializeToElement(value), document, checkObject);

    /// <summary>Keeps the same validation metadata for schema defaults and incoming JSON fields.</summary>
    /// <param name="field">The property whose type may have been wrapped during IR construction.</param>
    /// <returns>The field type including constraints retained only on its property.</returns>
    internal static IrType FieldType(IrProperty field) =>
        field.Type.Constraints is null && field.Constraints is not null
            ? field.Type.WithConstraints(field.Constraints) : field.Type;

    /// <summary>Preserves the scalar type and recursively constructs array and dictionary literals.</summary>
    /// <param name="type">The IR type of the current element.</param>
    /// <param name="value">The default element as stored in the source document.</param>
    /// <param name="document">The optional index for named scalar and enum references.</param>
    /// <param name="checkObject">The dependency check for nested object defaults, absent for scalar parameters.</param>
    /// <returns>The initializer, or null if its shape cannot be represented safely.</returns>
    private static ExpressionNode? Read(IrType type, JsonElement value, IrDocumentContext? document, Action<IrModel>? checkObject)
    {
        if (type is IrOptionalType optional)
            return Read(optional.InnerType.Constraints is null && type.Constraints is not null
                ? optional.InnerType.WithConstraints(type.Constraints) : optional.InnerType, value, document, checkObject);

        if (value.ValueKind == JsonValueKind.Null)
            return type is IrNullableType or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Any or IrPrimitiveKind.Null }
                ? Null() : null;

        var core = IrTypeQueries.UnwrapNullableOptional(type);
        var constraints = core.Constraints ?? type.Constraints;
        if (core is IrModelReference reference && document is not null)
        {
            if (document.ModelsByName.TryGetValue(reference.ModelName, out var model))
            {
                if (model.ScalarType is not null)
                    return Read(model.ScalarType, value, document, checkObject);
                if (checkObject is null || model.Composition is not null || value.ValueKind != JsonValueKind.Object)
                    return null;

                checkObject(model);
                var fields = model.Properties.ToDictionary(field => field.OriginalName, StringComparer.Ordinal);
                if (model.Properties.Any(field => field.IsRequired && !value.TryGetProperty(field.OriginalName, out _)))
                    return null;
                var properties = new List<(ExpressionNode, ExpressionNode)>();
                foreach (var member in value.EnumerateObject())
                {
                    if (!fields.TryGetValue(member.Name, out var field) ||
                        Read(FieldType(field), member.Value, document, checkObject) is not { } item)
                        return null;
                    properties.Add((Str(member.Name), item));
                }
                return new GDScriptDictionaryExpressionNode(properties);
            }
            if (document.EnumsByName.TryGetValue(reference.ModelName, out var enumeration))
            {
                if (!enumeration.Values.Any(member =>
                    string.Equals(Convert.ToString(member.Value, CultureInfo.InvariantCulture), value.ToString(), StringComparison.Ordinal)))
                    return null;
                core = new IrPrimitiveType { PrimitiveKind = enumeration.BaseType == IrEnumBaseType.Integer
                    ? IrPrimitiveKind.Integer : IrPrimitiveKind.String };
            }
        }

        if (core is IrArrayType array && value.ValueKind == JsonValueKind.Array)
        {
            var items = new List<ExpressionNode>();
            foreach (var element in value.EnumerateArray())
            {
                if (Read(array.ElementType, element, document, checkObject) is not { } item)
                    return null;
                items.Add(item);
            }
            return new GDScriptArrayExpressionNode(items);
        }

        if (core is IrDictionaryType dictionary && value.ValueKind == JsonValueKind.Object)
        {
            var entries = new List<(ExpressionNode, ExpressionNode)>();
            foreach (var property in value.EnumerateObject())
            {
                if (Read(dictionary.ValueType, property.Value, document, checkObject) is not { } item)
                    return null;
                entries.Add((Str(property.Name), item));
            }
            return new GDScriptDictionaryExpressionNode(entries);
        }

        var text = value.ToString();
        if (value.ValueKind == JsonValueKind.String && constraints is { MinLength: not null } or { MaxLength: not null })
        {
            var length = text.EnumerateRunes().Count();
            if (length < constraints.MinLength || length > constraints.MaxLength)
                return null;
        }
        return core switch
        {
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long } primitive =>
                long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer) &&
                (GDScriptJsonAstBuilder.IntegerRange(primitive.Format) is not { } range ||
                    integer >= range.Min && integer <= range.Max) && WithinBounds((decimal)integer, constraints)
                    ? Num(integer) : null,
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Number } =>
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                double.IsFinite(number) && WithinBounds(number, constraints)
                    ? Num(number) : null,
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean } =>
                value.ValueKind is JsonValueKind.True or JsonValueKind.False ? Bool(value.GetBoolean()) : null,
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.DateTime or IrPrimitiveKind.Date
                or IrPrimitiveKind.Time or IrPrimitiveKind.Uuid or IrPrimitiveKind.ByteArray }
                when value.ValueKind == JsonValueKind.String => Str(text),
            _ => null
        };
    }

    /// <summary>Rejects invalid numeric defaults before a nested model reader would return null.</summary>
    /// <typeparam name="T">Decimal for exact integers or double for Godot floats.</typeparam>
    /// <param name="number">The numeric value in the generated script.</param>
    /// <param name="constraints">The bounds declared in the OpenAPI contract.</param>
    /// <returns>True when the number satisfies all inclusive and exclusive bounds.</returns>
    private static bool WithinBounds<T>(T number, IrPropertyConstraints? constraints) where T : INumber<T> =>
        (constraints?.Min is not { } min || number >= T.CreateChecked(min)) &&
        (constraints?.Max is not { } max || number <= T.CreateChecked(max)) &&
        (constraints?.ExclusiveMin is not { } lower || number > T.CreateChecked(lower)) &&
        (constraints?.ExclusiveMax is not { } upper || number < T.CreateChecked(upper));
}
