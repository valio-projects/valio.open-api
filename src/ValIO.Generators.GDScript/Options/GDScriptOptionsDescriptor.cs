using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.GDScript.Options;

/// <summary>Exposes the same Godot target settings to CLI, web and desktop clients.</summary>
public sealed class GDScriptOptionsDescriptor : IGeneratorOptionsDescriptor
{
    /// <summary>Reads target settings and reports unknown keys, duplicate options and type mismatches.</summary>
    /// <param name="rawOptions">The project options object in the generation request.</param>
    /// <param name="errors">The option names that need correction.</param>
    /// <returns>Parsed settings with project defaults for omitted values.</returns>
    public object ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var issues = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var switches = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in rawOptions)
        {
            if (key.ToLowerInvariant() is "generatecontracts" or "transportdiagnostics")
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || !switches.TryAdd(key, value.GetBoolean()))
                    issues.Add($"Expected a single boolean for '{key}'.");
            }
            else if (key.ToLowerInvariant() is not ("stack" or "transport" or "transportpath" or "validationpath"))
                issues.Add($"Unsupported GDScript option '{key}'.");
            else if (value.ValueKind != JsonValueKind.String || !values.TryAdd(key, value.GetString()!.Trim()))
                issues.Add($"Expected a single string for '{key}'.");
        }
        errors = issues;
        return new GDScriptGenerationOptions
        {
            Stack = values.GetValueOrDefault("stack", "godot").ToLowerInvariant(),
            Transport = values.GetValueOrDefault("transport", "httprequest").ToLowerInvariant(),
            TransportPath = values.GetValueOrDefault("transportPath", GDScriptGenerationOptions.DefaultTransportPath),
            ValidationPath = values.GetValueOrDefault("validationPath", GDScriptGenerationOptions.DefaultValidationPath),
            GenerateContracts = switches.GetValueOrDefault("generateContracts", true),
            TransportDiagnostics = switches.GetValueOrDefault("transportDiagnostics")
        };
    }

    /// <summary>Ensures preloads resolve inside the Godot project and match the implemented transport.</summary>
    /// <param name="options">The parsed target settings.</param>
    /// <returns>All detected configuration issues.</returns>
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not GDScriptGenerationOptions config)
            return ["Expected GDScript options."];
        var errors = new List<string>();
        if (config.Stack != "godot") errors.Add("GDScript requires the godot stack.");
        if (config.Transport != "httprequest") errors.Add("Godot requires the httprequest adapter.");
        foreach (var (key, path) in new[] { ("transportPath", config.TransportPath), ("validationPath", config.ValidationPath) })
        {
            if (!path.StartsWith("res://", StringComparison.Ordinal) || !path.EndsWith(".gd", StringComparison.Ordinal) ||
                path[6..].Split('/').Any(s => s is "" or "." or ".." or ".gd" ||
                    s.Any(c => char.IsControl(c) || c is ':' or '"' or '\\' or '#' or '?')))
                errors.Add($"{key} must be a res:// path to a GDScript file inside the project.");
        }
        return errors;
    }

    /// <summary>Describes the target and runtime settings supported by this generator.</summary>
    /// <returns>Project and client options shared by the configuration front ends.</returns>
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new("stack", "Engine API used by generated code.", "godot", false, OptionKind.EnumSingle,
            [new("godot", "Godot 4")], Group: "Project"),
        new("transport", "HTTP adapter injected into the API client.", "httprequest", false, OptionKind.EnumSingle,
            [new("httprequest", "Godot HTTPRequest")], Group: "Client"),
        new("transportPath", "Project-local runtime script preloaded by the client.",
            GDScriptGenerationOptions.DefaultTransportPath, false, Group: "Client"),
        new("validationPath", "Diagnostic result script shared by models and the HTTP transport.",
            GDScriptGenerationOptions.DefaultValidationPath, false, Group: "Client"),
        new("generateContracts", "Emit separate typed requests, parameters and responses for operations.",
            "true", false, OptionKind.Bool, Group: "Client"),
        new("transportDiagnostics", "Emit safe transport events with the OpenAPI route template and validated correlation IDs.",
            "false", false, OptionKind.Bool, Group: "Client")
    ];
}
