using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the shared wire calendar with each supported TypeScript validator and no date provider.</summary>
[TestFixture]
public sealed class WireTimeTests
{
    /// <summary>Multiple consumers of a timestamp predicate, plus a model that must remain independent.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Wire clocks","version":"1"}, "paths":{},
          "components":{"schemas":{
            "Entry":{"type":"object","required":["day","at","clock"],"properties":{
              "day":{"type":"string","format":"date"},
              "at":{"type":"string","format":"date-time"},
              "clock":{"type":"string","format":"time"}
            }},
            "Window":{"type":"object","properties":{
              "starts":{"type":"string","format":"date-time"},
              "ends":{"type":"string","format":"date-time"}
            }},
            "Label":{"type":"object","properties":{"name":{"type":"string"}}}
          }}
        }
        """;

    /// <summary>Checks that clocks share one implementation and use the UTC month boundary even across date changes.</summary>
    /// <param name="library">The validator whose generated output is compiled and executed.</param>
    /// <returns>Assertions over the generated module tree, static types and runtime behavior.</returns>
    [TestCase("zod3")]
    [TestCase("zod4")]
    [TestCase("valibot")]
    [TestCase("typebox")]
    [Category("NodeIntegration")]
    public async Task ValidatesTheWholeValueAcrossCalendarAndOffsetBoundaries(string library)
    {
        var context = await Generate(Contract, library);
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        files["models/entry/entry.schema.ts"].Should().Contain("valioWireTime.dateTime")
            .And.Contain("valioWireTime.time")
            .And.Contain("valioWireTime.date").And.NotContain("getUTCMonth()");
        files["models/window/window.schema.ts"].Should().Contain("valioWireTime.dateTime")
            .And.NotContain("getUTCMonth()");
        files["models/label/label.schema.ts"].Should().NotContain("wire-time");
        files["index.ts"].Should().NotContain("wire-time");
        files["runtime/wire-time.ts"].Should().Contain("getUTCMonth()").And.NotContain("BigInt(");
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles],
            library + " shared wire calendar", noUncheckedIndexedAccess: true);

        var validate = library switch
        {
            "valibot" => "const accepts = value => require('valibot').safeParse(EntrySchema, value).success;",
            "typebox" => "const accepts = value => require('@sinclair/typebox/value').Value.Check(EntrySchema, value);",
            _ => "const accepts = value => EntrySchema.safeParse(value).success;"
        };

        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { EntrySchema } = require(path.join(root, "models/entry/entry.schema.js"));
            {{validate}}
            const wire = require(path.join(root, "runtime/wire-time.js"));
            const row = {day:"0000-02-29",at:"0099-12-31t23:59:59.1234567z",clock:"03:59:60+04:00"};
            assert.equal(accepts(row), true);
            for (const day of ["1900-02-29","2027-04-31","2024-02-29\n","099-12-31","0001-02-29",null,20240101])
                assert.equal(accepts({...row,day}), false, String(day));
            for (const at of ["2016-12-31T23:59:60Z","2017-01-01T01:29:60+01:30","2016-12-31T18:59:60.9999999-05:00"]) {
                assert.equal(accepts({...row,at}), true, at);
                assert.equal(wire.parseTimestamp(at), undefined);
            }
            for (const at of ["2016-12-30T23:59:60Z","2016-12-31T01:29:60+01:30","2017-01-01T01:30:60+01:30",
                              "2016-12-31T23:59:60+01:00","2024-02-29T10:27:09Z\r","2023-02-29T10:27:09Z",
                              "2024-02-29 10:27:09Z","2024-02-29T10:27:09","2024-02-29T00:00:00+24:00"])
                assert.equal(accepts({...row,at}), false, at);
            for (const clock of ["03:59:60","03:59:60+03:00","03:59:60+04:00\n","03:59:59","24:00:00Z","12:01:02+00:60"])
                assert.equal(accepts({...row,clock}), false, clock);
            assert.equal(wire.parseTimestamp(row.at), Date.parse("0099-12-31T23:59:59.123Z"));
            assert.equal(wire.parseTimestamp("1970-01-01T01:30:00+01:30"), 0);
            assert.equal(wire.parseTimestamp("1969-12-31T18:59:59.9999-05:00"), -1);
            assert.equal(wire.calendarTime("03:59:60+04:00"), false);
            assert.equal(wire.calendarTime("03:59:59.9999"), true);
            assert.equal(wire.timeOrLocal("03:59:60"), false);
            console.log("wire calendar boundaries passed");
            """);
        output.Should().Contain("wire calendar boundaries passed");
    }

    /// <summary>Verifies that no unrelated runtime is copied into a string-only consumer.</summary>
    /// <returns>Assertions over the generated file list.</returns>
    [Test]
    public async Task OmitsTheTimeModuleWithoutConsumers()
    {
        const string input = """
            {"openapi":"3.1.0","info":{"title":"Notes","version":"1"},"paths":{},
             "components":{"schemas":{"Note":{"type":"object","properties":{"name":{"type":"string","minLength":1}}}}}}
            """;
        var context = await Generate(input, "zod4");
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath == "runtime/wire-time.ts");
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "runtime/constraints.ts");
    }

    /// <summary>Loads one fixture through the ordinary OpenAPI and TypeScript pipeline.</summary>
    /// <param name="contract">The OpenAPI document containing the wire fields.</param>
    /// <param name="library">The validator whose module imports are under test.</param>
    /// <returns>The generated SDK and private runtime files.</returns>
    private static async Task<GenerationContext> Generate(string contract, string library)
    {
        using var harness = new PipelineTestHarness();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"], ValidationLibrary = library
        });
    }
}
