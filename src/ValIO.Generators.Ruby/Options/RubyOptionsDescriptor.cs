using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.Ruby.Options;

/// <summary>
/// Parses and validates Ruby plugin options used by the generation pipeline.
/// </summary>
public sealed class RubyOptionsDescriptor : IGeneratorOptionsDescriptor
{
    /// <inheritdoc/>
    public object? ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var errorList = new List<string>();
        var opts = new RubyGenerationOptions();

        if (rawOptions.TryGetValue("moduleName", out var module) && module.ValueKind == JsonValueKind.String)
        {
            var value = module.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                opts.ModuleName = value.Trim();
        }

        if (rawOptions.TryGetValue(RubyOptionIds.TransportDiagnostics, out var diagnostics))
        {
            if (diagnostics.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.TransportDiagnostics = diagnostics.GetBoolean();
            else
                errorList.Add($"{RubyOptionIds.TransportDiagnostics} must be a boolean");
        }

        errors = errorList.AsReadOnly();
        return opts;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not RubyGenerationOptions opts)
            return ["Invalid options type"];

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(opts.ModuleName))
            errors.Add("moduleName must be set");

        return errors.AsReadOnly();
    }

    /// <inheritdoc/>
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new("moduleName", "Output module/folder name for generated Ruby files", "generated", false),
        new(RubyOptionIds.TransportDiagnostics, "Generate a metadata-only Faraday diagnostic observer", "false", false, OptionKind.Bool),
    ];
}
