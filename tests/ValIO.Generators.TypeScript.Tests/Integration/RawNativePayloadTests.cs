using System.Text.Json;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks raw payloads at the boundary between generated clients and their native adapters.</summary>
[TestFixture]
public sealed class RawNativePayloadTests
{
    /// <summary>Compiles the adapters and exercises their actual request options and response readers.</summary>
    /// <param name="transport">The native API to model at the HTTP boundary.</param>
    /// <returns>The asynchronous compilation and runtime assertions.</returns>
    [TestCase("got")]
    [TestCase("ky")]
    [TestCase("ofetch")]
    [TestCase("undici")]
    [TestCase("angular-promise")]
    [TestCase("angular-rxjs")]
    [TestCase("solid")]
    [Category("NodeIntegration")]
    public async Task RawValuesRetainTheirWireRepresentation(string transport)
    {
        await using var stream = new MemoryStream(Contract());
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = [transport], ValidationLibrary = null,
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, $"{transport} raw HTTP bodies", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$$"""
            const transport = {{{JsonSerializer.Serialize(transport)}}};
            const angular = transport.startsWith('angular-');
            const moduleLoader = require('node:module');
            const original = moduleLoader._load;
            let captured, reply, media, status;
            const native = (url, options) => {
              captured = options;
              const headers = new Headers({'Content-Type': media});
              const bytes = reply instanceof Uint8Array;
              const response = new Response(reply, { status, headers });
              if (transport === 'got') {
                assert.equal(options.responseType, bytes ? 'buffer' : 'text');
                return {statusCode:status, headers:Object.fromEntries(headers), body:bytes ? Buffer.from(reply) : reply};
              }
              if (transport === 'undici')
                return {statusCode:status, headers:Object.fromEntries(headers), body:response};
              if (transport === 'ofetch') {
                assert.equal(options.responseType, bytes ? 'arrayBuffer' : 'text');
                return {status, headers, _data:bytes ? reply.slice().buffer : reply};
              }
              if (angular) {
                assert.equal(options.observe, 'response');
                assert.equal(options.responseType, bytes ? 'arraybuffer' : 'text');
                return require('rxjs').of({status, headers, body:bytes ? reply.slice().buffer : reply});
              }
              return response;
            };
            moduleLoader._load = function(name, ...args) {
              if (name === 'ky') return { __esModule:true, default:{ post:native } };
              if (name === 'got') return { __esModule:true, default:native };
              if (name === 'ofetch') return { $fetch:{ raw:native } };
              if (name === 'undici') return { request:native };
              if (name === '@angular/core') return { Injectable:() => service => service };
              if (name === '@angular/common/http') return { HttpHeaders:class extends Headers {
                set(key, value) { super.set(key, value); return this; }
              }};
              return original.call(this, name, ...args);
            };
            globalThis.fetch = native;
            async function invoke(name, params, responseBody, contentType, code = 200) {
              reply = responseBody;
              media = contentType;
              status = code;
              captured = undefined;
              let result;
              if (angular) {
                const service = transport === 'angular-promise' ? 'payloadsPromiseService' : 'payloadsService';
                const exports = require(path.join(root, 'api', service + '.service.js'));
                const Service = exports[service[0].toUpperCase() + service.slice(1)];
                const client = new Service({post:(url, body, options) => native(url, {...options, body})});
                const pending = client[name](params);
                result = await (transport === 'angular-rxjs' ? require('rxjs').firstValueFrom(pending) : pending);
              } else {
                const endpoint = require(path.join(root, 'api', name, name + '.' + transport + '.js'))[name];
                result = await endpoint(params);
              }
              assert.equal(result.status, code);
              assert.equal(captured.json, undefined);
              return result.body;
            }
            const mime = () => new Headers(captured.headers).get('content-type');
            (async () => {
              for (const [name, value] of [['sendText',''], ['sendText','"quoted"'], ['sendText','Пример\nπ'],
                                           ['sendText','false'], ['sendFlag',false], ['sendCount',0]]) {
                assert.equal(await invoke(name, {body:value}, String(value), 'text/plain; charset=utf-8'), value);
                assert.equal(mime(), 'text/plain');
                assert.equal(captured.body, String(value));
              }
              assert.equal(await invoke('sendText', {}, 'no payload', 'text/plain'), 'no payload');
              assert.equal(captured.body, undefined);
              const octets = new Uint8Array([19,0,255,194,0,25]).subarray(1,5);
              for (const name of ['sendFile','sendBytes']) {
                const payload = name === 'sendFile' ? new Blob([octets]) : octets;
                const actual = await invoke(name, {body:payload}, octets, 'application/octet-stream');
                assert.equal(mime(), 'application/octet-stream');
                assert.deepEqual(Array.from(new Uint8Array(await new Response(captured.body).arrayBuffer())), Array.from(octets));
                if (name === 'sendFile') {
                  assert.ok(actual instanceof Blob);
                  assert.equal(actual.type, 'application/octet-stream');
                }
                else assert.ok(actual instanceof Uint8Array);
                assert.deepEqual(Array.from(new Uint8Array(await new Response(actual).arrayBuffer())), Array.from(octets));
              }
              await invoke('sendFile', {}, octets, 'application/octet-stream');
              assert.equal(captured.body, undefined);
              assert.equal(await invoke('sendText', {body:'request'}, '"response"', 'application/json', 201), 'response');
              console.log('raw native payloads passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "rxjs");
        output.Should().Contain("raw native payloads passed");
    }

    /// <summary>Creates scalar and binary POST operations with a separate JSON success status.</summary>
    /// <returns>A UTF-8 OpenAPI document for the transport matrix.</returns>
    private static byte[] Contract()
    {
        var cases = new (string Name, object Schema, bool Binary)[]
        {
            ("sendText", new { type = "string" }, false),
            ("sendFlag", new { type = "boolean" }, false),
            ("sendCount", new { type = "integer" }, false),
            ("sendFile", new { type = "string", format = "binary" }, true),
            ("sendBytes", new { type = "string", format = "byte" }, true),
        };
        var paths = new Dictionary<string, object>();
        foreach (var (name, schema, binary) in cases)
        {
            var media = binary ? "application/octet-stream" : "text/plain";
            var content = new Dictionary<string, object> { [media] = new { schema } };
            var responses = new Dictionary<string, object> { ["200"] = new { description = "Echo", content } };
            if (name == "sendText")
                responses["201"] = new
                {
                    description = "Created",
                    content = new Dictionary<string, object> { ["application/json"] = new { schema } },
                };
            var post = new
            {
                operationId = name, tags = new[] { "Payloads" },
                requestBody = new { required = name is not ("sendText" or "sendFile"), content }, responses,
            };
            paths["/" + name] = new { post };
        }
        return JsonSerializer.SerializeToUtf8Bytes(new { openapi = "3.0.3", info = new { title = "Payloads", version = "1" }, paths });
    }
}
