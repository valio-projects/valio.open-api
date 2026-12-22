using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Ast.Builders;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Options;

namespace ValIO.Generators.GDScript.Steps;

/// <summary>Emits one Godot API client and optional per-operation request and response scripts.</summary>
/// <param name="namingConverter">The naming rules shared with model generation.</param>
/// <param name="renderer">The renderer that owns all GDScript syntax.</param>
/// <param name="typeMapper">The mapper for typed method arguments.</param>
public sealed class GodotClientStep(
    INamingConverter namingConverter,
    GDScriptAstRenderer renderer,
    GDScriptIrTypeMapper typeMapper) : ICodeGenerationStep
{
    /// <summary>Gets the pipeline identifier for the Godot HTTP client.</summary>
    /// <value>The stable name used to report generation progress.</value>
    public string Name => "gdscript-godot-client";

    /// <summary>Gets the stage that follows model and enum generation.</summary>
    /// <value>The client stage order.</value>
    public int Order => 40;

    /// <summary>Checks that HTTP generation was requested and has a source operation.</summary>
    /// <param name="context">The current generation request.</param>
    /// <returns>Whether to emit the API script.</returns>
    public bool ShouldExecute(GenerationContext context) =>
        context.Configuration.GenerateClients && context.IrDocument.Clients.Any(client => client.Operations.Count > 0);

    /// <summary>Builds and renders the client with the configured transport resource.</summary>
    /// <param name="context">The source document, options and output collection.</param>
    /// <param name="ct">Cancellation checked between operations.</param>
    /// <returns>A completed task once the client and any contracts have been added.</returns>
    /// <exception cref="OperationCanceledException">Generation was cancelled.</exception>
    /// <exception cref="InvalidOperationException">The document contains duplicate declaration names.</exception>
    /// <exception cref="ArgumentException">A generated identifier or literal cannot be represented in GDScript.</exception>
    /// <exception cref="NotSupportedException">The client contains unsupported AST nodes.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var options = context.PluginOptions as GDScriptGenerationOptions ?? new GDScriptGenerationOptions();
        var document = GDScriptCompositionPlan.For(context, namingConverter);
        var builder = new GodotClientAstBuilder(namingConverter, typeMapper, context, document);
        foreach (var (path, file) in builder.BuildFiles(options, ct))
        {
            ct.ThrowIfCancellationRequested();
            context.GeneratedFiles.Add(new GeneratedFile(path, renderer.Render(file)));
        }
        return Task.CompletedTask;
    }
}
