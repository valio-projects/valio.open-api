using Microsoft.Extensions.DependencyInjection;
using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Options;
using ValIO.Generators.GDScript.Steps;

namespace ValIO.Generators.GDScript;

/// <summary>Converts a shared IR document into Godot 4 models and an injectable HTTP client.</summary>
public sealed class GDScriptGeneratorPlugin : IGeneratorPlugin
{
    /// <summary>Gets the stable configuration identifier.</summary>
    /// <value>The canonical GDScript language name.</value>
    public string LanguageId => "gdscript";

    /// <summary>Gets the name displayed by ValIO front ends.</summary>
    /// <value>The language and target engine generation.</value>
    public string DisplayName => "GDScript (Godot 4)";

    /// <summary>Gets alternate language selectors accepted by the registry.</summary>
    /// <value>The file extension and engine name.</value>
    public IReadOnlyList<string> LanguageAliases => ["gd", "godot"];

    /// <summary>Gets the shared CLI and UI contract for Godot transport options.</summary>
    /// <value>A stateless GDScript options descriptor.</value>
    public IGeneratorOptionsDescriptor OptionsDescriptor { get; } = new GDScriptOptionsDescriptor();

    /// <summary>Assembles the model, enum and client passes using the same renderer.</summary>
    /// <param name="services">The configured generator services.</param>
    /// <returns>A pipeline operating on the finalized IR.</returns>
    public ICodeGenerationPipeline CreatePipeline(IServiceProvider services)
    {
        var naming = services.GetRequiredService<INamingConverter>();
        var renderer = services.GetRequiredService<GDScriptAstRenderer>();
        var mapper = services.GetRequiredService<GDScriptIrTypeMapper>();
        return new CodeGenerationPipeline([
            new GDScriptModelsStep(naming, renderer, mapper),
            new GDScriptEnumsStep(naming, renderer),
            new GodotClientStep(naming, renderer, mapper)
        ]);
    }

    /// <summary>Provides language-specific services for the active generation pipeline.</summary>
    /// <param name="services">The application service collection.</param>
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddTransient<GDScriptAstRenderer>();
        services.AddTransient<GDScriptIrTypeMapper>();
    }
}
