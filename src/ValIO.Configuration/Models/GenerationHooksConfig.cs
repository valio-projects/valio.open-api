using System.Text.Json.Serialization;

namespace ValIO.Configuration.Models;

/// <summary>Declares the ordered hook phases for a project.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class GenerationHooksConfig
{
    /// <summary>Gets or sets the hooks to run before generation begins.</summary>
    /// <value>The commands in execution order. The default is an empty list.</value>
    public List<GenerationHookConfig> BeforeGenerate { get; set; } = [];

    /// <summary>Gets or sets the hooks to run after the generated output has been written and closed.</summary>
    /// <value>The commands in execution order. The default is an empty list.</value>
    public List<GenerationHookConfig> AfterGenerate { get; set; } = [];

    /// <summary>Checks both phases before a project can be mapped to a generation configuration.</summary>
    /// <exception cref="InvalidOperationException">A phase list or hook entry is invalid.</exception>
    internal void Validate()
    {
        ValidatePhase(BeforeGenerate, "beforeGenerate");
        ValidatePhase(AfterGenerate, "afterGenerate");
    }

    /// <summary>Checks each hook in a phase, identifying invalid entries by their config location.</summary>
    /// <param name="hooks">The hooks in execution order.</param>
    /// <param name="phase">The serialized phase name.</param>
    /// <exception cref="InvalidOperationException">The hook list or one of its entries is invalid.</exception>
    private static void ValidatePhase(List<GenerationHookConfig> hooks, string phase)
    {
        if (hooks is null)
            throw new InvalidOperationException($"hooks.{phase} must be an array");

        for (var index = 0; index < hooks.Count; index++)
        {
            var location = $"hooks.{phase}[{index}]";
            var hook = hooks[index] ?? throw new InvalidOperationException($"{location} must be an object");
            hook.Validate(location);
        }
    }
}
