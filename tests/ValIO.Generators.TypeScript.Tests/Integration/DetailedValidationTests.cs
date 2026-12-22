using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Verifies opt-in structural diagnostics using generated operations and actual schema libraries.</summary>
[TestFixture]
public sealed class DetailedValidationTests
{
    /// <summary>A contract with all parameter locations, nested arrays, secrets and a documented error status.</summary>
    private const string Contract = """
        {
          "openapi":"3.0.3", "info":{"title":"Validation","version":"1"},
          "paths":{
            "/items/{id}":{"post":{
              "operationId":"writeItem",
              "parameters":[
                {"in":"path","name":"id","required":true,"schema":{"type":"integer","minimum":1}},
                {"in":"query","name":"search-term","schema":{"type":"string","minLength":3}},
                {"in":"header","name":"X-Api-Key","required":true,"schema":{"type":"string","maxLength":5}},
                {"in":"header","name":"Cookie","schema":{"type":"string","maxLength":5}}
              ],
              "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Batch"}}}},
              "responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Batch"}}}}}
            }},
            "/lookup":{"get":{
              "operationId":"lookupItems",
              "parameters":[{"in":"query","name":"term","required":true,"schema":{"type":"string","minLength":3}}],
              "responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Batch"}}}}}
            }},
            "/batch":{"post":{
              "operationId":"queueItems",
              "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Batch"}}}},
              "responses":{"204":{"description":"queued"}}
            }},
            "/items":{"get":{
              "operationId":"readItems",
              "responses":{
                "200":{"description":"ok","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Batch"}}}},
                "422":{"description":"invalid","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Batch"}}}}
              }
            }}
          },
          "components":{"schemas":{
            "Batch":{"type":"object","required":["items"],"properties":{
              "items":{"type":"array","items":{"$ref":"#/components/schemas/Item"}},
              "token":{"type":"string","maxLength":5}
            }},
            "Item":{"type":"object","required":["count"],"properties":{"count":{"type":"integer","minimum":1}}}
          }}
        }
        """;

