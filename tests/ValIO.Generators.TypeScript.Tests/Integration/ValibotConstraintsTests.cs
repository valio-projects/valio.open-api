using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises Valibot rules through OpenAPI ingestion, strict compilation and generated Fetch operations.</summary>
[TestFixture]
public sealed class ValibotConstraintsTests
{
    /// <summary>A contract sharing the same field rules between request encodings and JSON responses.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Valibot rules","version":"1"},
          "paths":{
            "/batches/{id}":{"post":{
              "operationId":"submitBatch",
              "parameters":[
                {"in":"path","name":"id","required":true,"schema":{"type":"integer","minimum":0,"exclusiveMaximum":5,"multipleOf":2}},
                {"in":"query","name":"term","required":true,"schema":{"type":"string","minLength":1,"maxLength":1,"pattern":"^.$","default":"x"}},
                {"in":"query","name":"offset","schema":{"type":"integer","default":0}},
                {"in":"header","name":"tag","required":true,"schema":{"type":"string","pattern":"^[a-z]{2}$"}},
                {"in":"header","name":"limit","schema":{"type":"integer","default":0}}
              ],
              "requestBody":{"required":true,"content":{"__media__":{"schema":{"$ref":"#/components/schemas/Batch"}}}},
              "responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Batch"}}}}}
            }}
          },
          "components":{"schemas":{
            "Batch":{"type":"object","required":["tags","price","active","label"],"minProperties":4,"maxProperties":4,"properties":{
              "tags":{"type":"array","minItems":1,"maxItems":2,"uniqueItems":true,"items":{"type":"string","maxLength":2}},
              "price":{"type":"number","format":"decimal","exclusiveMinimum":0,"maximum":1,"multipleOf":0.1},
              "active":{"type":"boolean","default":true},
              "label":{"type":"string","default":"sample","description":"Optional display text"}
            }},
            "Entry":{"type":"object","properties":{"name":{"type":"string"}}},
            "CheckSet":{"type":"object","properties":{
              "items":{"type":"array","uniqueItems":true,"items":{"$ref":"#/components/schemas/Entry"}},
              "map":{"type":"object","minProperties":1,"maxProperties":2,"additionalProperties":{"type":"integer","format":"uint8"}},
              "title":{"type":["string","null"],"minLength":2,"maxLength":2},
              "email":{"type":"string","format":"email"},
              "uri":{"type":"string","format":"uri"},
              "ip":{"type":"string","format":"ipv4"},
              "host":{"type":"string","format":"hostname"},
              "address":{"type":"string","format":"ipv6"},
              "duration":{"type":"string","format":"duration"},
              "custom":{"type":"string","format":"CompanyTag"},
              "count":{"type":"integer","format":"int64"},
              "score":{"type":"number","format":"decimal","minimum":0.10000000000000001}
            }}
          }}
        }
        """;

    /// <summary>Checks the emitted module dependencies and safe diagnostic identifiers without requiring Node.</summary>
    /// <returns>The generation and source-level assertions.</returns>
    [Test]
    public async Task Schemas_PreserveDecimalTextAndRuleMetadata()
    {
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await LoadDocument("application/json"), Options());
        var schema = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("checkSet.schema.ts", StringComparison.Ordinal));
        schema.Content.Should().Contain("valioConstraints.minimum(\"0.10000000000000001\")")
            .And.Contain("valioConstraints.uniqueItems").And.Contain("v.metadata(").And.Contain("\"CompanyTag\"");
        var batch = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("batch.schema.ts", StringComparison.Ordinal));
        batch.Content.Should().Contain("valioConstraints.multipleOf(\"0.1\")")
            .And.Contain("\"MULTIPLE_OF\"").And.Contain("v.description(\"Optional display text\")");
        context.GeneratedFiles.Count(file => file.RelativePath.Replace('\\', '/') == "runtime/constraints.ts").Should().Be(1);
    }

    /// <summary>Verifies typed schema outputs, pre-dispatch failures, successful serialization and response rejection.</summary>
    /// <param name="media">The declared request body encoding.</param>
    /// <returns>The strict TypeScript compilation and Node assertions.</returns>
    [TestCase("application/json")]
    [TestCase("application/x-www-form-urlencoded")]
    [TestCase("multipart/form-data")]
    [Category("NodeIntegration")]
    public async Task GeneratedClients_ValidateEveryLocationBeforeSerialization(string media)
    {
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await LoadDocument(media), Options());
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles], "Valibot constraints " + media, noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$$"""
            const media = {{{JsonSerializer.Serialize(media)}}};
            const v = require('valibot');
            const load = name => require(path.join(root, 'models', name, name + '.schema.js'));
            const { CheckSetSchema } = load('checkSet');
            const { BatchSchema } = load('batch');
            const accepts = value => v.parse(CheckSetSchema, value);
            const rejects = value => assert.throws(() => accepts(value), v.ValiError);
            accepts({ title:null, map:{ a:0, b:255 }, custom:'unrestricted', count:Number.MAX_SAFE_INTEGER });
            accepts({ title:'😀a', email:'a@example.org', uri:'urn:example:test', ip:'127.0.0.1',
                      host:'example.org', address:'2001:db8::1', duration:'PT1H', score:0.11 });
            accepts({ items:[{ name:'a', extra:1 }, { name:'a', extra:2 }] });
            rejects({ items:[{ name:'a', extra:1 }, { extra:1, name:'a' }] });
            for (const bad of [[], { map:[] }, { map:{} }, { map:{ a:1,b:2,c:3 } }, { map:{ a:256 } },
              { map:{ a:-1 } }, { title:'😀' }, { title:'😀ab' }, { email:'a@@example.org' },
              { uri:'relative' }, { ip:'256.1.2.3' }, { host:'bad host' }, { address:'1::2::3' },
              { duration:'PT' }, { count:Number.MAX_SAFE_INTEGER + 1 }, { score:0.1 }, { score:Infinity }]) rejects(bad);
            const good = { tags:['a','b'], price:0.3, active:false, label:'' };
            const params = { route:{ id:0 }, query:{ term:'😀' }, headers:{ tag:'ok' } };
            const part = media === 'application/json' ? 'body' : 'form';
            const submit = (body, extra = {}) => submitBatch({ ...params, [part]:body, ...extra });
            let calls = 0, reply = good, request;
            globalThis.fetch = async (url, init) => {
              calls++;
              request = { url:new URL(url, 'https://example.test/'), init };
              return new Response(JSON.stringify(reply), { status:200, headers:{ 'Content-Type':'application/json' } });
            };
            const { submitBatch } = require(path.join(root, 'api', 'submitBatch', 'submitBatch.fetch.js'));
            (async () => {
              v.parse(BatchSchema, { ...good, price:1 });
              for (const extra of [{route:{id:-2}}, {route:{id:3}}, {route:{id:6}}, {query:{}},
                                  {query:{term:'ab'}}, {headers:{tag:'bad'}}]) {
                await assert.rejects(() => submit(good, extra));
              }
              for (const change of [{tags:[]}, {tags:['a','a']}, {tags:['a','b','c']}, {tags:['abc']},
                  {price:0}, {price:1.1}, {price:0.31}, {price:0.30000000000000004}, {extra:1}]) {
                await assert.rejects(() => submit({ ...good, ...change }));
              }
              assert.equal(calls, 0);
              const result = await submit(good);
              assert.equal(calls, 1);
              assert.deepEqual(result.body, good);
              assert.equal(request.url.searchParams.get('term'), '😀');
              assert.equal(request.url.searchParams.has('offset'), false);
              assert.equal(new Headers(request.init.headers).has('limit'), false);
              if (part === 'body') assert.deepEqual(JSON.parse(request.init.body), good);
              else {
                const form = media === 'multipart/form-data' ? request.init.body : new URLSearchParams(request.init.body);
                assert.deepEqual(form.getAll('tags'), ['a','b']);
                assert.equal(form.get('price'), '0.3');
                assert.equal(form.get('active'), 'false');
                assert.equal(form.get('label'), '');
              }
              reply = { ...good, tags:['a','a'] };
              await assert.rejects(() => submit(good), error => error.stage === 'response' && error.status === 200
                && error.issues[0].path === 'response.body.tags' && error.issues[0].code === 'UNIQUE_ITEMS');
              assert.equal(calls, 2);
              console.log('Valibot contract passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
        output.Should().Contain("Valibot contract passed");
    }

    /// <summary>Configures both validator diagnostics and exported defaults to exercise their independence.</summary>
    /// <returns>The TypeScript generation options for each test.</returns>
    private static TypeScriptGenerationOptions Options() => new()
    {
        Transports = ["fetch"], ValidationLibrary = "valibot", DetailedValidation = true, GenerateDefaultValues = true
    };

    /// <summary>Reads the same wire contract for each supported request encoding.</summary>
    /// <param name="media">The declared request media type.</param>
    /// <returns>The parsed OpenAPI document.</returns>
    private static async Task<OpenApiDocument> LoadDocument(string media)
    {
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(Contract.Replace("__media__", media, StringComparison.Ordinal)));
        var parsed = await OpenApiDocument.LoadAsync(source, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return parsed.Document!;
    }
}
