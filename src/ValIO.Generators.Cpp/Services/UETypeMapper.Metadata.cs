using System.Globalization;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Nodes.UE.Specifiers;

namespace ValIO.Generators.Cpp.Services;

/// <summary>Exposes schema bounds to Unreal's property editor without relying on editor metadata at runtime.</summary>
public sealed partial class UETypeMapper
{
    /// <summary>Builds a reflected input with editor controls appropriate to its native field type.</summary>
    /// <remarks>UHT expects literal metadata. Runtime validation uses the separately generated rule declarations.</remarks>
    /// <param name="type">The projected schema including its presence wrappers.</param>
    /// <param name="constraints">Rules on the owning property or parameter, if specified.</param>
    /// <param name="category">The Blueprint category of the field.</param>
    /// <param name="parameter">Whether this is an endpoint input rather than a model property.</param>
    /// <returns>Property specifiers with native controls and additional schema metadata.</returns>
    internal static UPropertySpecifiers InputSpecifiers(IrType type, IrPropertyConstraints? constraints,
        string category, bool parameter)
    {
        var value = ValueType(type);
        var rules = constraints ?? type.Constraints ?? value.Constraints;
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rules is not null)
        {
            AddBound(metadata, "ValIOMinimum", rules.Min);
            AddBound(metadata, "ValIOMaximum", rules.Max);
            AddBound(metadata, "ValIOExclusiveMinimum", rules.ExclusiveMin);
            AddBound(metadata, "ValIOExclusiveMaximum", rules.ExclusiveMax);
            AddBound(metadata, "ValIOMultipleOf", rules.MultipleOf);
            AddBound(metadata, "ValIOMinLength", rules.MinLength);
            AddBound(metadata, "ValIOMaxLength", rules.MaxLength);
            AddBound(metadata, "ValIOMinItems", rules.MinItems);
            AddBound(metadata, "ValIOMaxItems", rules.MaxItems);
            AddBound(metadata, "ValIOMinProperties", rules.MinProperties);
            AddBound(metadata, "ValIOMaxProperties", rules.MaxProperties);
            if (rules.UniqueItems is { } unique)
                metadata["ValIOUniqueItems"] = unique ? "true" : "false";
            if (rules.Pattern is not null)
                metadata["ValIOPattern"] = rules.Pattern;
            // UE's text editor counts UTF-16 code units on Windows. The schema counts code points.
            // Only ASCII temporal formats admit a native MaxLength without rejecting valid text.
            if (value is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Date or IrPrimitiveKind.Time
                or IrPrimitiveKind.DateTime } or IrPrimitiveType
                { PrimitiveKind: IrPrimitiveKind.String, Format: "duration" or "time-span" or "timespan" })
                AddBound(metadata, "MaxLength", rules.MaxLength);
        }
        if (value is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long
            or IrPrimitiveKind.Number } number && !IsUInt64(number))
            AddNumericControls(metadata, number, rules);
        return new UPropertySpecifiers
        {
            EditAnywhere = parameter || metadata.Count != 0 || rules is { HasDefault: true },
            BlueprintReadWrite = true,
            Category = category,
            Meta = metadata
        };
    }

    /// <summary>Records only declared limits and preserves the exact decimal spelling in every locale.</summary>
    /// <param name="metadata">The field's metadata collection.</param>
    /// <param name="key">The metadata key.</param>
    /// <param name="number">The optional bound to emit.</param>
    private static void AddBound(Dictionary<string, string> metadata, string key, decimal? number)
    {
        if (number.HasValue)
            metadata[key] = number.Value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Names the native integer whose limits constrain a wider reflected field.</summary>
    /// <param name="format">The normalized schema format.</param>
    /// <returns>The suffix of Unreal's MIN and MAX constants, or null for a full-width scalar.</returns>
    internal static string? NarrowInteger(string? format) => format switch
    {
        "uint8" or "uint16" or "uint32" or "int8" or "int16" => format,
        "ushort" => "uint16",
        "short" => "int16",
        "sbyte" => "int8",
        _ => null
    };

    /// <summary>Provides the format bounds shared by native validators and editor metadata.</summary>
    /// <param name="format">The normalized format retained by the IR reader.</param>
    /// <returns>Inclusive endpoints when reflection uses a wider integer type, or null for a full-width scalar.</returns>
    internal static (decimal Min, decimal Max)? IntegerRange(string? format) => NarrowInteger(format) switch
    {
        "uint8" => (byte.MinValue, byte.MaxValue),
        "uint16" => (ushort.MinValue, ushort.MaxValue),
        "uint32" => (uint.MinValue, uint.MaxValue),
        "int8" => (sbyte.MinValue, sbyte.MaxValue),
        "int16" => (short.MinValue, short.MaxValue),
        _ => null
    };

    /// <summary>Converts inclusive and exclusive schema limits to native inclusive editor limits.</summary>
    /// <param name="metadata">The target UPROPERTY metadata.</param>
    /// <param name="type">The reflected numeric scalar.</param>
    /// <param name="rules">The optional additional schema bounds.</param>
    private static void AddNumericControls(Dictionary<string, string> metadata, IrPrimitiveType type,
        IrPropertyConstraints? rules)
    {
        if (rules?.MultipleOf is { } step && step > 0 && (type.PrimitiveKind == IrPrimitiveKind.Number ||
            decimal.Truncate(step) == step))
            AddBound(metadata, "Delta", step);
        if (type.PrimitiveKind == IrPrimitiveKind.Number)
        {
            AddFloatingBound(metadata, rules?.Min, rules?.ExclusiveMin, minimum: true);
            AddFloatingBound(metadata, rules?.Max, rules?.ExclusiveMax, minimum: false);
            return;
        }
        var range = IntegerRange(type.Format);
        var lower = range?.Min;
        var upper = range?.Max;
        if (rules?.Min is { } min)
            lower = Math.Max(lower ?? long.MinValue, decimal.Ceiling(min));
        if (rules?.Max is { } max)
            upper = Math.Min(upper ?? long.MaxValue, decimal.Floor(max));
        if (rules?.ExclusiveMin is { } exclusiveMin)
            lower = Math.Max(lower ?? long.MinValue, decimal.Floor(Math.Min(exclusiveMin, long.MaxValue)) + 1);
        if (rules?.ExclusiveMax is { } exclusiveMax)
            upper = Math.Min(upper ?? long.MaxValue, decimal.Ceiling(Math.Max(exclusiveMax, long.MinValue)) - 1);
        AddBound(metadata, "ClampMin", lower);
        AddBound(metadata, "UIMin", lower);
        AddBound(metadata, "ClampMax", upper);
        AddBound(metadata, "UIMax", upper);
    }

    /// <summary>Moves open limits to the next representable double accepted by the wire validator.</summary>
    /// <param name="metadata">The target UPROPERTY metadata.</param>
    /// <param name="inclusive">The optional closed limit.</param>
    /// <param name="exclusive">The optional open limit on the same side.</param>
    /// <param name="minimum">Whether this side is the lower bound.</param>
    private static void AddFloatingBound(Dictionary<string, string> metadata, decimal? inclusive,
        decimal? exclusive, bool minimum)
    {
        if (inclusive is null && exclusive is null)
            return;
        var bound = inclusive is { } closed ? (double)closed : minimum ? double.MinValue : double.MaxValue;
        if (exclusive is { } open)
            bound = minimum ? Math.Max(bound, Math.BitIncrement((double)open)) : Math.Min(bound, Math.BitDecrement((double)open));
        var suffix = minimum ? "Min" : "Max";
        metadata["Clamp" + suffix] = metadata["UI" + suffix] = FormatEditorNumber(bound);
    }

    /// <summary>Expands exponents for UHT's digit-only numeric metadata parser without rounding an open bound.</summary>
    /// <param name="value">A finite editor limit, including the double adjacent to zero.</param>
    /// <returns>The shortest round-trip digits placed around an explicit decimal point.</returns>
    private static string FormatEditorNumber(double value)
    {
        var literal = value.ToString("R", CultureInfo.InvariantCulture);
        var exponentAt = literal.IndexOf('E');
        if (exponentAt < 0)
            return literal;

        var sign = literal[0] == '-' ? "-" : "";
        var digits = literal[sign.Length..exponentAt].Replace(".", "", StringComparison.Ordinal);
        var point = 1 + int.Parse(literal.AsSpan(exponentAt + 1), CultureInfo.InvariantCulture);
        if (point <= 0)
            return sign + "0." + new string('0', -point) + digits;

        return sign + (point < digits.Length ? digits.Insert(point, ".") : digits.PadRight(point, '0'));
    }
}
