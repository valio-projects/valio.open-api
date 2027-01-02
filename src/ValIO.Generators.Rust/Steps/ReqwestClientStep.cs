using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.Rust.Ast.Builders;
using ValIO.Generators.Rust.Ast.Renderers;
using ValIO.Generators.Rust.Options;

namespace ValIO.Generators.Rust.Steps;

/// <summary>
/// Generates one Rust file per IR client under <c>{crate}/src/api/{snake_tag}.rs</c>,
/// containing async <c>fn</c>s that call <c>reqwest::Client</c>.
/// </summary>
public sealed class ReqwestClientStep : ICodeGenerationStep
{
    /// <summary>Converts operation and client names into Rust identifiers.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Prints the constructed Rust modules.</summary>
    private readonly IRustAstRenderer _renderer;
    /// <summary>Projects the operation's wire types into Rust signatures.</summary>
    private readonly RustIrTypeMapper _typeMapper;

    /// <inheritdoc />
    public string Name => "rust-reqwest-client";
    /// <inheritdoc />
    public int Order => 40;

    /// <summary>Creates a client emitter using the pipeline's shared Rust services.</summary>
    /// <param name="namingConverter">The Rust identifier converter.</param>
    /// <param name="renderer">The module renderer.</param>
    /// <param name="typeMapper">The shared schema type mapper.</param>
    public ReqwestClientStep(
        INamingConverter namingConverter,
        IRustAstRenderer renderer,
        RustIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
        _typeMapper = typeMapper;
    }

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context)
        => context.Configuration.GenerateClients && context.IrDocument.Clients.Count > 0;

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The selected runtime is missing from the generator package.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as RustGenerationOptions ?? new RustGenerationOptions();
        var apiDir = RustStepHelper.ApiDir(opts);

        var builder = new ReqwestClientAstBuilder(_namingConverter, _typeMapper);
        foreach (var client in context.IrDocument.Clients)
        {
            var file = builder.BuildFile(client, context.DocumentContext, opts.TransportDiagnostics);
            var content = _renderer.Render(file);
            var snake = _namingConverter.ToSnakeCase(client.Name);
            var relativePath = $"{apiDir}/{snake}.rs";
            context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));
        }

        if (context.IrDocument.Clients.Any(client => client.Operations.Any(operation => operation.PathParameters.Count > 0)))
        {
            var source = SourceResource.Read(typeof(ReqwestClientStep).Assembly, "ValIO.Rust.valio_path.rs");
            context.GeneratedFiles.Add(new GeneratedFile($"{opts.CrateName}/src/valio_path.rs", source));
        }

        if (opts.TransportDiagnostics && context.IrDocument.Clients.Any(client => client.Operations.Count > 0))
        {
            var source = SourceResource.Read(typeof(ReqwestClientStep).Assembly, "ValIO.Rust.valio_transport_diagnostics.rs");
            context.GeneratedFiles.Add(new GeneratedFile($"{opts.CrateName}/src/valio_transport_diagnostics.rs", source));
        }
        return Task.CompletedTask;
    }
}
