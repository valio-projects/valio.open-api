using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.Ruby.Tests.TestHelpers;

namespace ValIO.Generators.Ruby.Tests.Integration;

/// <summary>Verifies that Ruby exposes each member of a named enum with its original wire value.</summary>
[TestFixture]
public sealed class RubyEnumWireTests
{
    /// <summary>Declares representative integer values and conflicting string member spellings.</summary>
    private const string Contract = """
        {
          "openapi": "3.0.3",
          "info": { "title": "Ruby enum wire values", "version": "1" },
          "paths": {},
          "components": {
            "schemas": {
              "State": { "type": "integer", "format": "int64", "enum": [0, 1, 7, -1, 9007199254740993] },
              "Label": { "type": "string", "enum": ["", "+", "123", "on-hold", "on_hold", "on_hold_2", "Ready"] }
            }
          }
        }
        """;

    /// <summary>Asserts that integer constants have valid names and preserve signed and exact wire values.</summary>
    /// <returns>The generation and assertion operation.</returns>
    [Test]
    public async Task NamedIntegerEnumUsesRubyConstants()
    {
        var result = await Generate();
        Assignments(result, "state").Should().Equal(
            "VALUE_0 = 0", "VALUE_1 = 1", "VALUE_7 = 7", "VALUE_NEGATIVE_1 = -1",
            "VALUE_9007199254740993 = 9007199254740993");
    }

    /// <summary>Asserts that empty, numeric, and colliding spellings become distinct string constants.</summary>
    /// <returns>The generation and assertion operation.</returns>
    [Test]
    public async Task NamedStringEnumPreservesEveryValueAfterNameNormalization()
    {
        var result = await Generate();
        Assignments(result, "label").Should().Equal(
            "VALUE = ''", "VALUE_2 = '+'", "VALUE_123 = '123'", "ON_HOLD = 'on-hold'",
            "ON_HOLD_3 = 'on_hold'", "ON_HOLD_2 = 'on_hold_2'", "READY = 'Ready'");
    }

    /// <summary>Runs the normal Ruby generation pipeline on the named enum contract.</summary>
    /// <returns>The generation context with its emitted Ruby files.</returns>
    private static async Task<GenerationContext> Generate()
    {
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        parsed.Document.Should().NotBeNull();
        using var harness = new RubyPipelineTestHarness();
        return await harness.RunAsync(parsed.Document!);
    }

    /// <summary>Reads the constant assignments from the named Ruby enum file.</summary>
    /// <param name="result">The completed generation context.</param>
    /// <param name="fileName">The generated enum's basename without its extension.</param>
    /// <returns>The assignments in declaration order.</returns>
    private static IEnumerable<string> Assignments(GenerationContext result, string fileName) =>
        result.GeneratedFiles.Single(file => file.RelativePath == $"generated/models/{fileName}.rb")
            .Content.Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => line.Contains(" = ", StringComparison.Ordinal));
}
