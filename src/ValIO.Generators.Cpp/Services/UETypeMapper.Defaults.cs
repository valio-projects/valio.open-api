using System.Globalization;
using System.Text.Json;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Utilities;

namespace ValIO.Generators.Cpp.Services;

/// <summary>Builds native field defaults and references the generated contract rule constants.</summary>
public sealed partial class UETypeMapper
{
    /// <summary>Finds the nearest initialization annotation, preserving explicit JSON null.</summary>
    /// <param name="type">The input type with its wrappers.</param>
    /// <param name="constraints">Rules on the containing field, when present.</param>
    /// <returns>The rules that own the default, or null if no annotation is present.</returns>
    private static IrPropertyConstraints? DefaultRules(IrType type, IrPropertyConstraints? constraints) =>
        constraints is { HasDefault: true } ? constraints :
        type.Constraints is { HasDefault: true } own ? own :
        ValueType(type).Constraints is { HasDefault: true } nested ? nested : null;

    /// <summary>Initializes an input from its named rule without forcing the runtime to send an optional value.</summary>
    /// <param name="type">The normalized field schema.</param>
    /// <param name="constraints">Rules attached to the property or request payload.</param>
    /// <param name="parameter">The parameter declaration when the default belongs to an HTTP argument.</param>
    /// <returns>A rule reference, a safe native initializer, or null for a self-initializing type.</returns>
    /// <exception cref="NotSupportedException">The declared scalar default cannot be represented.</exception>
    internal ExpressionNode? InputDefault(IrType type, IrPropertyConstraints? constraints, IrParameter? parameter = null)
    {
        var owner = DefaultRules(type, constraints);
        var literal = DefaultLiteral(type, parameter?.DefaultValue ?? owner?.DefaultValue);
        if (literal is null)
            return BuildDefaultValue(type);
        // A parameter may declare a range but inherit a default from its inner type. The parameter
        // rule only owns DefaultValue if it actually supplied one, otherwise use the inner binding.
        var reference = parameter?.DefaultValue is not null
            ? Rules.Reference(parameter, UEFieldRule.DefaultValue, literal)
            : Rules.Reference(owner, UEFieldRule.DefaultValue, literal);
        if (!IsUInt64(type))
            return reference;
        var factory = new MemberAccessExpressionNode(new IdentifierExpressionNode(new("FValIOJsonValue")),
            new("FromUInt64"), useScopeOperator: true);
        return new CallExpressionNode(factory, [reference]);
    }

