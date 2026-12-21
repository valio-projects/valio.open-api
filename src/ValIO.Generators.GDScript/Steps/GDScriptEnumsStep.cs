using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Ast.Builders;
using ValIO.Generators.GDScript.Ast.Renderers;

namespace ValIO.Generators.GDScript.Steps;

/// <summary>Emits string and integer enums as standalone constant scripts.</summary>
/// <param name="naming">The shared converter for file and member names.</param>
/// <param name="renderer">The renderer used for GDScript declarations.</param>
public sealed class GDScriptEnumsStep(INamingConverter naming, GDScriptAstRenderer renderer) : ICodeGenerationStep
{
    /// <summary>Gets the enum step's pipeline identifier.</summary>
    /// <value>The stable GDScript enums key.</value>
    public string Name => "gdscript-enums";

    /// <summary>Gets the position between model and client generation.</summary>
    /// <value>The enum generation order.</value>
    public int Order => 20;

    /// <summary>Checks the active output settings and enum declarations.</summary>
    /// <param name="context">The current generation request.</param>
    /// <returns>Whether any enum files are requested.</returns>
    public bool ShouldExecute(GenerationContext context) =>
        context.Configuration.GenerateEnums && context.IrDocument.Enums.Count > 0;

    /// <summary>Builds and renders the constants for each enum.</summary>
    /// <param name="context">The source document and destination file collection.</param>
    /// <param name="ct">The token checked before each script.</param>
    /// <returns>A completed task after rendering.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled generation.</exception>
    /// <exception cref="InvalidOperationException">Two enums share an output path.</exception>
    /// <exception cref="FormatException">An integer enum contains an invalid literal.</exception>
    /// <exception cref="OverflowException">An enum value exceeds the Godot signed integer range.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var builder = new GDScriptEnumAstBuilder(naming);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var enumeration in context.IrDocument.Enums)
        {
            ct.ThrowIfCancellationRequested();
            var path = $"enums/{naming.SanitizeIdentifier(naming.ToSnakeCase(enumeration.OriginalName))}.gd";
            if (!paths.Add(path))
                throw new InvalidOperationException($"Multiple GDScript enums resolve to '{path}'.");
            context.GeneratedFiles.Add(new GeneratedFile(path, renderer.Render(builder.BuildFile(enumeration))));
        }
        return Task.CompletedTask;
    }
}
