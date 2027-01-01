using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Steps;

/// <summary>Exercises the numeric compatibility check through OpenAPI parsing and SignalR client generation.</summary>
[TestFixture]
public sealed class SignalRNumberTests
{
    /// <summary>A nullable counter whose full declared range fits native JavaScript numbers.</summary>
    private const string SafeCounter = """{"type":["integer","null"],"format":"int64","minimum":0,"maximum":9007199254740991}""";

    /// <summary>Accepts safe integer ranges in a direct hub result and in referenced component declarations.</summary>
    /// <param name="referenced">Whether the method result refers to a named component.</param>
    /// <param name="composed">Whether the counter is an arm of a referenced composition.</param>
    /// <param name="generatedType">The generated TypeScript result type.</param>
    /// <returns>The asynchronous generation assertion.</returns>
    [TestCase(false, false, "number | null")]
    [TestCase(true, false, "Sequence")]
    [TestCase(true, true, "Sequence")]
    public async Task SafeCounter_GeneratesSignalRClient(bool referenced, bool composed, string generatedType)
    {
        var source = JsonNode.Parse(OpenApiFixture.Read("SignalR/support.json"))!;
        var schemas = source["components"]!["schemas"]!;
        schemas["SupportChanged"]!["properties"]!["visibleSequence"] = JsonNode.Parse(SafeCounter);
        var schema = JsonNode.Parse(SafeCounter);
        if (referenced)
        {
            schemas["Sequence"] = composed
                ? new JsonObject { ["anyOf"] = new JsonArray(schema, new JsonObject { ["type"] = "boolean" }) }
                : schema;
            schema = new JsonObject { ["$ref"] = "#/components/schemas/Sequence" };
        }

        source["x-valio-signalr"]!["hubs"]![0]!["methods"]![0]!["result"] = schema;
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await ParseAsync(source), new TypeScriptGenerationOptions());

        var client = context.GeneratedFiles.Single(file => file.RelativePath == "signalr/supportSignalR.ts");
        client.Content.Should().Contain($"connection.invoke<{generatedType}>");
    }

    /// <summary>Rejects unsafe numeric values in a collection property reached through a SignalR event reference.</summary>
    /// <param name="schema">The OpenAPI schema for each value in the collection.</param>
    /// <param name="exactJsonNumbers">Whether the generated model requires the exact number representation.</param>
    /// <returns>The asynchronous diagnostic assertion.</returns>
    [TestCase("""{"type":"integer","format":"int64"}""", false)]
    [TestCase("""{"type":"integer","format":"int64","maximum":9007199254740991}""", false)]
    [TestCase("""{"type":"integer","format":"int64","minimum":0,"maximum":9007199254740992}""", false)]
    [TestCase("""{"type":"number","format":"decimal","minimum":0,"maximum":1}""", false)]
    [TestCase(SafeCounter, true)]
    public async Task UnsafeNumbers_RejectSignalRClient(string schema, bool exactJsonNumbers)
    {
        var source = JsonNode.Parse(OpenApiFixture.Read("SignalR/support.json"))!;
        source["components"]!["schemas"]!["SupportChanged"]!["properties"]!["visibleSequence"] = new JsonObject
        {
            ["type"] = "array",
            ["items"] = JsonNode.Parse(schema),
        };
        var document = await ParseAsync(source);
        using var harness = new PipelineTestHarness();
        var options = new TypeScriptGenerationOptions { ExactJsonNumbers = exactJsonNumbers, ValidationLibrary = "zod4" };

        Func<Task> generate = () => harness.RunAsync(document, options);

        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unquoted exact JSON numbers*");
    }

    /// <summary>Parses the contract using the same OpenAPI reader as the shared fixture loader.</summary>
    /// <param name="source">The amended JSON document.</param>
    /// <returns>The parsed contract.</returns>
    private static async Task<OpenApiDocument> ParseAsync(JsonNode source)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(source.ToJsonString()));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        (parsed.Diagnostic?.Errors.ToArray() ?? []).Should().BeEmpty();
        parsed.Document.Should().NotBeNull();
        return parsed.Document!;
    }
}
