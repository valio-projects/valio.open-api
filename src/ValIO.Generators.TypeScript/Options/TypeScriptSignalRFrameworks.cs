using System.Text.Json;
using ValIO.Core.Plugins;

namespace ValIO.Generators.TypeScript.Options;

/// <summary>Maps framework options to a closed set of bundled state adapters.</summary>
internal static class TypeScriptSignalRFrameworks
{
    /// <summary>Maps the public configuration names to their exported binding functions.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["react"] = "useValioSignalR",
        ["vue"] = "useValioSignalRRef",
        ["angular"] = "valioSignalRSignal",
        ["solid"] = "createValioSignalRSignal",
        ["svelte"] = "valioSignalRStore",
    };

    /// <summary>Provides the same set of options to the desktop configuration editor.</summary>
    internal static readonly OptionChoice[] Choices = Bindings.Keys
        .Select(name => new OptionChoice(name, char.ToUpperInvariant(name[0]) + name[1..])).ToArray();

    /// <summary>Accepts one binding or an ordered list. No option value becomes an arbitrary resource path.</summary>
    /// <param name="options">Raw settings from the chosen language profile.</param>
    /// <param name="errors">Collects a separate diagnostic for each unsupported entry.</param>
    /// <returns>Distinct known adapter names in requested order.</returns>
    internal static IReadOnlyList<string> Parse(IReadOnlyDictionary<string, JsonElement> options, List<string> errors)
    {
        const string key = "signalRFrameworks";
        if (!options.TryGetValue(key, out var input))
            return [];

        var selected = new List<string>();
        var values = input.ValueKind == JsonValueKind.Array ? input.EnumerateArray().ToArray() : [input];
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (value.ValueKind != JsonValueKind.String)
            {
                errors.Add($"Option '{key}' at index {index} must be a framework name.");
                continue;
            }

            var name = value.GetString()!.Trim().ToLowerInvariant();
            if (!Bindings.ContainsKey(name))
            {
                errors.Add($"Unsupported '{key}' at index {index}. Choose one of: {string.Join(", ", Bindings.Keys)}.");
                continue;
            }
            if (!selected.Contains(name, StringComparer.Ordinal))
                selected.Add(name);
        }
        return selected;
    }
}
