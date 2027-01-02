using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.Kotlin.Options;

/// <summary>Parses and describes the Kotlin generator's configuration.</summary>
public sealed class KotlinOptionsDescriptor : IGeneratorOptionsDescriptor
{
    /// <summary>Provides the serialization choices advertised by the descriptor.</summary>
    private static readonly OptionChoice[] SerializationChoices =
    [
        new("kotlinx", "kotlinx.serialization", "kotlin.serialization.kotlinx.desc"),
        new("moshi",   "Moshi",                  "kotlin.serialization.moshi.desc"),
        new("gson",    "Gson",                   "kotlin.serialization.gson.desc"),
    ];

    /// <inheritdoc/>
    public object? ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var errorList = new List<string>();
        var opts = new KotlinGenerationOptions();

        if (rawOptions.TryGetValue("package", out var pkg) && pkg.ValueKind == JsonValueKind.String)
        {
            var value = pkg.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                opts.Package = value.Trim();
        }

        if (rawOptions.TryGetValue("serialization", out var ser) && ser.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeSerialization(ser.GetString(), errorList);
            if (normalized != null)
                opts.Serialization = normalized;
        }

        if (rawOptions.TryGetValue("generateBuildFiles", out var gen))
        {
            if (gen.ValueKind == JsonValueKind.True) opts.GenerateBuildFiles = true;
            else if (gen.ValueKind == JsonValueKind.False) opts.GenerateBuildFiles = false;
            else errorList.Add("generateBuildFiles must be boolean");
        }

        if (rawOptions.TryGetValue("transportDiagnostics", out var diagnostics))
        {
            if (diagnostics.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.TransportDiagnostics = diagnostics.GetBoolean();
            else errorList.Add("transportDiagnostics must be boolean");
        }

        errors = errorList.AsReadOnly();
        return opts;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not KotlinGenerationOptions opts)
            return ["Invalid options type"];

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(opts.Package))
            errors.Add("package must be set");

        if (opts.Serialization != KotlinOptionIds.Serialization.Kotlinx)
            errors.Add($"Serialization '{opts.Serialization}' is not yet supported");

        return errors.AsReadOnly();
    }

    /// <inheritdoc/>
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new(
            Name:           "package",
            Description:    "Root package name for generated Kotlin code.",
            DefaultValue:   "com.example.generated",
            IsRequired:     true,
            Kind:           OptionKind.String,
            DescriptionKey: "kotlin.package.desc",
            Group:          "Project"),

        new(
            Name:           "serialization",
            Description:    "Serialization library (only kotlinx.serialization is fully supported today).",
            DefaultValue:   "kotlinx",
            IsRequired:     true,
            Kind:           OptionKind.EnumSingle,
            Choices:        SerializationChoices,
            DescriptionKey: "kotlin.serialization.desc",
            Group:          "Models"),

        new(
            Name:           "generateBuildFiles",
            Description:    "Emit Gradle/build.kts files alongside sources.",
            DefaultValue:   "false",
            IsRequired:     false,
            Kind:           OptionKind.Bool,
            DescriptionKey: "kotlin.buildFiles.desc",
            Group:          "Project"),

        new(
            Name:           "transportDiagnostics",
            Description:    "Generate typed OkHttp failures retaining their native cause and an optional observer for safe metadata.",
            DefaultValue:   "false",
            IsRequired:     false,
            Kind:           OptionKind.Bool,
            DescriptionKey: "kotlin.transportDiagnostics.desc",
            Group:          "Clients"),
    ];

    /// <summary>Resolves a serializer name and records invalid values.</summary>
    /// <param name="value">The configured serializer.</param>
    /// <param name="errors">The errors associated with the option.</param>
    /// <returns>The canonical name, or null when the input is invalid.</returns>
    private static string? NormalizeSerialization(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add("serialization cannot be empty");
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "kotlinx" or "kotlinx-serialization" or "kotlinx.serialization" => KotlinOptionIds.Serialization.Kotlinx,
            "moshi" => KotlinOptionIds.Serialization.Moshi,
            "gson" => KotlinOptionIds.Serialization.Gson,
            var unknown => AddError(errors, $"Unknown serialization: '{unknown}'")
        };
    }

    /// <summary>Records a parser error while returning an absent result.</summary>
    /// <param name="errors">The configuration errors.</param>
    /// <param name="message">The error to record.</param>
    /// <returns>Null for the invalid option.</returns>
    private static string? AddError(List<string> errors, string message)
    {
        errors.Add(message);
        return null;
    }
}
