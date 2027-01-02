using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.Java.Options;

/// <summary>Parses and describes the Java generator's project and client settings.</summary>
public sealed class JavaOptionsDescriptor : IGeneratorOptionsDescriptor
{
    /// <summary>Lists the transports implemented by the Java generator.</summary>
    private static readonly OptionChoice[] HttpClientChoices =
    [
        new("okhttp", "OkHttp 3.x", "java.httpClient.okhttp.desc"),
    ];

    /// <inheritdoc/>
    public object? ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var errorList = new List<string>();
        var opts = new JavaGenerationOptions();

        if (rawOptions.TryGetValue("package", out var pkg) && pkg.ValueKind == JsonValueKind.String)
        {
            var raw = pkg.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
                opts.Package = raw.Trim().Trim('.');
        }

        if (rawOptions.TryGetValue("useHttpClient", out var http) && http.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeHttpClient(http.GetString(), errorList);
            if (normalized != null)
                opts.UseHttpClient = normalized;
        }

        if (rawOptions.TryGetValue("generateBuildFiles", out var gen))
        {
            opts.GenerateBuildFiles = gen.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when bool.TryParse(gen.GetString(), out var b) => b,
                _ => opts.GenerateBuildFiles,
            };
        }

        if (rawOptions.TryGetValue("transportDiagnostics", out var diagnostics))
        {
            if (diagnostics.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.TransportDiagnostics = diagnostics.GetBoolean();
            else
                errorList.Add("Option 'transportDiagnostics' must be a boolean.");
        }

        errors = errorList.AsReadOnly();
        return opts;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not JavaGenerationOptions opts) return ["Invalid options type"];
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(opts.Package))
            errors.Add("Option 'package' must not be empty");
        if (string.IsNullOrWhiteSpace(opts.UseHttpClient))
            errors.Add("Option 'useHttpClient' must not be empty");
        return errors.AsReadOnly();
    }

    /// <inheritdoc/>
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new(
            Name:           "package",
            Description:    "Root Java package for generated classes (com.example.api).",
            DefaultValue:   "com.example.generated",
            IsRequired:     true,
            Kind:           OptionKind.String,
            DescriptionKey: "java.package.desc",
            Group:          "Project"),

        new(
            Name:           "useHttpClient",
            Description:    "HTTP client implementation.",
            DefaultValue:   "okhttp",
            IsRequired:     true,
            Kind:           OptionKind.EnumSingle,
            Choices:        HttpClientChoices,
            DescriptionKey: "java.httpClient.desc",
            Group:          "Clients"),

        new(
            Name:           "transportDiagnostics",
            Description:    "Generate typed OkHttp failures retaining their native cause and an optional observer for safe metadata.",
            DefaultValue:   "false",
            IsRequired:     false,
            Kind:           OptionKind.Bool,
            Group:          "Clients"),

        new(
            Name:           "generateBuildFiles",
            Description:    "Also emit build.gradle.kts + gradle.properties with required dependencies.",
            DefaultValue:   "false",
            IsRequired:     false,
            Kind:           OptionKind.Bool,
            DescriptionKey: "java.buildFiles.desc",
            Group:          "Project"),
    ];

    /// <summary>Maps supported aliases to the canonical OkHttp identifier.</summary>
    /// <param name="value">The raw option value.</param>
    /// <param name="errors">The destination for invalid option diagnostics.</param>
    /// <returns>The canonical transport name or null on error.</returns>
    private static string? NormalizeHttpClient(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add("Option 'useHttpClient' must not be empty");
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "okhttp" or "okhttp3" or "ok-http" => JavaOptionIds.HttpClient.OkHttp,
            var unknown => AddError(errors, $"Unknown Java HTTP client: '{unknown}'"),
        };
    }

    /// <summary>Reports a transport selection error while leaving the option unset.</summary>
    /// <param name="errors">The destination for option errors.</param>
    /// <param name="message">The validation message.</param>
    /// <returns>Null for the rejected value.</returns>
    private static string? AddError(List<string> errors, string message)
    {
        errors.Add(message);
        return null;
    }
}
