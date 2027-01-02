using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.Swift.Ast.Builders;
using ValIO.Generators.Swift.Ast.Renderers;
using ValIO.Generators.Swift.Options;

namespace ValIO.Generators.Swift.Steps;

/// <summary>
/// Generates one Swift file per IR client (URLSession + async/await).
/// </summary>
public sealed class URLSessionClientStep : ICodeGenerationStep
{
    /// <summary>Converts operation names to Swift identifiers.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Prints the constructed client AST.</summary>
    private readonly ISwiftAstRenderer _renderer;
    /// <summary>Maps operation parameters and results to Swift types.</summary>
    private readonly SwiftIrTypeMapper _typeMapper;

    /// <inheritdoc/>
    public string Name => "swift-urlsession-client";
    /// <inheritdoc/>
    public int Order => 40;

    /// <summary>Configures the URLSession client generation step.</summary>
    /// <param name="namingConverter">The naming rules used by the Swift plugin.</param>
    /// <param name="renderer">The renderer used for client files.</param>
    /// <param name="typeMapper">The shared Swift type mapper.</param>
    public URLSessionClientStep(
        INamingConverter namingConverter,
        ISwiftAstRenderer renderer,
        SwiftIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
        _typeMapper = typeMapper;
    }

    /// <inheritdoc/>
    public bool ShouldExecute(GenerationContext context)
        => context.Configuration.GenerateClients && context.IrDocument.Clients.Count > 0;

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The enabled diagnostic runtime was omitted from the generator package.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as SwiftGenerationOptions ?? new SwiftGenerationOptions();
        var apiDir = SwiftStepHelper.ApiDir(opts);

        var builder = new URLSessionClientAstBuilder(_namingConverter, _typeMapper)
        {
            TransportDiagnostics = opts.TransportDiagnostics,
        };
        foreach (var client in context.IrDocument.Clients)
        {
            var file = builder.BuildFile(client);
            var content = _renderer.Render(file);
            var className = ToClassName(client.Name);
            var relativePath = $"{apiDir}/{className}.swift";
            context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));
        }

        if (opts.TransportDiagnostics)
            context.GeneratedFiles.Add(new GeneratedFile($"{apiDir}/ValioTransportDiagnostics.swift",
                SourceResource.Read(typeof(URLSessionClientStep).Assembly, "ValIO.Swift.ValioTransportDiagnostics.swift")));

        return Task.CompletedTask;
    }

    /// <summary>Builds the file stem matching the generated API class.</summary>
    /// <param name="clientName">The client name from the contract.</param>
    /// <returns>The Swift class name with a single API suffix.</returns>
    private string ToClassName(string clientName)
    {
        var pascal = _namingConverter.ToPascalCase(clientName);
        return pascal.EndsWith("Api", StringComparison.Ordinal) ? pascal : pascal + "Api";
    }
}
