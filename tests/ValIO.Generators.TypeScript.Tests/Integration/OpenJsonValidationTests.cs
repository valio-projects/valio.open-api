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

    /// <summary>Exercises the selected Zod major with native request serialization and response parsing.</summary>
    /// <param name="library">The Zod library under test.</param>
    /// <returns>The strict compiler and Node runtime checks.</returns>
    [TestCase("zod3")]
    [TestCase("zod4")]
    [Category("NodeIntegration")]
    public async Task FreeFormJsonRetainsKeysAndRequiresPresence(string library)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            DetailedValidation = true,
            ValidationLibrary = library,
            Transports = ["fetch"]
        });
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
