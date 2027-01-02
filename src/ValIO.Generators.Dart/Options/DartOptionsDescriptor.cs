using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.Dart.Options;

/// <summary>
/// Parses and validates Dart plugin options from configuration JSON.
/// </summary>
public sealed class DartOptionsDescriptor : IGeneratorOptionsDescriptor
{
    /// <inheritdoc/>
    public object? ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var errorList = new List<string>();
        var opts = new DartGenerationOptions();

        if (rawOptions.TryGetValue("packageName", out var pkg) && pkg.ValueKind == JsonValueKind.String)
        {
            var value = pkg.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                opts.PackageName = value.Trim();
        }

        if (rawOptions.TryGetValue("anyMapping", out var any) && any.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeAnyMapping(any.GetString(), errorList);
            if (normalized != null)
                opts.AnyMapping = normalized;
        }

        if (rawOptions.TryGetValue("transportDiagnostics", out var diagnostics))
        {
            if (diagnostics.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.TransportDiagnostics = diagnostics.GetBoolean();
            else
                errorList.Add("transportDiagnostics must be a boolean");
        }

        errors = errorList.AsReadOnly();
        return opts;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not DartGenerationOptions opts)
            return ["Invalid options type"];

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(opts.PackageName))
            errors.Add("packageName must be set");

        if (opts.AnyMapping != DartOptionIds.AnyMapping.Dynamic
            && opts.AnyMapping != DartOptionIds.AnyMapping.Object
            && opts.AnyMapping != DartOptionIds.AnyMapping.String)
        {
            errors.Add($"anyMapping '{opts.AnyMapping}' is not supported (allowed: dynamic, object, string)");
        }

        return errors.AsReadOnly();
    }

    /// <inheritdoc/>
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new("packageName", "Top-level Dart package name", "generated", false),
        new("anyMapping", "How to map IR Any: dynamic (default), object, or string", "dynamic", false),
        new("transportDiagnostics", "Emit a Dio call observer with safe transport metadata", "false", false, OptionKind.Bool),
    ];

    /// <summary>Resolves an explicit mapping for unconstrained values.</summary>
    /// <param name="value">The option as supplied by the configuration.</param>
    /// <param name="errors">The configuration problems reported by this descriptor.</param>
    /// <returns>The canonical mapping, or null when the value is invalid.</returns>
    private static string? NormalizeAnyMapping(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add("anyMapping cannot be empty");
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "dynamic" => DartOptionIds.AnyMapping.Dynamic,
            "object"  => DartOptionIds.AnyMapping.Object,
            "string"  => DartOptionIds.AnyMapping.String,
            var unknown => Add(errors, $"Unknown anyMapping: '{unknown}'")
        };
    }

    /// <summary>Records a rejected mapping without overriding the existing default.</summary>
    /// <param name="errors">The configuration problems collected during parsing.</param>
    /// <param name="msg">The reason the option was rejected.</param>
    /// <returns>Null to leave the existing value in effect.</returns>
    private static string? Add(List<string> errors, string msg)
    {
        errors.Add(msg);
        return null;
    }
}
