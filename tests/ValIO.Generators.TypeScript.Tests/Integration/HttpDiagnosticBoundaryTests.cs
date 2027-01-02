using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Verifies the difference between absent representations, empty JSON and transport failures.</summary>
[TestFixture]
[Category("NodeIntegration")]
public sealed class HttpDiagnosticBoundaryTests
{
    /// <summary>Checks exact and range contracts without relying on a validator to detect a missing JSON document.</summary>
    /// <returns>The generated SDK compilation and assertions against an isolated loopback HTTP server.</returns>
    [Test]
    public async Task RequiredJsonRejectsEmptySuccessWithoutConsumingBodylessResponses()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/bodyless-range-3.1.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["fetch", "solid", "nextjs", "axios"], TransportDiagnostics = true
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles.ToList(), "Required JSON diagnostics", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const http = require('node:http');
            const { once } = require('node:events');
            const axios = require('axios');
            const { ValioCallError } = require(path.join(root, 'runtime/call-diagnostics.js'));
            const { ValioResponseParseError } = require(path.join(root, 'runtime/response-parse-error.js'));
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function (name, ...args) {
              if (name === 'next/cache') return {};
              return load.call(this, name, ...args);
            };
            let status, data;
            const server = http.createServer((request, response) => {
              response.writeHead(status, { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(data) });
              response.end(data);
            });
            (async () => {
              server.listen(0, '127.0.0.1');
              await once(server, 'listening');
              try {
                const baseURL = 'http://127.0.0.1:' + server.address().port;
                for (const transport of ['fetch', 'solid', 'nextjs', 'axios']) {
                  const client = transport === 'axios'
                    ? axios.create({ adapter: 'http', proxy: false, baseURL })
                    : (url, init) => fetch(new URL(url, baseURL), init);
                  const events = [];
                  const invoke = (name, code, body = '') => {
                    status = code;
                    data = body;
                    events.length = 0;
                    const fn = require(path.join(root, 'api', name, name + '.' + transport + '.js'))[name];
                    return fn({ onValioDiagnostic: event => events.push(event) }, undefined, client);
                  };
                  for (const [name, code] of [['readMixed', 200], ['readRange', 200], ['readRange', 201]]) {
                    await assert.rejects(invoke(name, code), error => {
                      assert.ok(error instanceof ValioCallError, transport);
                      assert.equal(error.diagnostic, events.at(-1));
                      assert.equal(error.diagnostic.status, code);
                      assert.equal(error.diagnostic.stage, 'response-json');
                      assert.ok(error.cause instanceof ValioResponseParseError);
                      assert.ok(error.cause.cause instanceof SyntaxError);
                      return true;
                    });
                    assert.deepEqual(events.map(event => event.code), ['request_sent', 'response_received', 'invalid_json']);
                  }
                  for (const [name, code] of [['inspectMixed', 200], ['readMixed', 201], ['readMixed', 204],
                                             ['readRange', 202], ['readRange', 204], ['readRange', 205]]) {
                    const result = await invoke(name, code);
                    assert.equal(result.isSuccessful, true, transport);
                    assert.equal(result.body, undefined);
                    assert.deepEqual(events.map(event => event.code), ['request_sent', 'response_received']);
                  }
                  assert.equal((await invoke('readMixed', 200, '""')).body, '');
                  assert.equal((await invoke('readRange', 201, '0')).body, 0);
                  const failure = await invoke('readMixed', 404);
                  assert.equal(failure.isFailed, true);
                  assert.equal(failure.body, undefined);
                  assert.deepEqual(events.map(event => event.code), ['request_sent', 'response_received', 'http_error']);
                  const unmatched = await invoke('readExact', 203);
                  assert.equal(unmatched.isSuccessful, false);
                  assert.equal(unmatched.body, undefined);
                }
                console.log('empty JSON boundaries passed');
              } finally {
                server.close();
                server.closeAllConnections();
              }
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios");
        output.Should().Contain("empty JSON boundaries passed");
    }

    /// <summary>Distinguishes interceptor failures from cancellation after dispatch and JSON errors from adapter setup failures.</summary>
    /// <returns>The generated Axios exchange and its diagnostic assertions.</returns>
    [Test]
    public async Task InterceptorFailureRetainsItsStageAfterSignalAborts()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/response-metadata-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["axios"], AxiosDiagnostics = true
        });
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const axios = require('axios');
            const { readReport, ValioCallError } = require(path.join(root, 'index.js'));
            const events = [];
            const options = { onValioDiagnostic: event => events.push(event) };
            const verify = async (client, signal, cause, expected) => {
              events.length = 0;
              await assert.rejects(readReport(options, signal, client), error => {
                assert.ok(error instanceof ValioCallError);
                assert.equal(error.cause, cause);
                assert.equal(error.diagnostic, events.at(-1));
                assert.equal(error.diagnostic.code, expected);
                return true;
              });
            };
            (async () => {
              for (const [cause, code] of [
                [new Error('interceptor failed'), 'response_interceptor_failed'],
                [new axios.CanceledError(), 'cancelled']
              ]) {
                const controller = new AbortController();
                const client = axios.create({ adapter: async config => ({
                  config, status: 200, headers: { 'Content-Type': 'application/json' }, data: '"ok"'
                }) });
                client.interceptors.response.use(() => {
                  controller.abort();
                  throw cause;
                });
                await verify(client, controller.signal, cause, code);
                assert.equal(events.at(-1).status, 200);
              }
              const invalidAdapter = new SyntaxError('invalid adapter setup');
              await verify(axios.create({ adapter: async () => { throw invalidAdapter; } }),
                undefined, invalidAdapter, 'transport_failed');
              assert.equal(events.at(-1).status, undefined);
              console.log('interceptor boundaries passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios");
        output.Should().Contain("interceptor boundaries passed");
    }
}
