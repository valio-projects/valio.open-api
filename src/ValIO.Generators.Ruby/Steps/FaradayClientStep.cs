using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.Ruby.Ast.Builders;
using ValIO.Generators.Ruby.Ast.Renderers;
using ValIO.Generators.Ruby.Options;

namespace ValIO.Generators.Ruby.Steps;

/// <summary>
/// Generates one Ruby file per IR client. Each file holds a
/// <c>{Tag}Service</c> class that wraps a Faraday connection and exposes one
/// method per operation.
/// </summary>
public sealed class FaradayClientStep : ICodeGenerationStep
{
    /// <summary>Converts operation and group names to Ruby identifiers and paths.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Renders the generated service declarations.</summary>
    private readonly IRubyAstRenderer _renderer;
    /// <summary>Provides document-scoped mappings for named request aliases.</summary>
    private readonly RubyIrTypeMapper _typeMapper;

    /// <inheritdoc />
    public string Name => "ruby-faraday-client";
    /// <inheritdoc />
    public int Order => 40;

    /// <summary>Creates the service step with the shared Ruby generator services.</summary>
    /// <param name="namingConverter">The naming policy for Ruby declarations and paths.</param>
    /// <param name="renderer">The renderer of generated Ruby files.</param>
    /// <param name="typeMapper">The shared Ruby type mapper.</param>
    public FaradayClientStep(
        INamingConverter namingConverter,
        IRubyAstRenderer renderer,
        RubyIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
        _typeMapper = typeMapper;
    }

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context)
        => context.Configuration.GenerateClients && context.IrDocument.Clients.Count > 0;

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The embedded diagnostic runtime is unavailable.</exception>
    /// <exception cref="NotSupportedException">A path parameter cannot be encoded with a supported style.</exception>
    /// <exception cref="OperationCanceledException">The runtime read was canceled through <paramref name="ct"/>.</exception>
    public async Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as RubyGenerationOptions ?? new RubyGenerationOptions();
        var apiDir = RubyStepHelper.ApiDir(opts);

        var builder = new FaradayClientAstBuilder(_namingConverter, _typeMapper.ForDocument(context.DocumentContext));
        foreach (var client in context.IrDocument.Clients)
        {
            var file = builder.BuildFile(client, opts.TransportDiagnostics);
            var content = _renderer.Render(file);
            var fileName = _namingConverter.ToSnakeCase(client.Name);
            var relativePath = $"{apiDir}/{fileName}_service.rb";
            context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));
        }

        if (opts.TransportDiagnostics)
        {
            const string runtime = FaradayClientAstBuilder.DiagnosticsModule + ".rb";
            using var resource = typeof(FaradayClientStep).Assembly.GetManifestResourceStream("ValIO.Ruby." + runtime)
                ?? throw new InvalidOperationException("The Ruby Faraday diagnostics runtime is missing.");
            using var reader = new StreamReader(resource);
            var source = await reader.ReadToEndAsync(ct);
            context.GeneratedFiles.Add(new GeneratedFile($"{apiDir}/{runtime}", source));
        }
    }
}
