using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.Python.Options;

/// <summary>Describes and validates the configuration accepted by the Python generator.</summary>
public sealed class PythonOptionsDescriptor : IGeneratorOptionsDescriptor
{
    /// <summary>Lists the HTTPX client modes available to generated operations.</summary>
    private static readonly OptionChoice[] HttpxModeChoices =
    [
        new("async", "httpx.AsyncClient (async)", "python.httpxMode.async.desc"),
        new("sync",  "httpx.Client (sync)",       "python.httpxMode.sync.desc"),
    ];

    /// <summary>Lists selectable validation libraries, including reserved backends.</summary>
    private static readonly OptionChoice[] ValidatorChoices =
    [
        new("pydantic", "Pydantic v2", "python.validator.pydantic.desc"),
        new("msgspec",  "msgspec",      "python.validator.msgspec.desc"),
    ];

    /// <summary>Lists Python versions supported by the generated syntax.</summary>
    private static readonly OptionChoice[] PythonVersionChoices =
    [
        new("3.10", "Python 3.10", null),
        new("3.11", "Python 3.11", null),
        new("3.12", "Python 3.12", null),
        new("3.13", "Python 3.13", null),
    ];

    /// <inheritdoc />
    public object? ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var errorList = new List<string>();
        var opts = new PythonGenerationOptions();

        if (rawOptions.TryGetValue("pythonVersion", out var pyVersion) && pyVersion.ValueKind == JsonValueKind.String)
        {
            var value = pyVersion.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                opts.PythonVersion = value.Trim();
        }

        if (rawOptions.TryGetValue("httpxMode", out var mode) && mode.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeHttpxMode(mode.GetString(), errorList);
            if (normalized != null)
                opts.HttpxMode = normalized;
        }

        if (rawOptions.TryGetValue("transportDiagnostics", out var diagnostics))
        {
            if (diagnostics.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.TransportDiagnostics = diagnostics.GetBoolean();
            else
                errorList.Add("Option 'transportDiagnostics' must be a boolean");
        }

        if (rawOptions.TryGetValue("validator", out var validator) && validator.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeValidator(validator.GetString(), errorList);
            if (normalized != null)
                opts.Validator = normalized;
        }

        if (rawOptions.TryGetValue("rootModule", out var rootModule) && rootModule.ValueKind == JsonValueKind.String)
        {
            var value = rootModule.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                opts.RootModule = value.Trim();
        }

        errors = errorList.AsReadOnly();
        return opts;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not PythonGenerationOptions opts)
            return ["Invalid options type"];

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(opts.PythonVersion))
            errors.Add("pythonVersion must be set");

        if (opts.HttpxMode != PythonOptionIds.HttpxMode.Async &&
            opts.HttpxMode != PythonOptionIds.HttpxMode.Sync)
            errors.Add($"Unknown httpxMode: '{opts.HttpxMode}'");

        if (opts.Validator != PythonOptionIds.Validator.Pydantic)
            errors.Add($"Validator '{opts.Validator}' is not yet supported");

        if (string.IsNullOrWhiteSpace(opts.RootModule))
            errors.Add("rootModule must be set");

        return errors.AsReadOnly();
    }

    /// <inheritdoc />
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new(
            Name:           "pythonVersion",
            Description:    "Target Python version. Generated syntax assumes 3.10+ features.",
            DefaultValue:   "3.11",
            IsRequired:     true,
            Kind:           OptionKind.EnumSingle,
            Choices:        PythonVersionChoices,
            DescriptionKey: "python.version.desc",
            Group:          "Runtime"),

        new(
            Name:           "httpxMode",
            Description:    "Generate async or sync httpx clients.",
            DefaultValue:   "async",
            IsRequired:     true,
            Kind:           OptionKind.EnumSingle,
            Choices:        HttpxModeChoices,
            DescriptionKey: "python.httpxMode.desc",
            Group:          "Clients"),

        new(
            Name:           "transportDiagnostics",
            Description:    "Emit an optional HTTPX observer for call stages and safe failure metadata.",
            DefaultValue:   "false",
            IsRequired:     false,
            Kind:           OptionKind.Bool,
            Group:          "Clients"),

        new(
            Name:           "validator",
            Description:    "Model validator library (Pydantic v2 fully supported).",
            DefaultValue:   "pydantic",
            IsRequired:     true,
            Kind:           OptionKind.EnumSingle,
            Choices:        ValidatorChoices,
            DescriptionKey: "python.validator.desc",
            Group:          "Models"),

        new(
            Name:           "rootModule",
            Description:    "Top-level Python module name for generated package.",
            DefaultValue:   "generated",
            IsRequired:     true,
            Kind:           OptionKind.String,
            DescriptionKey: "python.rootModule.desc",
            Group:          "Project"),
    ];

    /// <summary>Normalizes an HTTPX mode while collecting configuration errors.</summary>
    /// <param name="value">The supplied mode.</param>
    /// <param name="errors">The error collection for the current parse.</param>
    /// <returns>The canonical mode or null if invalid.</returns>
    private static string? NormalizeHttpxMode(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add("httpxMode cannot be empty");
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "async" => PythonOptionIds.HttpxMode.Async,
            "sync" => PythonOptionIds.HttpxMode.Sync,
            var unknown => AddError(errors, $"Unknown httpxMode: '{unknown}'")
        };
    }

    /// <summary>Resolves the configured validation library and its aliases.</summary>
    /// <param name="value">The supplied library name.</param>
    /// <param name="errors">The error collection for the current parse.</param>
    /// <returns>The canonical library name or null if invalid.</returns>
    private static string? NormalizeValidator(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add("validator cannot be empty");
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "pydantic" or "pydantic2" or "pydantic-v2" => PythonOptionIds.Validator.Pydantic,
            "msgspec" => PythonOptionIds.Validator.Msgspec,
            var unknown => AddError(errors, $"Unknown validator: '{unknown}'")
        };
    }

    /// <summary>Records a parse failure and leaves the option at its default.</summary>
    /// <param name="errors">The error collection for the current parse.</param>
    /// <param name="message">The configuration error to report.</param>
    /// <returns>Null to signal an invalid supplied value.</returns>
    private static string? AddError(List<string> errors, string message)
    {
        errors.Add(message);
        return null;
    }
}
