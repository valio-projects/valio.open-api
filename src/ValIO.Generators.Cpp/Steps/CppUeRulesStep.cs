using ValIO.Core.Plugins;
using ValIO.Generators.Cpp.Ast.Renderers;

namespace ValIO.Generators.Cpp.Steps;

/// <summary>Emits one module-specific contract shared by DTOs, request and response guards, and Blueprints.</summary>
/// <param name="renderer">The renderer owned by this generation request.</param>
public sealed class CppUeRulesStep(ICppAstRenderer renderer) : CppUeStepBase(renderer)
{
    /// <inheritdoc />
    public override string Name => "cpp-ue-rules";

    /// <inheritdoc />
    public override int Order => 5;

    /// <inheritdoc />
    public override bool ShouldExecute(GenerationContext context) => base.ShouldExecute(context)
        && (context.Configuration.GenerateClients || context.Configuration.GenerateModels);

    /// <inheritdoc />
    public override Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var file in CreateBuilder(context).BuildRules())
        {
            ct.ThrowIfCancellationRequested();
            context.GeneratedFiles.Add(new GeneratedFile(file.Key, Renderer.Render(file.Value)));
        }
        return Task.CompletedTask;
    }
}
