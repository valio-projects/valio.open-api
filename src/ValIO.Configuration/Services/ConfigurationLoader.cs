using System.Text.Json;
using Microsoft.Extensions.Logging;
using ValIO.Configuration.Interfaces;
using ValIO.Configuration.Models;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace ValIO.Configuration.Services;

/// <summary>Reads configuration files and maps each project's settings to generator options.</summary>
public class ConfigurationLoader : IConfigurationLoader
{
    /// <summary>Reports configuration failures without disclosing hook command lines.</summary>
    private readonly ILogger<ConfigurationLoader> _logger;
    /// <summary>Provides language-specific option parsers.</summary>
    private readonly IGeneratorRegistry _registry;
    /// <summary>Reads both supported naming conventions and typed plugin options from YAML.</summary>
    private readonly IDeserializer _yamlDeserializer;
    /// <summary>Reads project settings from JSON with matching property names.</summary>
    private readonly JsonSerializerOptions _jsonOptions;

    /// <summary>Initializes the JSON and YAML loaders for the installed generator plugins.</summary>
    /// <param name="logger">The logger for configuration diagnostics.</param>
    /// <param name="registry">The registry used to resolve language-specific options.</param>
    public ConfigurationLoader(ILogger<ConfigurationLoader> logger, IGeneratorRegistry registry)
    {
        _logger = logger;
        _registry = registry;
        _yamlDeserializer = new DeserializerBuilder()
            .WithCaseInsensitivePropertyMatching()
            .WithDuplicateKeyChecking()
            .WithAttemptingUnquotedStringTypeDeserialization()
            .WithTypeConverter(new YamlOptionValueConverter())
            .Build();
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            AllowDuplicateProperties = false
        };
    }

    /// <summary>Reads a JSON or YAML configuration based on its file extension.</summary>
    /// <param name="filePath">The input configuration path.</param>
    /// <returns>The configured projects with hooks preserved as data.</returns>
    /// <exception cref="ArgumentException">The path is empty.</exception>
    /// <exception cref="FileNotFoundException">The file is unavailable.</exception>
    /// <exception cref="NotSupportedException">The file has an unsupported extension.</exception>
    /// <exception cref="InvalidOperationException">The configuration cannot be parsed.</exception>
    public async Task<ValIOConfig> LoadConfigFromFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path cannot be null or empty", nameof(filePath));

        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Configuration file not found: {filePath}");

        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        var content = await File.ReadAllTextAsync(filePath);

        return extension switch
        {
            ".json" => LoadConfigFromJson(content),
            ".yaml" or ".yml" => LoadConfigFromYaml(content),
            _ => throw new NotSupportedException($"Configuration file format not supported: {extension}")
        };
    }

    /// <summary>Deserializes project settings from JSON.</summary>
    /// <param name="json">The serialized configuration.</param>
    /// <returns>The configured projects.</returns>
    /// <exception cref="ArgumentException">The input is empty.</exception>
    /// <exception cref="InvalidOperationException">The input is not a valid JSON configuration.</exception>
    public ValIOConfig LoadConfigFromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("JSON content cannot be null or empty", nameof(json));

        try
        {
            var config = JsonSerializer.Deserialize<ValIOConfig>(json, _jsonOptions);
            if (config == null)
                throw new InvalidOperationException("Failed to deserialize configuration");

            return config;
        }
        catch (JsonException ex)
        {
            var line = ex.LineNumber.GetValueOrDefault() + 1;
            _logger.LogError("Failed to parse JSON configuration at line {Line}", line);
            throw new InvalidOperationException($"Invalid JSON configuration at line {line}");
        }
    }

    /// <summary>Deserializes project settings from YAML while accepting camelCase and PascalCase keys.</summary>
    /// <param name="yaml">The serialized configuration.</param>
    /// <returns>The configured projects.</returns>
    /// <exception cref="ArgumentException">The input is empty.</exception>
    /// <exception cref="InvalidOperationException">The input is not a valid YAML configuration.</exception>
    public ValIOConfig LoadConfigFromYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new ArgumentException("YAML content cannot be null or empty", nameof(yaml));

        try
        {
            var config = _yamlDeserializer.Deserialize<ValIOConfig>(yaml);
            if (config == null)
                throw new InvalidOperationException("Failed to deserialize configuration");

            return config;
        }
        catch (YamlException ex)
        {
            _logger.LogError("Failed to parse YAML configuration at line {Line}, column {Column}",
                ex.Start.Line, ex.Start.Column);
            throw new InvalidOperationException($"Invalid YAML configuration at line {ex.Start.Line}, column {ex.Start.Column}");
        }
    }

    /// <summary>Validates project hooks and maps the generator settings to a language-specific configuration.</summary>
    /// <param name="projectConfig">The project's settings from the config file.</param>
    /// <returns>The generator configuration with hooks kept in the project settings.</returns>
    /// <exception cref="ArgumentNullException">The project settings are missing.</exception>
    /// <exception cref="InvalidOperationException">A hook or plugin option is invalid, or the language is unknown.</exception>
    public GenerationConfiguration MapToGenerationConfiguration(ProjectConfig projectConfig)
    {
        ArgumentNullException.ThrowIfNull(projectConfig);
        projectConfig.Hooks?.Validate();

        // Resolve the language plugin before parsing its options.
        var languageId = !string.IsNullOrWhiteSpace(projectConfig.Language)
            ? projectConfig.Language
            : "typescript";

        var plugin = _registry.FindPlugin(languageId)
            ?? throw new InvalidOperationException(
                $"Unknown language: '{languageId}'. Available: {string.Join(", ", _registry.AllPlugins.Select(p => p.LanguageId))}");

        var rawOptions = projectConfig.Options ?? new Dictionary<string, JsonElement>();
        var pluginOptions = plugin.OptionsDescriptor.ParseOptions(rawOptions, out var optionErrors);
        if (optionErrors.Count > 0)
            throw new InvalidOperationException(
                $"Invalid options for '{languageId}': {string.Join(", ", optionErrors)}");

        var generationConfig = new GenerationConfiguration
        {
            LanguageId = languageId,
            PluginOptions = pluginOptions,
            OutputPath = projectConfig.OutputPath,
            Namespace = projectConfig.Namespace,
            GenerateModels = projectConfig.GenerateModels,
            GenerateClients = projectConfig.GenerateClients,
            GenerateEnums = projectConfig.GenerateModels
        };

        if (projectConfig.FileOrganization != null)
        {
            generationConfig.FileOrganization = new FileOrganization
            {
                GroupingStrategy = ParseFileGroupingStrategy(projectConfig.FileOrganization.GroupingStrategy),
                SeparateModels = projectConfig.FileOrganization.SeparateModels,
                SeparateClients = projectConfig.FileOrganization.SeparateClients,
                ModelsPath = projectConfig.FileOrganization.ModelsPath,
                ClientsPath = projectConfig.FileOrganization.ClientsPath,
                SchemasPath = projectConfig.FileOrganization.SchemasPath
            };
        }

        if (projectConfig.NamingConvention != null)
        {
            var nc = projectConfig.NamingConvention;
            generationConfig.NamingConvention = new NamingConventions
            {
                Models = ParseNamingConvention(nc.Models),
                Properties = ParseNamingConvention(nc.Properties),
                Methods = ParseNamingConvention(nc.Methods),
                Enums = ParseNamingConvention(nc.Enums),
                ModelPrefix = NormalizeAffix(nc.ModelPrefix),
                ModelSuffix = NormalizeAffix(nc.ModelSuffix),
                MethodPrefix = NormalizeAffix(nc.MethodPrefix),
                MethodSuffix = NormalizeAffix(nc.MethodSuffix),
                EnumPrefix = NormalizeAffix(nc.EnumPrefix),
                EnumSuffix = NormalizeAffix(nc.EnumSuffix)
            };
        }

        return generationConfig;
    }

    /// <summary>Trims an optional naming affix and normalizes missing values.</summary>
    /// <param name="affix">A prefix or suffix supplied by the user.</param>
    /// <returns>The trimmed string or an empty string.</returns>
    private static string NormalizeAffix(string? affix)
        => string.IsNullOrWhiteSpace(affix) ? string.Empty : affix.Trim();

    /// <summary>Maps a serialized grouping strategy to the generator setting.</summary>
    /// <param name="strategy">The optional configuration value.</param>
    /// <returns>The selected grouping or single-file mode.</returns>
    private static FileGroupingStrategy ParseFileGroupingStrategy(string? strategy)
    {
        return strategy?.ToLowerInvariant() switch
        {
            "bytag" or "by-tag" => FileGroupingStrategy.ByTag,
            "byroute" or "by-route" => FileGroupingStrategy.ByRoute,
            "singlefile" or "single-file" => FileGroupingStrategy.SingleFile,
            _ => FileGroupingStrategy.SingleFile
        };
    }

    /// <summary>Maps a serialized identifier convention to the generator setting.</summary>
    /// <param name="convention">The optional configuration value.</param>
    /// <returns>The selected convention or PascalCase.</returns>
    private static NamingConvention ParseNamingConvention(string? convention)
    {
        return convention?.ToLowerInvariant() switch
        {
            "pascalcase" or "pascal-case" => NamingConvention.PascalCase,
            "camelcase" or "camel-case" => NamingConvention.CamelCase,
            "snakecase" or "snake-case" => NamingConvention.SnakeCase,
            "kebabcase" or "kebab-case" => NamingConvention.KebabCase,
            _ => NamingConvention.PascalCase
        };
    }
}