    /// <summary>Reads the synthetic OpenAPI contract using the normal document reader.</summary>
    /// <returns>The input for a full generation pipeline.</returns>
    private static async Task<OpenApiDocument> Document()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return parsed.Document!;
    }

    /// <summary>Checks option validation, default schema selection and unchanged generated modules when disabled.</summary>
    /// <returns>The asynchronous pipeline assertions.</returns>
    [Test]
    public async Task OptInRequiresBooleanAndDefaultsToZod4()
    {
        var descriptor = new TypeScriptOptionsDescriptor();
        descriptor.ParseOptions(new() { ["detailedValidation"] = JsonSerializer.SerializeToElement("yes") }, out var errors);
        errors.Should().ContainSingle().Which.Should().Contain("detailedValidation");
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(
            new() { ["detailedValidation"] = JsonSerializer.SerializeToElement(true) }, out var valid)!;
        valid.Should().BeEmpty();
        options.ValidationLibrary.Should().Be("zod4");
        descriptor.GetOptionDescriptions().Single(option => option.Name == "detailedValidation").DefaultValue.Should().Be("false");

        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await Document(), new TypeScriptGenerationOptions { ValidationLibrary = "zod4" });
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath.Contains("runtime/validation") ||
            file.Content.Contains("validateValio") || file.Content.Contains("ValioValidationError") ||
            file.Content.Contains("validateWriteItemRequest"));
    }

    /// <summary>Runs grouped request and status-specific response diagnostics with the selected validator.</summary>
    /// <param name="library">The validator package, or null to select the implicit Zod 4 profile.</param>
    /// <returns>The strict TypeScript compilation and Node execution checks.</returns>
    [TestCase(null)]
    [TestCase("zod3")]
    [TestCase("valibot")]
    [TestCase("typebox")]
    [Category("NodeIntegration")]
    public async Task GeneratedDiagnosticsAreSafeAndSurviveQueryBoundaries(string? library)
    {
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await Document(), new TypeScriptGenerationOptions
        {
            DetailedValidation = true,
            ValidationLibrary = library,
            Transports = library == null
                ? ["fetch", "axios", "ky", "ofetch", "got", "undici", "solid", "nextjs", "angular-promise", "angular-rxjs"]
                : ["fetch", "axios"],
            EmitResponseParseErrorHook = true,
            QueryWrapper = "tanstack-react",
            QueryTransport = "fetch",
            QueryErrorMessages = new() { ["readItems"] = "Could not read items." }
        });
        var consumer = new GeneratedFile("preflight-consumer.ts", """
            import { validateLookupItemsRequest, validateQueueItemsRequest } from "./index";
            const checked: void = validateLookupItemsRequest({ term: "paper" });
            validateQueueItemsRequest({ body: { items: [{ count: 2 }] } });
            // @ts-expect-error The preflight expects the same request object as the client.
            validateQueueItemsRequest({ items: [] });
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer], "Detailed validation", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const library = {{JsonSerializer.Serialize(library ?? "zod4")}};
            const { ValioValidationError, getValioValidationValue } = require(path.join(root, 'runtime/validation.js'));
            const { QueryClient, MutationObserver } = require('@tanstack/react-query');
            const load = (name, transport) => require(path.join(root, 'api', name, name + '.' + transport + '.js'));
            const secret = 'never-copy-this-secret';
            const good = { route:{ id:1 }, query:{ search_term:'item' }, headers:{ X_Api_Key:'abc' }, body:{ items:[{ count:1 }] } };
            const invalid = { items:[{ count:1 }, { count:secret }], token:secret };
            const check = (operationId, status, expectedPath, code) => error => {
              assert.ok(error instanceof ValioValidationError, String(error));
              assert.equal(error.operationId, operationId);
              assert.equal(error.status, status);
              assert.equal(error.stage, status ? 'response' : 'request');
              assert.ok(!('cause' in error));
              assert.ok(![String(error), error.stack, JSON.stringify(error), require('util').inspect(error)].join(' ').includes(secret));
              const issue = error.issues[0];
              assert.equal(issue.path, expectedPath);
              assert.equal(issue.operationId, operationId);
              assert.equal(issue.status, status);
              assert.equal(issue.stage, error.stage);
              if (code) assert.equal(issue.code, code);
              assert.ok(issue.actual && issue.expected);
              return true;
            };
            const json = (body, status = 200) => new Response(JSON.stringify(body), { status, headers:{ 'Content-Type':'application/json' } });
            (async () => {
              const { validateLookupItemsRequest } = load('lookupItems', 'params.schema');
              const { validateWriteItemRequest } = load('writeItem', 'params.schema');
              const { validateQueueItemsRequest } = load('queueItems', 'params.schema');
              let sent = 0;
              globalThis.fetch = async () => { sent++; return json(good.body); };
              const snapshot = structuredClone(good);
              assert.equal(validateLookupItemsRequest({ term:'item' }), undefined);
              assert.equal(validateWriteItemRequest(good), undefined);
              assert.equal(validateQueueItemsRequest({ body:good.body }), undefined);
              assert.throws(() => validateLookupItemsRequest({ term:'x' }),
                check('lookupItems', 0, 'request.query.term', 'MIN_LENGTH'));
              assert.throws(() => validateWriteItemRequest({ ...good, route:{} }),
                check('writeItem', 0, 'request.path.id', 'REQUIRED'));
              assert.throws(() => validateWriteItemRequest({ ...good, headers:{ X_Api_Key:secret } }),
                check('writeItem', 0, 'request.headers["X-Api-Key"]'));
              assert.throws(() => validateWriteItemRequest({ ...good, body:invalid }),
                check('writeItem', 0, 'request.body.items[1].count', 'TYPE_MISMATCH'));
              assert.throws(() => validateQueueItemsRequest({ body:invalid }),
                check('queueItems', 0, 'request.body.items[1].count', 'TYPE_MISMATCH'));
              assert.equal(sent, 0);
              assert.deepEqual(good, snapshot);
              for (const transport of ['fetch','axios']) {
                const { writeItem } = load('writeItem', transport);
                const { readItems } = load('readItems', transport);
                let calls = 0;
                let data = invalid;
                let status = 200;
                const reply = transport === 'fetch' ? async () => { calls++; return json(data, status); }
                  : require('axios').create({ adapter: async config => {
                      calls++;
                      return { config, status, data:JSON.stringify(data), headers:{ 'Content-Type':'application/json' } };
                    } });
                const write = params => writeItem(params, undefined, undefined, reply);
                await assert.rejects(write({ ...good, route:{} }), check('writeItem', 0, 'request.path.id', 'REQUIRED'));
                await assert.rejects(write({ ...good, query:{ search_term:'x' } }), error => {
                  check('writeItem', 0, 'request.query["search-term"]', 'MIN_LENGTH')(error);
                  const issue = error.issues[0];
                  assert.equal(issue.size, 1);
                  assert.equal(getValioValidationValue(issue, 'request.query.other'), undefined);
                  assert.equal(getValioValidationValue(issue, issue.path), 'x');
                  return true;
                });
                await assert.rejects(write({ ...good, headers:{ X_Api_Key:secret, Cookie:secret } }), error => {
                  check('writeItem', 0, 'request.headers["X-Api-Key"]')(error);
                  assert.equal(error.issues.length, 2);
                  for (const issue of error.issues) {
                    assert.equal(getValioValidationValue(issue, issue.path), undefined);
                    assert.equal(issue.size, undefined);
                  }
                  return true;
                });
                await assert.rejects(write({ ...good, body:{items:[{ count:0 }]} }),
                  check('writeItem', 0, 'request.body.items[0].count', 'MINIMUM'));
                await assert.rejects(write({ ...good, body:invalid }), error => {
                  check('writeItem', 0, 'request.body.items[1].count', 'TYPE_MISMATCH')(error);
                  const issue = error.issues[0];
                  assert.equal(issue.actual, 'string');
                  if (library.startsWith('zod')) assert.equal(issue.validatorCode, 'invalid_type');
                  if (library !== 'typebox') {
                    const token = error.issues.find(i => i.path === 'request.body.token');
                    assert.equal(getValioValidationValue(token, token.path), undefined);
                    assert.equal(token.size, undefined);
                  }
                  return true;
                });
                assert.equal(calls, 0);
                for (status of [200,422]) {
                  await assert.rejects(readItems(undefined, undefined, reply),
                    check('readItems', status, 'response.body.items[1].count', 'TYPE_MISMATCH'));
                }
                const handled = await readItems({ onResponseParseError: () => 'return-undefined' }, undefined, reply);
                assert.equal(handled.status, 422);
                assert.equal(handled.body, undefined);
                status = 200;
                data = good.body;
                assert.deepEqual((await write(good)).body, good.body);
              }
              if (library === 'zod4') {
                const mock = {
                  got: async () => ({ statusCode:200, body:invalid }),
                  ky: { get:async () => json(invalid) },
                  ofetch: { raw:async () => ({ status:200, _data:invalid }) },
                  undici: async () => ({ statusCode:200, body:json(invalid) }),
                  solid: async () => json(invalid),
                  nextjs: async () => json(invalid)
                };
                for (const [transport, reply] of Object.entries(mock)) {
                  const args = ['got', 'ofetch', 'undici'].includes(transport) ? [undefined, reply] : [undefined, undefined, reply];
                  await assert.rejects(load('readItems', transport).readItems(...args),
                    check('readItems', 200, 'response.body.items[1].count'));
                  await assert.rejects(load('writeItem', transport).writeItem({ ...good, body:invalid }, ...args),
                    check('writeItem', 0, 'request.body.items[1].count'));
                }
                require('@angular/compiler');
                const { of, firstValueFrom } = require('rxjs');
                for (const suffix of ['', 'Promise']) {
                  const service = 'Client' + suffix + 'Service';
                  const Service = require(path.join(root, 'api', 'api' + service + '.service.js'))['Api' + service];
                  const instance = new Service({ get: () => of({ status:200, body:invalid }) });
                  await assert.rejects(async () => instance.writeItem({ ...good, body:invalid }),
                    check('writeItem', 0, 'request.body.items[1].count'));
                  const result = instance.readItems();
                  await assert.rejects(suffix ? result : firstValueFrom(result), check('readItems', 200, 'response.body.items[1].count'));
                }
              }
              globalThis.fetch = async () => new Response('{"bad":"' + secret, {status:200});
              await assert.rejects(load('readItems', 'fetch').readItems(), check('readItems', 200, 'response.body', 'INVALID_JSON'));
              const client = new QueryClient({ defaultOptions:{ queries:{ retry:false }, mutations:{ retry:false } } });
              globalThis.fetch = async () => json(invalid);
              const query = load('readItems', 'query');
              const verifyQuery = error => {
                check('readItems', 200, 'response.body.items[1].count')(error);
                assert.equal(error.message, 'Could not read items.');
                return true;
              };
              await assert.rejects(client.fetchQuery(query.getReadItemsQueryOptions()), verifyQuery);
              await assert.rejects(client.fetchInfiniteQuery(query.getReadItemsInfiniteQueryOptions()), verifyQuery);
              await assert.rejects(query.prefetchReadItemsQuery(client), verifyQuery);
              await assert.rejects(query.prefetchReadItemsInfiniteQuery(client), verifyQuery);
              const mutation = new MutationObserver(client, load('writeItem', 'query').getWriteItemMutationOptions());
              await assert.rejects(mutation.mutate({ ...good, body:invalid }), check('writeItem', 0, 'request.body.items[1].count'));
              await assert.rejects(mutation.mutate(good), check('writeItem', 200, 'response.body.items[1].count'));
              client.clear();
              console.log('detailed validation passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
        output.Should().Contain("detailed validation passed");
    }
}
