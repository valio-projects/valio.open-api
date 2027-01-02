using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.FSharp.Ast.Builders;
using ValIO.Generators.FSharp.Ast.Renderers;
using ValIO.Generators.FSharp.Options;

namespace ValIO.Generators.FSharp.Steps;

/// <summary>
/// Generates one F# file per IR client. Each operation becomes a top-level
/// <c>let</c>-bound function that issues the request via RestSharp.
/// </summary>
public sealed class RestSharpClientStep : ICodeGenerationStep
{
    /// <summary>Converts IR client names to file names.</summary>
    private readonly INamingConverter _namingConverter;

    /// <summary>Prints the F# AST for each generated client.</summary>
    private readonly IFSharpAstRenderer _renderer;

    /// <summary>Maps operation parameters and results to F# types.</summary>
    private readonly FSharpIrTypeMapper _typeMapper;

    /// <inheritdoc />
    public string Name => "fsharp-restsharp-client";

    /// <inheritdoc />
    public int Order => 40;

    /// <summary>Initializes the client step with the shared naming, mapping, and rendering services.</summary>
    /// <param name="namingConverter">The service that normalizes client and operation names.</param>
    /// <param name="renderer">The renderer for generated F# files.</param>
    /// <param name="typeMapper">The mapper for IR types.</param>
    public RestSharpClientStep(
        INamingConverter namingConverter,
        IFSharpAstRenderer renderer,
        FSharpIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
        _typeMapper = typeMapper;
    }

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context)
        => context.Configuration.GenerateClients && context.IrDocument.Clients.Count > 0;

    /// <inheritdoc />
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as FSharpGenerationOptions ?? new FSharpGenerationOptions();
        var builder = new RestSharpClientAstBuilder(_namingConverter, _typeMapper)
        {
            EnumNames = context.IrDocument.Enums.Select(item => item.Name).ToHashSet(StringComparer.Ordinal),
        };
        var diagnosticsModule = opts.TransportDiagnostics ? $"{opts.Namespace}.Api.ValioDiagnostics" : null;
        if (diagnosticsModule is not null)
            context.GeneratedFiles.Add(BuildDiagnosticsFile(diagnosticsModule));

        foreach (var client in context.IrDocument.Clients)
        {
            var typeName = ToClientFileName(client.Name);
            var moduleName = FSharpStepHelper.ApiModuleName(opts, typeName);
            var file = builder.BuildFile(client, moduleName, diagnosticsModule);
            var content = _renderer.Render(file);
            var relativePath = $"{FSharpStepHelper.ApiDir}/{typeName}.fs";
            context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));
        }

        return Task.CompletedTask;
    }

    /// <summary>Emits the runtime support module before the client files that reference it.</summary>
    /// <param name="moduleName">The diagnostics module within the configured namespace.</param>
    /// <returns>The generated shared diagnostics file.</returns>
    /// <exception cref="InvalidOperationException">The embedded runtime source is missing.</exception>
    private static GeneratedFile BuildDiagnosticsFile(string moduleName)
    {
        const string resourceName = "ValIO.FSharp.ValioDiagnostics.fs";
        using var source = typeof(RestSharpClientStep).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing F# runtime resource {resourceName}.");
        using var reader = new StreamReader(source);
        return new GeneratedFile($"{FSharpStepHelper.ApiDir}/ValioDiagnostics.fs",
            $"module {moduleName}\n\n" + reader.ReadToEnd());
    }

    /// <summary>Normalizes an IR client name to the name used for its file and module.</summary>
    /// <param name="clientName">The source name of the client.</param>
    /// <returns>The PascalCase name with its client suffix.</returns>
    private string ToClientFileName(string clientName)
    {
        var pascal = _namingConverter.ToPascalCase(string.IsNullOrWhiteSpace(clientName) ? "Default" : clientName);
        return pascal.EndsWith("Client", StringComparison.Ordinal) ? pascal : pascal + "Client";
    }
}
