using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace ValIO.Parsers.Services;

/// <summary>Converts one OpenAPI YAML document to the same tree consumed by the JSON pipeline.</summary>
/// <remarks>Only representation nodes are loaded. YAML tags never select application types.</remarks>
internal static partial class OpenApiYamlInput
{
    /// <summary>Matches the default JSON nesting limit, including branches reached through aliases.</summary>
    private const int MaximumDepth = 64;

    /// <summary>Bounds materialized nodes per document, including each occurrence of a shared subtree.</summary>
    private const int MaximumNodes = 1_000_000;

    /// <summary>Reads one document and converts aliases into independent JSON subtrees.</summary>
    /// <param name="text">The decoded contents of the YAML stream.</param>
    /// <returns>The root node, or <see langword="null"/> for empty input or a null scalar.</returns>
    /// <exception cref="InvalidOperationException">The stream is malformed, ambiguous or outside the supported tree limits.</exception>
    internal static JsonNode? Read(string text)
    {
        using var source = new StringReader(text);
        var yaml = new YamlStream { MaxDepth = MaximumDepth };
        try
        {
            yaml.Load(source);
        }
        catch (YamlException exception)
        {
            throw new InvalidOperationException(
                $"Failed to parse OpenAPI document: invalid YAML at line {exception.Start.Line}, column {exception.Start.Column}.",
                exception);
        }

        if (yaml.Documents.Count == 0)
            return null;
        if (yaml.Documents.Count != 1)
            throw new InvalidOperationException("Failed to parse OpenAPI document: expected a single YAML document.");

        var remaining = MaximumNodes;
        return ConvertNode(yaml.Documents[0].RootNode, 0, ref remaining);
    }

    /// <summary>Builds a fresh JSON subtree while accounting for depth and total work after alias expansion.</summary>
    /// <param name="node">The YAML representation node, already resolved by YamlDotNet.</param>
    /// <param name="depth">The number of enclosing collections.</param>
    /// <param name="remaining">The unused materialization budget for this document.</param>
    /// <returns>The JSON subtree with no shared parent references.</returns>
    /// <exception cref="InvalidOperationException">The tree exceeds a limit or contains a non-scalar key or unsupported node.</exception>
    private static JsonNode? ConvertNode(YamlNode node, int depth, ref int remaining)
    {
        if (depth > MaximumDepth || --remaining < 0)
            throw new InvalidOperationException("Failed to parse OpenAPI document: YAML tree exceeds the supported depth or size.");

        switch (node)
        {
            case YamlMappingNode map:
                var result = new JsonObject();
                foreach (var pair in map.Children)
                {
                    if (pair.Key is not YamlScalarNode { Value: { } key })
                        throw new InvalidOperationException("Failed to parse OpenAPI document: non-scalar YAML key.");
                    if (!result.TryAdd(key, ConvertNode(pair.Value, depth + 1, ref remaining)))
                        throw new InvalidOperationException("Failed to parse OpenAPI document: duplicate YAML key.");
                }
                return result;
            case YamlSequenceNode sequence:
                var items = new JsonArray();
                foreach (var item in sequence.Children)
                    items.Add(ConvertNode(item, depth + 1, ref remaining));
                return items;
            case YamlScalarNode scalar:
                return ReadScalar(scalar);
            default:
                throw new InvalidOperationException("Failed to parse OpenAPI document: unsupported YAML node.");
        }
    }

    /// <summary>Applies explicit JSON scalar tags before using the quoting style for implicit YAML values.</summary>
    /// <param name="scalar">The original YAML scalar with its lexical style and tag.</param>
    /// <returns>A JSON scalar, retaining exact numeric digits and exponent notation, or a JSON null.</returns>
    /// <exception cref="InvalidOperationException">An explicit scalar tag has no matching JSON value.</exception>
    private static JsonNode? ReadScalar(YamlScalarNode scalar)
    {
        var value = scalar.Value;
        var tag = scalar.Tag.IsEmpty ? null : scalar.Tag.Value;
        if (tag == "tag:yaml.org,2002:str" || scalar.Style != ScalarStyle.Plain &&
            tag is not ("tag:yaml.org,2002:bool" or "tag:yaml.org,2002:int" or "tag:yaml.org,2002:float" or "tag:yaml.org,2002:null"))
            return JsonValue.Create(value ?? string.Empty);

        var result = value switch
        {
            null or "" or "~" or "null" or "Null" or "NULL" => null,
            "true" or "True" or "TRUE" => JsonValue.Create(true),
            "false" or "False" or "FALSE" => JsonValue.Create(false),
            _ when NumberToken().IsMatch(value) => JsonNode.Parse(value),
            _ => JsonValue.Create(value)
        };
        var matchesTag = tag switch
        {
            "tag:yaml.org,2002:bool" => result is JsonValue boolean && boolean.TryGetValue<bool>(out _),
            "tag:yaml.org,2002:null" => result is null,
            "tag:yaml.org,2002:int" => value is not null && NumberToken().IsMatch(value) && value.IndexOfAny(['.', 'e', 'E']) < 0,
            "tag:yaml.org,2002:float" => value is not null && NumberToken().IsMatch(value),
            _ => true
        };
        if (!matchesTag)
            throw new InvalidOperationException($"Failed to parse OpenAPI document: invalid tagged scalar at line {scalar.Start.Line}, column {scalar.Start.Column}.");
        return result;
    }

    /// <summary>Recognizes JSON numbers in unquoted YAML, including exponents.</summary>
    /// <returns>The culture-independent JSON number grammar.</returns>
    [GeneratedRegex(@"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberToken();
}
