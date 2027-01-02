using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.FSharp.Options;

/// <summary>
/// Parses and validates F# plugin options from configuration.
/// </summary>
public sealed class FSharpOptionsDescriptor : IGeneratorOptionsDescriptor
{
    /// <inheritdoc />
    public object? ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var errorList = new List<string>();
        var opts = new FSharpGenerationOptions();

        if (rawOptions.TryGetValue("namespace", out var ns) && ns.ValueKind == JsonValueKind.String)
        {
            var value = ns.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                opts.Namespace = value.Trim();
        }

        if (rawOptions.TryGetValue(FSharpOptionIds.TransportDiagnostics, out var diagnostics))
        {
            if (diagnostics.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.TransportDiagnostics = diagnostics.GetBoolean();
            else
                errorList.Add($"{FSharpOptionIds.TransportDiagnostics} must be a boolean");
        }

        errors = errorList.AsReadOnly();
        return opts;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not FSharpGenerationOptions opts)
            return ["Invalid options type"];

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(opts.Namespace))
            errors.Add("namespace must be set");

        return errors.AsReadOnly();
    }

    /// <inheritdoc />
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new("namespace", "Top-level F# namespace/module prefix for generated files", FSharpOptionIds.DefaultNamespace, false),
        new(FSharpOptionIds.TransportDiagnostics, "Generate structured HTTP transport diagnostics", "false", false, OptionKind.Bool),
    ];
}
