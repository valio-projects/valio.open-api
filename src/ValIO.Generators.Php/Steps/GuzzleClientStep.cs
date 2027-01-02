using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.Php.Ast.Builders;
using ValIO.Generators.Php.Ast.Renderers;
using ValIO.Generators.Php.Options;

namespace ValIO.Generators.Php.Steps;

/// <summary>
/// Emits a Guzzle client for each OpenAPI operation group.
/// </summary>
public sealed class GuzzleClientStep : ICodeGenerationStep
{
    /// <summary>Supplies method names to the Guzzle client AST builder.</summary>
    private readonly INamingConverter _namingConverter;

    /// <summary>Renders each generated PHP client AST to source.</summary>
    private readonly IPhpAstRenderer _renderer;

    /// <summary>Maps IR operation argument types to native PHP declarations.</summary>
    private readonly PhpIrTypeMapper _typeMapper;

    /// <inheritdoc />
    public string Name => "php-guzzle-client";

    /// <inheritdoc />
    public int Order => 40;

    /// <summary>Initializes the client step's PHP AST services.</summary>
    /// <param name="namingConverter">The naming convention used for generated operations.</param>
    /// <param name="renderer">The renderer used to emit PHP client source.</param>
    /// <param name="typeMapper">The mapping from IR types to PHP declarations.</param>
    public GuzzleClientStep(INamingConverter namingConverter, IPhpAstRenderer renderer, PhpIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
        _typeMapper = typeMapper;
    }

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context)
    {
        if (!context.Configuration.GenerateClients) return false;
        if (context.IrDocument.Clients.Count == 0) return false;
        var opts = context.PluginOptions as PhpGenerationOptions;
        // Guzzle is the default transport when PHP generation is enabled.
        return opts == null || string.Equals(opts.UseHttpClient, PhpOptionIds.HttpClient.Guzzle, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">A path parameter cannot be encoded with a supported style.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as PhpGenerationOptions ?? new PhpGenerationOptions();
        var builder = new GuzzleClientAstBuilder(_namingConverter, _typeMapper.WithDocument(context.DocumentContext));

        foreach (var client in context.IrDocument.Clients)
        {
            var sourceFile = builder.BuildSourceFile(client, opts.Namespace, opts.TransportDiagnostics);
            var content = _renderer.Render(sourceFile);
            var clientName = string.IsNullOrWhiteSpace(client.Name) ? "ApiClient" : client.Name;
            var fileName = clientName.EndsWith("Api", StringComparison.OrdinalIgnoreCase) ? clientName : clientName + "Api";
            var relativePath = $"Api/{fileName}.php";
            context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));
        }

        if (opts.TransportDiagnostics)
        {
            var runtime = SourceResource.Read(typeof(GuzzleClientStep).Assembly, "ValIO.Resources.guzzle-diagnostics.php");
            var runtimeNamespace = GuzzleClientAstBuilder.BuildRuntimeNamespace(opts.Namespace);
            context.GeneratedFiles.Add(new GeneratedFile("Runtime/GuzzleCallDiagnostics.php",
                runtime.Replace("__VALIO_RUNTIME_NAMESPACE__", runtimeNamespace, StringComparison.Ordinal)));
        }

        if (opts.GenerateComposerJson)
        {
            context.GeneratedFiles.Add(new GeneratedFile("composer.json",
                SourceResource.Read(typeof(GuzzleClientStep).Assembly, "ValIO.Resources.composer.json")));
        }

        return Task.CompletedTask;
    }
}
