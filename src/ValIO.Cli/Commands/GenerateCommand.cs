using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ValIO.Application.Services;
using ValIO.Configuration.Interfaces;
using ValIO.Core.Models;
using ValIO.Output.Abstractions;

namespace ValIO.Cli.Commands;

/// <summary>Controls how the CLI materializes generated files.</summary>
public enum OutputFormat
{
    /// <summary>Detects ZIP output from a .zip extension and otherwise writes a directory.</summary>
    Auto,
    /// <summary>Writes generated files to a directory.</summary>
    Folder,
    /// <summary>Writes generated files to a ZIP file.</summary>
    Zip
}

/// <summary>Runs code generation from explicit input or from projects in a configuration file.</summary>
public sealed class GenerateCommand : Command
{
    /// <summary>Registers generation options and binds the CLI invocation to the generation pipeline.</summary>
    /// <param name="serviceProvider">The shared command services.</param>
    public GenerateCommand(IServiceProvider serviceProvider)
        : base("generate", "Generate code from OpenAPI schema")
    {
        var schemaOption = new Option<string?>("--schema", "-s")
        {
            Description = "Path or URL to OpenAPI schema file (required if not using --config)"
        };

        var outputOption = new Option<string?>("--output", "-o")
        {
            Description = "Output directory path or .zip file path (required if not using --config)"
        };

        var languageOption = new Option<string?>("--language", "-l")
        {
            Description = "Target programming language id (e.g. typescript, csharp)"
        };

        var configOption = new Option<FileInfo?>("--config", "-c")
        {
            Description = "Path to configuration file (JSON or YAML)"
        };

        var projectsOption = new Option<string[]>("--projects", "-p")
        {
            Description = "Project name(s) from configuration file.",
            AllowMultipleArgumentsPerToken = true
        };

        var formatOption = new Option<OutputFormat>("--format")
        {
            Description = "Output format: folder, zip, or auto (detect from --output extension). Default: auto.",
            DefaultValueFactory = _ => OutputFormat.Auto
        };

        var zipOption = new Option<bool>("--zip")
        {
            Description = "Shortcut for --format=zip."
        };

        var allowHooksOption = new Option<bool>("--allow-hooks")
        {
            Description = "Run generation hooks from a config file you trust."
        };

        var skipHooksOption = new Option<bool>("--skip-hooks")
        {
            Description = "Generate from a config file without running its hooks."
        };

        Options.Add(schemaOption);
        Options.Add(outputOption);
        Options.Add(languageOption);
        Options.Add(configOption);
        Options.Add(projectsOption);
        Options.Add(formatOption);
        Options.Add(zipOption);
        Options.Add(allowHooksOption);
        Options.Add(skipHooksOption);

        SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
        {
            var schema = parseResult.GetValue(schemaOption);
            var output = parseResult.GetValue(outputOption);
            var languageId = parseResult.GetValue(languageOption);
            var configFile = parseResult.GetValue(configOption);
            var projectNames = parseResult.GetValue(projectsOption) ?? Array.Empty<string>();
            var format = parseResult.GetValue(formatOption);
            var zip = parseResult.GetValue(zipOption);
            if (zip) format = OutputFormat.Zip;
            var allowHooks = parseResult.GetValue(allowHooksOption);
            var skipHooks = parseResult.GetValue(skipHooksOption);

            var logger = serviceProvider.GetRequiredService<ILogger<GenerateCommand>>();
            if (allowHooks && skipHooks)
            {
                logger.LogError("--allow-hooks and --skip-hooks are mutually exclusive");
                return 1;
            }

            if (configFile is null && (allowHooks || skipHooks))
            {
                logger.LogError("--allow-hooks and --skip-hooks require --config");
                return 1;
            }

            try
            {
                var orchestrator = serviceProvider.GetRequiredService<IGenerationOrchestrator>();
                var sinkFactory = serviceProvider.GetRequiredService<IOutputSinkFactory>();
                if (configFile is not null)
                {
                    var configLoader = serviceProvider.GetRequiredService<IConfigurationLoader>();
                    var selection = new ProjectSelection(configFile, projectNames, schema, output, format, allowHooks, skipHooks);
                    return await GenerateConfiguredAsync(selection, configLoader, orchestrator, sinkFactory, logger, cancellationToken);
                }

                if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(languageId))
                {
                    logger.LogError("--schema, --output, and --language are required when not using --config");
                    return 1;
                }

                var quickConfig = new GenerationConfiguration
                {
                    LanguageId = languageId,
                    OutputPath = output,
                    GenerateModels = true,
                    GenerateClients = true,
                    GenerateEnums = true
                };

                var quickResult = await orchestrator.GenerateAsync(quickConfig, schema, cancellationToken);
                if (!quickResult.Success)
                {
                    logger.LogError("{Error}", quickResult.ErrorMessage);
                    return 1;
                }

                await WriteResultAsync(sinkFactory, ResolveTarget(output, format), quickResult, logger, cancellationToken);
                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogError("Generation cancelled");
                return 1;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An error occurred during code generation");
                return 1;
            }
        });
    }

    /// <summary>Validates every selected project and its config before running any generation or hooks.</summary>
    /// <param name="selection">The config file, project selection, and CLI overrides.</param>
    /// <param name="configLoader">The loader used to parse configs and map language options.</param>
    /// <param name="orchestrator">The generator used to produce files.</param>
    /// <param name="sinkFactory">The factory used to materialize the output.</param>
    /// <param name="logger">The CLI diagnostic logger.</param>
    /// <param name="cancellationToken">The CLI invocation cancellation token.</param>
    /// <returns>Zero on success, or one when validation or generation fails.</returns>
    /// <exception cref="OperationCanceledException">The CLI invocation was cancelled.</exception>
    /// <exception cref="IOException">The configuration could not be read or the output could not be written.</exception>
    /// <exception cref="InvalidOperationException">The configuration file could not be parsed.</exception>
    private static async Task<int> GenerateConfiguredAsync(
        ProjectSelection selection,
        IConfigurationLoader configLoader,
        IGenerationOrchestrator orchestrator,
        IOutputSinkFactory sinkFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var config = await configLoader.LoadConfigFromFileAsync(selection.ConfigFile.FullName);
        logger.LogInformation("Configuration loaded from: {ConfigPath}", selection.ConfigFile.FullName);
        if (config.Projects is not { Count: > 0 })
        {
            logger.LogError("Configuration file contains no projects");
            return 1;
        }

        var notFound = selection.ProjectNames.Where(name => !config.Projects.ContainsKey(name)).ToArray();
        if (notFound.Length > 0)
        {
            logger.LogError("Project(s) not found: {Projects}. Available: {Available}",
                string.Join(", ", notFound), string.Join(", ", config.Projects.Keys));
            return 1;
        }

        var projectNames = selection.ProjectNames.Length == 0
            ? config.Projects.Keys.ToArray()
            : selection.ProjectNames.Distinct(StringComparer.Ordinal).ToArray();
        var projects = new List<ProjectGeneration>(projectNames.Length);
        foreach (var projectName in projectNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var projectConfig = config.Projects[projectName];
                var generationConfig = configLoader.MapToGenerationConfiguration(projectConfig);
                var schema = string.IsNullOrWhiteSpace(selection.Schema) ? projectConfig.Schema : selection.Schema;
                if (string.IsNullOrWhiteSpace(schema))
                    throw new InvalidOperationException("Schema path is required");

                if (!string.IsNullOrWhiteSpace(selection.Output))
                    generationConfig.OutputPath = selection.Output;

                var target = ResolveTarget(generationConfig.OutputPath, selection.Format);
                var hooks = projectConfig.Hooks;
                var hasHooks = hooks is not null && (hooks.BeforeGenerate.Count > 0 || hooks.AfterGenerate.Count > 0);
                var runner = selection.AllowHooks && hasHooks
                    ? new GenerationHookRunner(hooks!, projectName, selection.ConfigFile.DirectoryName!, target)
                    : null;

                projects.Add(new ProjectGeneration(projectName, schema, generationConfig, target, hasHooks, runner));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or NotSupportedException)
            {
                logger.LogError("Invalid configuration for project {ProjectName}: {Reason}", projectName, ex.Message);
            }
        }

        if (projects.Count != projectNames.Length)
            return 1;

        if (!selection.AllowHooks && !selection.SkipHooks && projects.Any(project => project.HasHooks))
        {
            logger.LogError("Selected projects define generation hooks. Use --allow-hooks for a trusted config or --skip-hooks to generate without running them");
            return 1;
        }

        var hasErrors = false;
        foreach (var project in projects)
        {
            if (!await GenerateProjectAsync(project, orchestrator, sinkFactory, logger, cancellationToken))
                hasErrors = true;
        }

        return hasErrors ? 1 : 0;
    }

    /// <summary>Executes the pre-generation phase, generates and writes the code, then executes the post-generation phase.</summary>
    /// <param name="project">The project's resolved generation and output settings.</param>
    /// <param name="orchestrator">The generator used to produce files.</param>
    /// <param name="sinkFactory">The factory used to materialize the output.</param>
    /// <param name="logger">The CLI diagnostic logger.</param>
    /// <param name="cancellationToken">The CLI invocation cancellation token.</param>
    /// <returns>Whether generation and both hook phases succeeded or continued by policy.</returns>
    /// <exception cref="OperationCanceledException">The CLI invocation was cancelled.</exception>
    /// <exception cref="IOException">The output could not be written.</exception>
    private static async Task<bool> GenerateProjectAsync(
        ProjectGeneration project,
        IGenerationOrchestrator orchestrator,
        IOutputSinkFactory sinkFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        logger.LogInformation("Using project: {ProjectName}", project.Name);
        if (project.HookRunner is not null && !await project.HookRunner.RunBeforeAsync(logger, cancellationToken))
            return false;

        var result = await orchestrator.GenerateAsync(project.Configuration, project.Schema, cancellationToken);
        if (!result.Success)
        {
            logger.LogError("{Error}", result.ErrorMessage);
            return false;
        }

        await WriteResultAsync(sinkFactory, project.Target, result, logger, cancellationToken);
        return project.HookRunner is null || await project.HookRunner.RunAfterAsync(logger, cancellationToken);
    }

    /// <summary>Writes generated files and closes the sink before returning to the caller.</summary>
    /// <param name="sinkFactory">The factory for the output sink.</param>
    /// <param name="target">The resolved output target.</param>
    /// <param name="result">The generated files to write.</param>
    /// <param name="logger">The CLI diagnostic logger.</param>
    /// <param name="cancellationToken">The CLI invocation cancellation token.</param>
    /// <returns>A task that completes once the artifact is closed.</returns>
    /// <exception cref="OperationCanceledException">The CLI invocation was cancelled.</exception>
    /// <exception cref="IOException">The output could not be written.</exception>
    private static async Task WriteResultAsync(
        IOutputSinkFactory sinkFactory,
        OutputTarget target,
        OrchestrationResult result,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await using (var sink = sinkFactory.Create(target))
        {
            await sink.WriteAsync(result.Files, cancellationToken);
        }
        logger.LogInformation("Wrote {Count} files to {Output}", result.Files.Count, target.Path);
    }

    /// <summary>Resolves the absolute target shared by the hooks and output sink.</summary>
    /// <param name="outputPath">The output path relative to the CLI invocation directory, or an absolute path.</param>
    /// <param name="format">The requested output mode, including any CLI override.</param>
    /// <returns>An absolute folder or ZIP target with its final extension.</returns>
    /// <exception cref="ArgumentException">The output path is invalid.</exception>
    /// <exception cref="IOException">The output path cannot be resolved.</exception>
    /// <exception cref="NotSupportedException">The output path syntax is unsupported.</exception>
    private static OutputTarget ResolveTarget(string? outputPath, OutputFormat format)
    {
        var path = string.IsNullOrWhiteSpace(outputPath) ? "." : outputPath;
        var hasZipExtension = path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (format == OutputFormat.Folder || (format != OutputFormat.Zip && !hasZipExtension))
            return OutputTarget.Folder(Path.GetFullPath(path));

        return OutputTarget.ZipPath(Path.GetFullPath(hasZipExtension ? path : path + ".zip"));
    }

    /// <summary>Captures the CLI options for generation from a config file.</summary>
    /// <param name="ConfigFile">The config file explicitly selected by the user.</param>
    /// <param name="ProjectNames">The selected project names, or an empty array to select every project.</param>
    /// <param name="Schema">The optional schema override.</param>
    /// <param name="Output">The optional output path override.</param>
    /// <param name="Format">The requested output format.</param>
    /// <param name="AllowHooks">Whether hooks were explicitly authorized.</param>
    /// <param name="SkipHooks">Whether to generate while omitting hook execution.</param>
    private sealed record ProjectSelection(
        FileInfo ConfigFile,
        string[] ProjectNames,
        string? Schema,
        string? Output,
        OutputFormat Format,
        bool AllowHooks,
        bool SkipHooks);

    /// <summary>Captures a selected project after config preflight and before any hooks run.</summary>
    /// <param name="Name">The project's config key.</param>
    /// <param name="Schema">The schema file path or URL.</param>
    /// <param name="Configuration">The mapped settings for the generator.</param>
    /// <param name="Target">The effective output target.</param>
    /// <param name="HasHooks">Whether the config contains hooks for this project.</param>
    /// <param name="HookRunner">The trusted phase runner, when available.</param>
    private sealed record ProjectGeneration(
        string Name,
        string Schema,
        GenerationConfiguration Configuration,
        OutputTarget Target,
        bool HasHooks,
        GenerationHookRunner? HookRunner);
}