    /// <summary>Produces a C++ constant expression for a schema default using its actual JSON kind.</summary>
    /// <remarks>Containers and dynamic values retain their JSON in the separate rule declaration.</remarks>
    /// <param name="type">The projected value schema.</param>
    /// <param name="value">The decoded default annotation, including JSON nodes from the OpenAPI reader.</param>
    /// <returns>A scalar constant expression or null for a missing or structured default.</returns>
    /// <exception cref="NotSupportedException">The default is incompatible with the projected scalar type.</exception>
    internal ExpressionNode? DefaultLiteral(IrType type, object? value)
    {
        if (value is null)
            return null;
        var schema = ValueType(type);
        var json = value is JsonElement element ? element : JsonSerializer.SerializeToElement(value);
        if (json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (schema is IrModelReference reference && DocumentContext.EnumsByName.TryGetValue(reference.ModelName, out var declaration))
        {
            // A raw declaration reference may precede field projection. JSON aliases have no C++ enumerators.
            if (_wireEnums.TryGetValue(reference.ModelName, out var wire) && !wire.Native)
                return null;
            var numeric = declaration.BaseType == IrEnumBaseType.Integer;
            var item = declaration.Values.FirstOrDefault(entry => numeric
                ? json.ValueKind == JsonValueKind.Number && json.TryGetInt64(out var number) && EnumNumber(entry) == number
                : json.ValueKind == JsonValueKind.String && StringComparer.Ordinal.Equals(EnumText(entry), json.GetString()));
            if (item is null)
                throw new NotSupportedException($"The Unreal default is not a member of enum '{declaration.OriginalName}'.");
            return new MemberAccessExpressionNode(new IdentifierExpressionNode(new(_naming.EnumName(declaration.Name))),
                new(_naming.PropertyName(item.Name)), useScopeOperator: true);
        }
        if (schema is not IrPrimitiveType primitive)
            return null;
        switch (primitive.PrimitiveKind)
        {
            case IrPrimitiveKind.Boolean when json.ValueKind is JsonValueKind.True or JsonValueKind.False:
                return new LiteralExpressionNode(json.GetBoolean(), LiteralKind.Boolean);
            case IrPrimitiveKind.String or IrPrimitiveKind.Date or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime
                when json.ValueKind == JsonValueKind.String:
                var text = json.GetString()!;
                // Decoders can accept whitespace and nonzero pad bits. Match the runtime's canonical alphabet and padding.
                if (IsByteString(primitive) && text.Length != 0 &&
                    (!json.TryGetBytesFromBase64(out var bytes) || !StringComparer.Ordinal.Equals(Convert.ToBase64String(bytes), text)))
                    throw new NotSupportedException("The Unreal byte default must be a canonical Base64 string.");
                if (text.Any(character => char.IsControl(character) && character is not ('\t' or '\r' or '\n')))
                    throw new NotSupportedException("The Unreal text default contains an unsupported control character.");
                return new CallExpressionNode(new IdentifierExpressionNode(new("TEXT")), [new LiteralExpressionNode(text, LiteralKind.String)]);
            case IrPrimitiveKind.Uuid when json.ValueKind == JsonValueKind.String && Guid.TryParseExact(json.GetString(), "D", out var guid):
                var hex = guid.ToString("N", CultureInfo.InvariantCulture);
                var words = Enumerable.Range(0, 4)
                    .Select(index => new LiteralExpressionNode("0x" + hex.Substring(index * 8, 8) + "u", LiteralKind.Number));
                return new CallExpressionNode(new IdentifierExpressionNode(new("FGuid")), words.ToArray());
            case IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number:
                if (json.ValueKind == JsonValueKind.Number)
                    return NumericDefault(primitive, json.GetRawText());
                if (primitive.AcceptsNumericString && json.ValueKind == JsonValueKind.String && !IsUInt64(primitive))
                    return NumericDefault(primitive, json.GetString()!);
                if (primitive.AcceptsNumericString && IsUInt64(primitive) && json.ValueKind == JsonValueKind.String)
                    return null;
                break;
            case IrPrimitiveKind.Any or IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File:
                return null;
        }
        throw new NotSupportedException($"The declared JSON default cannot initialize an Unreal {primitive.PrimitiveKind} field.");
    }

    /// <summary>Renders full-width integer constants and locale-independent finite double initializers.</summary>
    /// <param name="primitive">The storage width and wire format of the numeric field.</param>
    /// <param name="token">The exact decimal token from the schema.</param>
    /// <returns>A typed C++ numeric literal or an Unreal minimum integer constant.</returns>
    /// <exception cref="NotSupportedException">The token does not fit the declared format.</exception>
    private static ExpressionNode NumericDefault(IrPrimitiveType primitive, string token)
    {
        var culture = CultureInfo.InvariantCulture;
        if (primitive.PrimitiveKind == IrPrimitiveKind.Number)
        {
            if (!double.TryParse(token, NumberStyles.Float, culture, out var number) || !double.IsFinite(number))
                throw new NotSupportedException("An Unreal double default must be finite.");
            // Above the mantissa limit a successful double parse can change an integer ID.
            // Compare decimal values, including exponent notation, before emitting the native constant.
            if (number == 0 || Math.Abs(number) >= 9007199254740992d)
            {
                try
                {
                    using var original = JsonDocument.Parse(token);
                    using var stored = JsonDocument.Parse(number.ToString("F0", culture));
                    if (!JsonElement.DeepEquals(original.RootElement, stored.RootElement))
                        throw new NotSupportedException("An Unreal double default would lose integer precision or underflow.");
                }
                catch (JsonException error)
                {
                    throw new NotSupportedException("The Unreal numeric default requires a JSON number.", error);
                }
            }
            var literal = number.ToString("R", culture);
            if (!literal.Contains('.') && !literal.Contains('E'))
                literal += ".0";
            return new LiteralExpressionNode(literal, LiteralKind.Number);
        }
        // A JSON Schema integer may also be spelled 4.0 or 4e0. Check the mathematical value
        // before conversion so an excessive number of fraction digits cannot round to a valid integer.
        if (!ExactDecimal.TryParse(token, out var exact) || decimal.Truncate(exact) != exact)
            throw new NotSupportedException("The declared default is not an exact integer in the Unreal wire range.");
        if (IsUInt64(primitive))
        {
            if (exact is < ulong.MinValue or > ulong.MaxValue)
                throw new NotSupportedException("The declared default is outside the uint64 range.");
            return new LiteralExpressionNode(((ulong)exact).ToString(culture) + "ULL", LiteralKind.Number);
        }
        var wide = primitive.PrimitiveKind == IrPrimitiveKind.Long || IsUInt32(primitive);
        var (min, max) = IntegerRange(primitive.Format) ?? (wide
            ? ((decimal)long.MinValue, (decimal)long.MaxValue) : (int.MinValue, int.MaxValue));
        if (exact < min || exact > max)
            throw new NotSupportedException("The declared integer default is outside the Unreal wire format range.");
        var integer = (long)exact;
        if (integer == long.MinValue || !wide && integer == int.MinValue)
            return new IdentifierExpressionNode(new(wide ? "MIN_int64" : "MIN_int32"));
        return new LiteralExpressionNode(integer.ToString(culture) + (wide ? "LL" : string.Empty), LiteralKind.Number);
    }
}
