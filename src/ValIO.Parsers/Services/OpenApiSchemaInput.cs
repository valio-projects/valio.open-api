using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.OpenApi.YamlReader;
using SharpYaml;
using SharpYaml.Serialization;
using ValIO.Core.Utilities;

namespace ValIO.Parsers.Services;

/// <summary>Preserves schema keywords that the OpenAPI reader would otherwise round or discard.</summary>
/// <remarks>The normalized tree is passed directly to the standard reader for validation and reference resolution.</remarks>
internal static partial class OpenApiSchemaInput
{
    /// <summary>Reads the remaining input without taking ownership of the caller's stream.</summary>
    /// <param name="stream">The stream positioned at the document start.</param>
    /// <param name="format">The normalized JSON or YAML format.</param>
    /// <returns>The input tree with lossless numeric scalars and compatible schema wrappers.</returns>
    /// <exception cref="InvalidOperationException">The document is empty or contains an unrepresentable divisor or bound.</exception>
    /// <exception cref="YamlException">The input is malformed YAML.</exception>
    /// <exception cref="IOException">The source cannot be read.</exception>
    internal static async Task<JsonNode> ReadAsync(Stream stream, string format)
    {
        JsonNode? input;
        if (format == "yaml")
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, true, leaveOpen: true);
            using var text = new StringReader(await reader.ReadToEndAsync());
            var yaml = new YamlStream();
            yaml.Load(text);
            input = yaml.Documents.Count == 0 ? null : ConvertYaml(yaml.Documents[0].RootNode);
        }
        else
        {
            try
            {
                input = await JsonNode.ParseAsync(stream);
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException($"Failed to parse OpenAPI document: {exception.Message}", exception);
            }
        }

        if (input is null)
            throw new InvalidOperationException("Failed to parse OpenAPI document: empty input.");
        if (input is JsonObject root)
        {
            var version = root["openapi"]?.ToString();
            var modern = version?.StartsWith("3.1.", StringComparison.Ordinal) == true ||
                         version?.StartsWith("3.2.", StringComparison.Ordinal) == true;
            VisitContract(root, modern);
        }
        return input;
    }

    /// <summary>Matches JSON numeric tokens in unquoted YAML, including exponents.</summary>
    /// <returns>The culture-independent JSON number grammar.</returns>
    [GeneratedRegex(@"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberToken();

    /// <summary>Converts YAML using the reader's scalar semantics while keeping the original numeric lexeme.</summary>
    /// <param name="node">The YAML subtree to convert.</param>
    /// <returns>A JSON subtree suitable for the OpenAPI reader.</returns>
    /// <exception cref="InvalidOperationException">A mapping has a non-scalar key.</exception>
    private static JsonNode ConvertYaml(YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode map:
                var result = new JsonObject();
                foreach (var pair in map)
                {
                    if (pair.Key is not YamlScalarNode { Value: { } key })
                        throw new InvalidOperationException("Failed to parse OpenAPI document: non-scalar YAML key.");
                    result[key] = ConvertYaml(pair.Value);
                }
                return result;
            case YamlSequenceNode sequence:
                var items = new JsonArray();
                foreach (var item in sequence)
                    items.Add(ConvertYaml(item));
                return items;
            case YamlScalarNode { Style: ScalarStyle.Plain, Value: { } value } when NumberToken().IsMatch(value):
                return JsonNode.Parse(value)!;
            default:
                return node.ToJsonNode();
        }
    }

    /// <summary>Visits only OpenAPI contract positions, leaving examples, extensions and arbitrary payloads intact.</summary>
    /// <param name="contract">The document, operation, reusable component or media declaration.</param>
    /// <param name="modern">Whether the dialect supports adjacent reference assertions and numeric exclusive bounds.</param>
    /// <exception cref="InvalidOperationException">A schema contains an unrepresentable divisor or bound.</exception>
    private static void VisitContract(JsonObject contract, bool modern)
    {
        foreach (var (key, node) in contract)
        {
            switch (key)
            {
                case "schema" or "itemSchema" when node is JsonObject schema:
                    VisitSchema(schema, modern);
                    break;
                case "schemas" or "definitions":
                    foreach (var definition in Children(node))
                        VisitSchema(definition, modern);
                    break;
                case "paths" or "pathItems" or "webhooks" or "parameters" or "requestBodies" or "responses"
                    or "headers" or "content" or "mediaTypes" or "encoding" or "additionalOperations":
                    foreach (var child in Children(node))
                        VisitContract(child, modern);
                    break;
                case "callbacks":
                    foreach (var callback in Children(node))
                    foreach (var path in Children(callback))
                        VisitContract(path, modern);
                    break;
                case "components" or "requestBody" or "get" or "put" or "post" or "delete" or "options"
                    or "head" or "patch" or "trace" or "query" when node is JsonObject nestedContract:
                    VisitContract(nestedContract, modern);
                    break;
            }
        }
    }

    /// <summary>Enumerates object values in either named collections or positional lists.</summary>
    /// <param name="node">An OpenAPI map or array.</param>
    /// <returns>The contained object declarations.</returns>
    private static IEnumerable<JsonObject> Children(JsonNode? node) => node switch
    {
        JsonObject map => map.Select(pair => pair.Value).OfType<JsonObject>(),
        JsonArray array => array.OfType<JsonObject>(),
        _ => []
    };

    /// <summary>Checks exact divisors and adapts JSON Schema assertions before the reader projects the schema.</summary>
    /// <param name="schema">The schema object at its original document location.</param>
    /// <param name="modern">Whether the dialect uses JSON Schema reference and numeric bound semantics.</param>
    /// <exception cref="InvalidOperationException">A divisor or paired bound cannot be represented exactly.</exception>
    private static void VisitSchema(JsonObject schema, bool modern)
    {
        // Some OpenAPI emitters describe string enums using only the allowed values.
        // Inspect the source tokens here, before the document reader drops null enum members.
        if (!schema.ContainsKey("type") && schema["enum"] is JsonArray { Count: > 0 } values &&
            !schema.Any(pair => pair.Key is "$ref" or "properties" or "allOf" or "oneOf" or "anyOf") &&
            values.All(value => value?.GetValueKind() == JsonValueKind.String))
            schema["type"] = "string";

        if (schema["multipleOf"] is { } divisor &&
            (!ExactDecimal.TryParse(divisor.ToJsonString(), out var step) || step <= 0m))
            throw new InvalidOperationException($"OpenAPI multipleOf at {divisor.GetPath()} must be an exact positive decimal.");

        if (modern)
        {
            ReduceBounds(schema, "minimum", "exclusiveMinimum");
            ReduceBounds(schema, "maximum", "exclusiveMaximum");
            // The reader only retains descriptive siblings on a reference. A one-member
            // allOf keeps its nominal target while allowing independent local assertions.
            if (schema["$ref"] is JsonValue reference &&
                schema.Any(pair => pair.Key is "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum"
                    or "multipleOf" or "minLength" or "maxLength" or "pattern" or "minItems" or "maxItems"
                    or "uniqueItems" or "minProperties" or "maxProperties" or "default"))
            {
                schema.Remove("$ref");
                schema["allOf"] ??= new JsonArray();
                schema["allOf"]!.AsArray().Insert(0, new JsonObject { ["$ref"] = reference });
            }
        }

        foreach (var (key, node) in schema)
        {
            if (key is "properties" or "patternProperties" or "dependentSchemas" or "$defs" or "definitions"
                or "allOf" or "anyOf" or "oneOf" or "prefixItems")
            {
                foreach (var child in Children(node))
                    VisitSchema(child, modern);
            }
            else if (node is JsonObject nested && key is "items" or "additionalProperties" or "not"
                     or "unevaluatedProperties" or "contains" or "propertyNames" or "if" or "then" or "else")
                VisitSchema(nested, modern);
        }
    }

    /// <summary>Keeps the tighter of two simultaneous bounds when the reader can expose only one.</summary>
    /// <param name="schema">The JSON Schema declaring the numeric bounds.</param>
    /// <param name="inclusive">The inclusive keyword for the relevant side of the range.</param>
    /// <param name="exclusive">The corresponding exclusive keyword.</param>
    /// <exception cref="InvalidOperationException">The two bounds cannot be compared exactly as decimals.</exception>
    private static void ReduceBounds(JsonObject schema, string inclusive, string exclusive)
    {
        if (schema[inclusive] is not { } closed || schema[exclusive] is not { } open)
            return;
        if (!ExactDecimal.TryParse(closed.ToJsonString(), out var a) || !ExactDecimal.TryParse(open.ToJsonString(), out var b))
            throw new InvalidOperationException($"Cannot compare OpenAPI bounds exactly at {schema.GetPath()}.");
        schema.Remove((inclusive == "minimum" ? a > b : a < b) ? exclusive : inclusive);
    }
}
