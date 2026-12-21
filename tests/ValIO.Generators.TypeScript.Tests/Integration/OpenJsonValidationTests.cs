using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks the round trip of unconstrained JSON and extensible rows through an actual generated client.</summary>
[TestFixture]
public sealed class OpenJsonValidationTests
{
    /// <summary>Contrasts JSON values, explicitly open objects, closed objects and required untyped fields.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Open JSON","version":"1"},
          "paths":{
            "/echo":{"post":{
              "operationId":"echoRow",
              "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Envelope"}}}},
              "responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Envelope"}}}}}
            }}
          },
          "components":{"schemas":{
            "JsonElement":{},
            "DataRow":{"type":"object","additionalProperties":true,"required":["id","revision"],"properties":{
              "id":{"type":"string"},"revision":{"type":"integer"}
            }},
            "Closed":{"type":"object","additionalProperties":false,"required":["name"],"properties":{"name":{"type":"string"}}},
            "OpenObject":{"type":"object","additionalProperties":true},
            "Envelope":{"type":"object","required":["row","settings","raw","closed","values"],"properties":{
              "row":{"$ref":"#/components/schemas/DataRow"},"settings":{"$ref":"#/components/schemas/JsonElement"},
              "raw":{},"closed":{"$ref":"#/components/schemas/Closed"},
              "values":{"type":"object","additionalProperties":true}
            }}
          }}
        }
        """;

    /// <summary>Generates the same extensible contract for both JSON codecs.</summary>
    /// <param name="library">The selected Zod version.</param>
    /// <param name="exact">Whether the transport preserves exact JSON numbers.</param>
    /// <returns>The generated modules and associated metadata.</returns>
    private static async Task<GenerationContext> GenerateAsync(string library, bool exact)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        return await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            DetailedValidation = true,
            ExactJsonNumbers = exact,
            ValidationLibrary = library,
            Transports = ["fetch"]
        });
    }

    /// <summary>Retains numeric tokens in typed aliases and open fields through validation, Fetch and decoding.</summary>
    /// <returns>The strict compiler and Node runtime checks.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task FreeFormJsonPreservesExactNumbers()
    {
        var context = await GenerateAsync("zod4", exact: true);
        var consumer = new GeneratedFile("json-consumer.ts", """
            import { LosslessNumber } from "lossless-json";
            import type { JsonElement } from "./index";
            const settings: JsonElement = { values: [1, new LosslessNumber("9007199254740993")] };
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer], "Exact open JSON");
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { echoRow, JsonElementSchema } = require(path.join(root, 'index.js'));
            const { LosslessNumber, isLosslessNumber } = require('lossless-json');
            const invalid = new LosslessNumber('1');
            invalid.value = 'NaN';
            assert.equal(JsonElementSchema.safeParse([invalid]).success, false);
            const literal = '9007199254740993';
            const token = new LosslessNumber(literal);
            const body = { row:{ id:'x', revision:1, extra:token }, settings:[token],
                raw:null, closed:{ name:'v' }, values:{ quantity:2 } };
            (async () => {
                const result = await echoRow({ body }, undefined, undefined, async (_, init) => {
                    assert.ok(init.body.includes('"extra":' + literal));
                    return new Response(init.body, { headers:{ 'Content-Type':'application/json' } });
                });
                assert.equal(result.body.row.revision, 1);
                for (const value of [result.body.settings[0], result.body.row.extra]) {
                    assert.ok(isLosslessNumber(value));
                    assert.equal(value.value, literal);
                }
                console.log('exact open JSON passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "lossless-json");
        output.Should().Contain("exact open JSON passed");
    }

    /// <summary>Exercises the selected Zod major with native request serialization and response parsing.</summary>
    /// <param name="library">The Zod library under test.</param>
    /// <returns>The strict compiler and Node runtime checks.</returns>
    [TestCase("zod3")]
    [TestCase("zod4")]
    [Category("NodeIntegration")]
    public async Task FreeFormJsonRetainsKeysAndRequiresPresence(string library)
    {
        var context = await GenerateAsync(library, exact: false);
        context.GeneratedFiles.Should().NotContain(file => file.Content.Contains("lossless-json"));
        var consumer = new GeneratedFile("json-consumer.ts", """
            import type { DataRow, Closed, JsonElement } from "./index";
            const settings: JsonElement = [1, null, false, { key: ["one"] }];
            const row: DataRow = { id: "x", revision: 1, settings };
            const extra: unknown = row["settings"];
            // @ts-expect-error A closed DTO must not accept client-only fields.
            const closed: Closed = { name: "x", internal: true };
            // @ts-expect-error An omitted value is not a JSON value.
            const missing: JsonElement = undefined;
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer], "Open JSON", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { echoRow, validateEchoRowRequest, JsonElementSchema, OpenObjectSchema, ValioValidationError } =
                require(path.join(root, 'index.js'));
            const arbitrary = { nested:[1, true, null, 'x', { more:{ nested:'v' } }] };
            for (const json of [null, 1, 'text', false, arbitrary, arbitrary.nested]) {
                assert.deepEqual(JsonElementSchema.parse(json), json);
            }
            const cycle = {};
            cycle.child = cycle;
            for (const invalid of [undefined, NaN, Infinity, () => 1, cycle, [undefined], { invalid:NaN }, new Date(), 1n]) {
                assert.equal(JsonElementSchema.safeParse(invalid).success, false);
            }
            assert.deepEqual(OpenObjectSchema.parse(arbitrary), arbitrary);
            assert.equal(OpenObjectSchema.safeParse([]).success, false);
            const body = {
                row:{ id:'x', revision:1, extra:arbitrary }, settings:arbitrary, raw:null,
                closed:{ name:'v', internal:'never-forward-this' }, values:{ quantity:2, flags:arbitrary }
            };
            const missing = expectedPath => e => {
                assert.ok(e instanceof ValioValidationError);
                assert.equal(e.issues[0].path, expectedPath);
                assert.equal(e.issues[0].code, 'REQUIRED');
                return true;
            };
            for (const name of ['raw', 'settings']) {
                const omitted = { ...body };
                delete omitted[name];
                assert.throws(() => validateEchoRowRequest({ body:omitted }), missing('request.body.' + name));
                assert.throws(() => validateEchoRowRequest({ body:{ ...body, [name]:undefined } }), missing('request.body.' + name));
            }
            assert.throws(() => validateEchoRowRequest({ body:{ ...body, row:{ revision:1 } } }), missing('request.body.row.id'));
            assert.throws(() => validateEchoRowRequest({ body:{ ...body, values:{ token:NaN } } }), ValioValidationError);
            (async () => {
                const expected = { ...body, closed:{ name:'v' } };
                const result = await echoRow({ body }, undefined, undefined, async (_, init) => {
                    assert.deepEqual(JSON.parse(init.body), expected);
                    return Response.json(body);
                });
                assert.deepEqual(result.body, expected);
                assert.equal(body.closed.internal, 'never-forward-this');
                const { raw, ...omitted } = body;
                await assert.rejects(echoRow({ body }, undefined, undefined, async () => Response.json(omitted)),
                    missing('response.body.raw'));
                console.log('open JSON round trip passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
        output.Should().Contain("open JSON round trip passed");
    }
}
