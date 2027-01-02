using System.Text.RegularExpressions;
using ValIO.Core.IR;

namespace ValIO.Generators.Cpp.Services;

/// <summary>Checks the two static labels accepted by the ValIO UE HTTP runtime before writing source files.</summary>
internal static partial class UETraceMetadata
{
    /// <summary>Rejects unsafe labels without placing their contents in diagnostic messages.</summary>
    /// <param name="operation">The operation before route substitution and request serialization.</param>
    /// <param name="enabledOption">The generation option that enabled the runtime hook.</param>
    /// <exception cref="InvalidOperationException">The name or route falls outside the runtime's label contract.</exception>
    internal static void Validate(IrOperation operation, string enabledOption)
    {
        var name = operation.OriginalMethodName;
        if (!OperationName().IsMatch(name) || IsIdentifier(name))
            throw new InvalidOperationException($"{enabledOption} requires a static operation name of 1–128 ASCII characters.");

        var path = operation.Path;
        if (path.Length > 256 || path.Contains("//", StringComparison.Ordinal) || !RouteTemplate().IsMatch(path)
            || path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or ".." || IsIdentifier(segment)))
            throw new InvalidOperationException($"{enabledOption} requires a relative OpenAPI path of up to 256 ASCII characters with placeholders for IDs.");
    }

    /// <summary>Detects literal numeric IDs and both common wire representations of UUIDs.</summary>
    /// <param name="value">One nonempty operation label or route segment.</param>
    /// <returns>True when the entire value resembles a concrete resource identifier.</returns>
    private static bool IsIdentifier(string value) =>
        value.All(char.IsAsciiDigit) || Guid.TryParseExact(value, "N", out _) || Guid.TryParseExact(value, "D", out _);

    /// <summary>Restricts the stable, pre-affix operation name to the runtime's label alphabet.</summary>
    /// <returns>A matcher for a single operation name.</returns>
    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OperationName();

    /// <summary>Allows path literals and named placeholders while excluding queries, fragments and authorities.</summary>
    /// <returns>A matcher for the complete route template, including any trailing slash.</returns>
    [GeneratedRegex(@"\A/(?:[A-Za-z0-9._~/-]|\{[A-Za-z0-9._-]+\})*\z", RegexOptions.CultureInvariant)]
    private static partial Regex RouteTemplate();
}
