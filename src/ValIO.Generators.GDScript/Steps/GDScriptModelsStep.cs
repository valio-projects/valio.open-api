using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Ast.Builders;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Options;

namespace ValIO.Generators.GDScript.Steps;

/// <summary>Emits one relocatable Godot script for each model in the IR.</summary>
/// <param name="naming">The converter for paths and field names.</param>
/// <param name="renderer">The renderer shared with the enum and client steps.</param>
/// <param name="typeMapper">The language type mapping policy.</param>
public sealed class GDScriptModelsStep(
    INamingConverter naming, GDScriptAstRenderer renderer, GDScriptIrTypeMapper typeMapper) : ICodeGenerationStep
{
    /// <summary>Gets the model step's pipeline identifier.</summary>
    /// <value>The stable GDScript models key.</value>
    public string Name => "gdscript-models";

    /// <summary>Gets the position before clients reference the generated scripts.</summary>
    /// <value>The model generation order.</value>
    public int Order => 10;

    /// <summary>Checks the active output settings and model declarations.</summary>
    /// <param name="context">The current generation request.</param>
    /// <returns>Whether any model files are requested.</returns>
    /// <exception cref="InvalidOperationException">Names collide or a direct composition cycle cannot be decoded.</exception>
    public bool ShouldExecute(GenerationContext context) =>
        context.Configuration.GenerateModels && GDScriptCompositionPlan.For(context, naming).Document.Models.Count > 0;

    /// <summary>Builds and renders each model against the complete document index.</summary>
    /// <param name="context">The source document and destination file collection.</param>
    /// <param name="ct">The token checked before each script.</param>
    /// <returns>A completed task after rendering.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled generation.</exception>
    /// <exception cref="InvalidOperationException">Names or paths collide, or a direct composition cycle cannot be decoded.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var document = GDScriptCompositionPlan.For(context, naming);
        var builder = new GDScriptModelAstBuilder(naming, typeMapper, document);
        var compositions = new GDScriptCompositionAstBuilder(naming, document, builder);
        var options = context.PluginOptions as GDScriptGenerationOptions ?? new GDScriptGenerationOptions();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in document.Document.Models)
        {
            ct.ThrowIfCancellationRequested();
            var path = GDScriptNames.ModelPath(naming, model);
            if (!paths.Add(path))
                throw new InvalidOperationException($"Multiple GDScript models resolve to '{path}'.");
            var file = model.Composition is { } composition
                ? compositions.BuildFile(model, composition)
                : builder.BuildFile(model);
            var contract = ModelValidationAstBuilder.Wrap(file, options.ValidationPath);
            context.GeneratedFiles.Add(new GeneratedFile(path, renderer.Render(contract)));
        }
        return Task.CompletedTask;
    }
}
