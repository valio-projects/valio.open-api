using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.Dart.Ast.Builders;
using ValIO.Generators.Dart.Ast.Renderers;
using ValIO.Generators.Dart.Options;

namespace ValIO.Generators.Dart.Steps;

/// <summary>
/// Generates one Dart Dio service per IR client: <c>api/{snake_name}_service.dart</c>.
/// </summary>
public sealed class DioClientStep : ICodeGenerationStep
{
    /// <summary>Allocates service file names and public Dart identifiers.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Prints the constructed Dart service AST.</summary>
    private readonly IDartAstRenderer _renderer;
    /// <summary>Maps operation inputs and outputs to Dart types.</summary>
    private readonly DartIrTypeMapper _typeMapper;

    /// <inheritdoc/>
    public string Name => "dart-dio-client";
    /// <inheritdoc/>
    public int Order => 40;

    /// <summary>Configures the per-client generation step for Dio.</summary>
    /// <param name="namingConverter">The naming policy shared with generated models.</param>
    /// <param name="renderer">The renderer used for service files.</param>
    /// <param name="typeMapper">The Dart type mapper for operation signatures.</param>
    public DioClientStep(
        INamingConverter namingConverter,
        IDartAstRenderer renderer,
        DartIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
        _typeMapper = typeMapper;
    }

    /// <inheritdoc/>
    public bool ShouldExecute(GenerationContext context)
        => context.Configuration.GenerateClients && context.IrDocument.Clients.Count > 0;

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The enabled diagnostic runtime is missing from the generator package.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var builder = new DioClientAstBuilder(_namingConverter, _typeMapper);
        var diagnostics = context.PluginOptions is DartGenerationOptions { TransportDiagnostics: true };
        if (diagnostics)
        {
            var source = SourceResource.Read(typeof(DioClientStep).Assembly, "ValIO.Dart.dio_diagnostics.dart");
            context.GeneratedFiles.Add(new GeneratedFile("runtime/dio_diagnostics.dart", source));
        }

        foreach (var client in context.IrDocument.Clients)
        {
            var file = builder.BuildFile(client, context.DocumentContext, diagnostics);
            var content = _renderer.Render(file);
            var fileBase = _namingConverter.ToSnakeCase(client.Name);
            context.GeneratedFiles.Add(new GeneratedFile($"api/{fileBase}_service.dart", content));
        }
        return Task.CompletedTask;
    }
}
