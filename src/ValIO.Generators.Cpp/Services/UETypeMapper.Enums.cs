using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Types;

namespace ValIO.Generators.Cpp.Services;

/// <summary>Retains the exact enum contract when a UEnum name or ordinal differs from the JSON value.</summary>
/// <param name="declaration">The schema containing the original enum values.</param>
/// <param name="native">Whether HTTP parameters can use an explicit native-to-wire switch.</param>
internal sealed class UEEnumType(IrEnum declaration, bool native) : IrType
{
    /// <summary>Gets the enum members used by the generated JSON validator.</summary>
    /// <value>The original declaration before Unreal naming conversions.</value>
    public IrEnum Declaration { get; } = declaration;

    /// <summary>Gets whether UHT can represent the declaration independently of its JSON encoding.</summary>
    /// <value>True when the enum can be used as a typed HTTP parameter.</value>
    public bool Native { get; } = native;

    /// <inheritdoc />
    public override IrType WithConstraints(IrPropertyConstraints? constraints) =>
        new UEEnumType(Declaration, Native) { Constraints = constraints };

    /// <inheritdoc />
    protected override bool EqualsType(IrType other) => ReferenceEquals(Declaration, ((UEEnumType)other).Declaration);

    /// <inheritdoc />
    protected override int GetTypeHashCode() => StringComparer.Ordinal.GetHashCode(Declaration.Name);
}

/// <summary>Classifies enum declarations by the exact wire representations supported by Unreal.</summary>
public sealed partial class UETypeMapper
{
    /// <summary>Stores only enums that require original JSON tokens instead of reflected enum names.</summary>
    private readonly Dictionary<string, UEEnumType> _wireEnums = new(StringComparer.Ordinal);

    /// <summary>Reads both OpenAPI JSON nodes and primitive values from manually constructed contracts.</summary>
    /// <param name="value">The enum member to emit.</param>
    /// <returns>The exact string or invariant decimal representation of this member.</returns>
    public static string EnumText(IrEnumValue value) => value.Value switch
    {
        JsonValue node when node.TryGetValue<string>(out var text) => text,
        JsonNode node => node.ToJsonString(),
        JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString()!,
        JsonElement element => element.GetRawText(),
        _ => Convert.ToString(value.Value, CultureInfo.InvariantCulture) ?? value.Name
    };

    /// <summary>Parses an integer member without rounding or substituting its ordinal.</summary>
    /// <param name="value">The declared member and its numeric wire value.</param>
    /// <returns>The exact signed 64-bit integer used in JSON comparisons.</returns>
    /// <exception cref="NotSupportedException">The declared value cannot be represented as an int64.</exception>
    public static long EnumNumber(IrEnumValue value) =>
        long.TryParse(EnumText(value), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number : throw new NotSupportedException($"Unreal enum member '{value.Name}' needs a signed 64-bit integer.");

    /// <summary>Checks UHT's byte-sized enum range, identifier rules and case-insensitive name table.</summary>
    /// <remarks>
    /// CoreMinimal, standard headers and the Windows platform headers can define object-like macros.
    /// Their names are case-sensitive and expand even inside a scoped expression such as EConstant::PI.
    /// </remarks>
    /// <param name="declaration">The enum before Unreal naming conversions.</param>
    /// <param name="naming">The naming rules used by the enum builder.</param>
    /// <returns>Whether a native declaration can retain every member and UHT's generated maximum sentinel.</returns>
    internal static bool SupportsNativeEnum(IrEnum declaration, UENamingConvention naming)
    {
        if (declaration.Values.Count is 0 or > 255)
            return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefix = naming.EnumName(declaration.Name).Length + 2;
        foreach (var member in declaration.Values)
        {
            var name = naming.PropertyName(member.Name);
            if (name is "PI" or "NULL" or "EOF" or "TRUE" or "FALSE" ||
                string.IsNullOrEmpty(name) || !char.IsAsciiLetter(name[0]) || !name.All(char.IsAsciiLetterOrDigit)
                || prefix + name.Length >= 1024 || !names.Add(name))
                return false;
        }
        return true;
    }

    /// <summary>Reserves dynamic JSON storage for numeric enums and strings that cannot round-trip by name.</summary>
    /// <param name="declaration">The enum whose reflected and wire spellings are being compared.</param>
    private void IndexEnum(IrEnum declaration)
    {
        var native = SupportsNativeEnum(declaration, _naming);
        if (!native || declaration.BaseType == IrEnumBaseType.Integer ||
            declaration.Values.Any(member => !StringComparer.Ordinal.Equals(EnumText(member), _naming.PropertyName(member.Name))))
            _wireEnums.Add(declaration.Name, new UEEnumType(declaration, native));
    }
}
