using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the content type, wire bytes and status-specific readers of native HTTP clients.</summary>
[TestFixture]
public sealed class RawBodyTransportTests
{
    /// <summary>Declares text scalars, files and typed byte arrays alongside a negotiated error body.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Bodies","version":"1"},
          "paths":{
            "/text":{"post":{"operationId":"sendText",
              "requestBody":{"content":{"text/plain; charset=utf-8":{"schema":{"type":"string"}}}},
              "responses":{"200":{"description":"ok","content":{"text/plain; charset=utf-8":{"schema":{"type":"string"}}}}}
            }},
            "/flag":{"post":{"operationId":"sendFlag",
              "requestBody":{"required":true,"content":{"text/plain":{"schema":{"type":"boolean"}}}},
              "responses":{"200":{"description":"ok","content":{"text/plain":{"schema":{"type":"boolean"}}}}}
            }},
            "/count":{"post":{"operationId":"sendCount",
              "requestBody":{"required":true,"content":{"text/plain":{"schema":{"type":"integer"}}}},
              "responses":{"200":{"description":"ok","content":{"text/plain":{"schema":{"type":"integer"}}}}}
            }},
            "/file":{"post":{"operationId":"sendFile",
              "requestBody":{"required":true,"content":{"application/octet-stream":{"schema":{"type":"string","format":"binary"}}}},
              "responses":{
                "200":{"description":"ok","content":{
                  "application/octet-stream":{"schema":{"type":"string","format":"binary"}},
                  "text/plain":{"schema":{"type":"string"}}
                }},
                "204":{"description":"empty"},
                "400":{"description":"error","content":{"application/problem+json":{"schema":{"type":"string"}}}},
                "409":{"description":"conflict","content":{"text/plain":{"schema":{"type":"string"}}}}
              }
            }},
            "/bytes":{"post":{"operationId":"sendBytes",
              "requestBody":{"required":true,"content":{"application/octet-stream":{"schema":{"type":"string","format":"byte"}}}},
              "responses":{"206":{"description":"part","content":{"application/octet-stream":{"schema":{"type":"string","format":"byte"}}}}}
            }}
          }
        }
        """;

    /// <summary>Rejects exact numbers on text-only responses before a JavaScript number could round them.</summary>
    /// <returns>The generation diagnostic assertion.</returns>
    [Test]
    public async Task ExactNumbers_RejectNonJsonNumericResponses()
    {
        const string contract = """
            {
              "openapi":"3.1.0", "info":{"title":"Exact text","version":"1"},
              "paths":{"/count":{"get":{"operationId":"readCount","responses":{
                "200":{"description":"ok","content":{"text/plain":{"schema":{"type":"integer","format":"int64"}}}}
              }}}}
            }
            """;
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        Func<Task> generate = () => harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"], ValidationLibrary = "zod4", ExactJsonNumbers = true
        });
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*readCount*200*text/plain*");
    }

    /// <summary>Verifies generated HTTP calls with both an Axios adapter and one-shot Fetch body streams.</summary>
    /// <param name="detailed">Whether the transport also applies typed schema and parse diagnostics.</param>
    /// <returns>The compilation and runtime assertions against the actual generated clients.</returns>
    [TestCase(true)]
    [TestCase(false)]
    [Category("NodeIntegration")]
    public async Task RawValues_RoundTripWithoutJsonCoercion(bool detailed)
    {
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch", "nextjs", "axios"], DetailedValidation = detailed,
            ValidationLibrary = detailed ? "zod4" : null, IncludeResponseHeaders = detailed
        });
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles], "plain text and byte-preserving adapters");
        var result = await GeneratedTypeScriptRuntime.Run(context, """
            const axios = require('axios');
            (async () => {
              const mime = 'application/octet-stream';
              const text = 'text/plain; charset=utf-8';
              const bytes = Uint8Array.from([9, 0, 255, 195, 40, 128, 10, 7]).subarray(1, 7);
              const expected = [...bytes];
              for (const transport of ['fetch','nextjs','axios']) {
                let request;
                const invoke = async (name, body, reply, type, status = 200, options) => {
                  const send = require(path.join(root, 'api', name, name + '.' + transport + '.js'))[name];
                  const headers = { 'Content-Type':type };
                  if (reply === '') headers['Content-Length'] = '0';
                  const adapter = async config => {
                    request = { body:config.data, mime:config.headers.get('Content-Type') };
                    const binary = name === 'sendFile' || name === 'sendBytes';
                    assert.equal(config.responseType, binary ? 'arraybuffer' : 'text');
                    const data = binary && reply != null ? Buffer.from(reply) : reply;
                    return { config, status, headers, data };
                  };
                  const fetch = async (_, init) => {
                    request = { body:init.body, mime:new Headers(init.headers).get('Content-Type') };
                    const response = new Response(reply, { status, headers });
                    const reader = status === 204 ? undefined : type.includes('octet-stream')
                      ? name === 'sendBytes' ? 'arrayBuffer' : 'blob'
                      : 'text';
                    for (const method of ['text', 'blob', 'arrayBuffer', 'json']) {
                      if (method !== reader && !type.includes('json'))
                        response[method] = () => { throw Error(name + ' unexpected reader ' + method); };
                    }
                    return response;
                  };
                  return send({ body }, options, undefined, transport === 'axios' ? axios.create({ adapter }) : fetch);
                };
                for (const value of ['', 'false', '0', 'null', '"raw"', 'π\n☃']) {
                  assert.equal((await invoke('sendText', value, value, text)).body, value);
                  assert.equal(request.mime, text);
                  assert.equal(request.body, value);
                }
                await invoke('sendText', undefined, '', text);
                assert.equal(request.body, undefined);
                await invoke('sendText', 'test', 'ok', text, 200, { headers:{ 'Content-Type':'text/plain; charset=us-ascii' } });
                assert.equal(request.mime, 'text/plain; charset=us-ascii');
                for (const [name, value] of [['sendFlag', false], ['sendCount', 0]]) {
                  assert.equal((await invoke(name, value, String(value), text)).body, value);
                  assert.equal(request.body, String(value));
                  assert.equal(request.mime, 'text/plain');
                }
                const input = new Blob([bytes], {type:'application/x-custom'});
                const file = (await invoke('sendFile', input, bytes, mime)).body;
                assert.equal(request.mime, mime);
                const sent = request.body instanceof Blob ? await request.body.arrayBuffer() : request.body;
                assert.deepEqual([...new Uint8Array(sent)], expected);
                assert(file instanceof Blob);
                assert.equal(file.type, mime);
                assert.deepEqual([...new Uint8Array(await file.arrayBuffer())], expected);
                const part = (await invoke('sendBytes', bytes, bytes, mime, 206)).body;
                assert(part instanceof Uint8Array);
                assert.deepEqual([...part], expected);
                assert.deepEqual([...new Uint8Array(request.body)], expected);
                assert.equal((await invoke('sendFile', input, 'false', text)).body, 'false');
                assert.equal((await invoke('sendFile', input, null, mime, 204)).body, undefined);
                const problem = await invoke('sendFile', input, '"missing"', 'application/problem+json', 400);
                assert.equal(problem.body, 'missing');
                assert.equal(problem.isFailed, true);
                assert.equal((await invoke('sendFile', input, '', text, 409)).body, '');
                await assert.rejects(() => invoke('sendFile', input, 'bad', 'application/xml'));
              }
              console.log('raw response codecs passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios", "zod4");
        result.Should().Contain("raw response codecs passed");
    }
}
