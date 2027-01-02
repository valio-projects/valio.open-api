using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the shared diagnostic contract through the Fetch, Next.js and SolidStart clients.</summary>
[TestFixture]
public sealed class FetchDiagnosticsRuntimeTests
{
    /// <summary>Checks that SolidStart can generate a self-contained client with no Fetch sibling or Axios dependency.</summary>
    /// <returns>The asynchronous pipeline assertions.</returns>
    [Test]
    public async Task SolidStart_EmitsDiagnosticsAndTypedHeadersOnlyWhenRequested()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/response-metadata-3.0.json");
        var defaults = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["solid"] });
        defaults.GeneratedFiles.Should().NotContain(file => file.Content.Contains("ValioCall", StringComparison.Ordinal));

        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["solid"], TransportDiagnostics = true, IncludeResponseHeaders = true
        });
        var files = context.GeneratedFiles;
        files.Should().ContainSingle(file => file.RelativePath == "runtime/call-diagnostics.ts");
        files.Should().ContainSingle(file => file.RelativePath == "runtime/response-parse-error.ts");
        files.Should().NotContain(file => file.RelativePath == "runtime/axios-diagnostics.ts");
        files.Single(file => file.RelativePath.EndsWith("readReport.solid.ts", StringComparison.Ordinal)).Content
            .Should().StartWith("\"use server\";").And.Contain("createValioCall(").And.Contain("valioCall.parseHook(undefined)");
        files.Single(file => file.RelativePath.EndsWith("readReport.results.ts", StringComparison.Ordinal)).Content
            .Should().Contain("headers?:");
    }

    /// <summary>Verifies callback isolation, native error causes and the original status-specific result contract.</summary>
    /// <returns>The asynchronous TypeScript compilation and runtime assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task Diagnostics_ObserveNativeExchangesWithoutChangingResultsOrLeakingCallbacks()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["fetch", "nextjs", "solid"], TransportDiagnostics = true, ValidationLibrary = "zod4",
            EmitResponseParseErrorHook = true, IncludeResponseHeaders = true
        });
        var files = context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".ts", StringComparison.Ordinal)).ToList();
        files.Add(new GeneratedFile("fetch-consumer.ts", """
            import { mixed as fetchMixed } from './api/mixed/mixed.fetch';
            import { mixed as nextMixed } from './api/mixed/mixed.nextjs';
            import { mixed as solidMixed } from './api/mixed/mixed.solid';
            import type { ValioCallOptions } from './index';

            const observer: ValioCallOptions = {
              onValioDiagnostic(event) {
                const status: number | undefined = event.status;
                // @ts-expect-error The native exchange is not part of diagnostic metadata.
                void event.request;
              }
            };
            const input = { body: 'request' };
            void fetchMixed(input, { ...observer, credentials: 'include', onResponseParseError: () => 'throw' });
            void nextMixed(input, { ...observer, next: { tags: ['tag'] } });
            void solidMixed(input, observer);
            """));
        await GeneratedTypeScriptCompiler.Compile(files, "Fetch diagnostics", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { ValioCallError } = require(path.join(root, 'runtime/call-diagnostics.js'));
            const { ValioResponseParseError } = require(path.join(root, 'runtime/response-parse-error.js'));
            const requestId = 'c3024707-5e1f-4900-88b6-6b862df20ce6';
            const responseId = 'ac390d40-4bdf-4995-84e3-7d12ba131d19';
            const secret = 'private-test-value';
            const headers = { 'content-type': 'application/json', 'X-Response-ID': responseId, 'Retry-After': '37' };
            const reply = (status, body) => new Response(body, { status, headers });

            async function exercise(transport) {
              const { mixed } = require(path.join(root, 'api/mixed/mixed.' + transport + '.js'));
              const { uploadOptional } = require(path.join(root, 'api/uploadOptional/uploadOptional.' + transport + '.js'));
              const events = [];
              const observed = [];
              const codes = () => events.map(event => event.code);
              const observer = event => {
                events.push(event);
                throw new Error('ignored observer failure');
              };
              const invoke = (client, overrides = {}, body = secret, signal) => {
                events.length = observed.length = 0;
                return mixed({ body }, { headers: { 'X-Request-ID': requestId, Authorization: secret },
                  onValioDiagnostic: observer, ...overrides }, signal, client);
              };
              async function failed(promise, code, cause) {
                let caught;
                await assert.rejects(promise, error => {
                  assert.ok(error instanceof ValioCallError);
                  assert.equal(error.diagnostic.code, code);
                  assert.equal(error.diagnostic, events.at(-1));
                  assert.equal(JSON.stringify(error).includes(secret), false);
                  if (cause !== undefined) assert.equal(error.cause, cause);
                  caught = error;
                  return true;
                });
                return caught;
              }

              const signal = new AbortController().signal;
              const result = await invoke(async (url, init) => {
                assert.equal(url, '/mixed');
                assert.equal(init.signal, signal);
                assert.equal(new Headers(init.headers).get('authorization'), secret);
                assert.equal('onValioDiagnostic' in init, false);
                assert.equal('onResponseParseError' in init, false);
                return reply(200, JSON.stringify(secret));
              }, { onResponseParseError: () => 'throw' }, secret, signal);
              assert.equal(result.isSuccessful, true);
              assert.equal(result.body, secret);
              assert.equal(result.headers['x-response-id'], responseId);
              assert.deepEqual(codes(), ['request_sent', 'response_received']);
              assert.equal(events[0].requestId, requestId);
              assert.equal(events[1].responseId, responseId);
              assert.equal(events[1].retryAfterSeconds, 37);
              for (const event of events) {
                assert.ok(Object.isFrozen(event));
                assert.equal(event.transport, transport);
                assert.equal(event.path, '/mixed');
                assert.equal(event.method, 'POST');
                assert.equal(event.operationId, 'mixed');
                assert.equal(JSON.stringify(event).includes(secret), false);
              }

              const native = new Error(secret);
              const offline = async () => { throw native; };
              await failed(invoke(offline, {}, 17), 'request_validation_failed');
              assert.deepEqual(codes(), ['request_validation_failed']);
              await failed(invoke(offline, { headers: { 'bad name': secret } }), 'request_serialization_failed');
              assert.deepEqual(codes(), ['request_serialization_failed']);
              await failed(invoke(offline), 'transport_failed', native);
              await failed(invoke(offline, {}, secret, AbortSignal.abort(native)), 'cancelled', native);
              const deadline = new DOMException(secret, 'TimeoutError');
              await failed(invoke(async () => { throw deadline; }, {}, secret, AbortSignal.abort(deadline)), 'timeout', deadline);
              await failed(invoke(async () => ({ status: 0, headers: new Headers() })), 'response_receive_failed');

              const interrupted = status => async () => reply(status, new ReadableStream({
                start(controller) { controller.error(native); }
              }));
              const read = await failed(invoke(interrupted(200)), 'response_receive_failed', native);
              assert.equal(read.diagnostic.status, 200);
              const incomplete = await invoke(interrupted(404));
              assert.equal(incomplete.status, 404);
              assert.equal(incomplete.body, undefined);
              assert.ok(codes().includes('response_receive_failed'));

              const malformed = await failed(invoke(async () => reply(200, '{')), 'invalid_json');
              assert.ok(malformed.cause instanceof ValioResponseParseError);
              assert.ok(malformed.cause.cause instanceof SyntaxError);
              assert.deepEqual(codes(), ['request_sent', 'response_received', 'invalid_json']);
              const invalid = await failed(invoke(async () => reply(200, '17')), 'response_validation_failed');
              assert.equal(invalid.diagnostic.status, 200);
              assert.equal(invalid.cause.phase, 'schema');

              const missing = await invoke(async () => reply(404, JSON.stringify({ reason: secret })));
              assert.deepEqual(missing.body, { reason: secret });
              assert.equal(missing.isFailed, true);
              assert.deepEqual(codes(), ['request_sent', 'response_received', 'http_error']);
              assert.equal(JSON.stringify(events).includes(secret), false);
              const expected = reply(404, '{');
              const strict = await failed(invoke(async () => expected, {
                onResponseParseError(context) { observed.push(context); return 'throw'; }
              }), 'invalid_json');
              assert.equal(observed.length, 1);
              assert.equal(observed[0].transport, transport === 'solid' ? 'fetch' : transport);
              assert.equal(observed[0].response, expected);
              assert.equal(observed[0].error, strict.cause);
              assert.equal('onValioDiagnostic' in observed[0].request, false);
              assert.equal(strict.diagnostic.status, 404);
              const handled = await invoke(async () => reply(200, '{'), { onResponseParseError: () => 'return-undefined' });
              assert.equal(handled.status, 200);
              assert.equal(handled.isFailed, true);
              assert.equal(handled.body, undefined);
              assert.equal(handled.headers['x-response-id'], responseId);
              assert.deepEqual(codes(), ['request_sent', 'response_received', 'invalid_json']);

              events.length = 0;
              const options = { onValioDiagnostic: observer };
              assert.equal(await uploadOptional({}, options, undefined, async () => reply(204, null)), undefined);
              assert.deepEqual(codes(), ['request_sent', 'response_received']);
              events.length = 0;
              const http = await failed(uploadOptional({}, options, undefined, async () => reply(503, null)), 'http_error');
              assert.equal(http.diagnostic.status, 503);
              assert.deepEqual(codes(), ['request_sent', 'response_received', 'http_error']);
            }
            (async () => {
              for (const transport of ['fetch', 'nextjs', 'solid']) await exercise(transport);
              console.log('Fetch diagnostics passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4");
        output.Should().Contain("Fetch diagnostics passed");
    }

    /// <summary>Confirms a successful Next.js binary response passes through without consuming the caller's stream.</summary>
    /// <returns>The asynchronous assertions over the generated Next.js module.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task NextJsDiagnostics_PreserveStreamingAndDisableCaching()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("CoreIR/csharp-binary-response-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["nextjs"], TransportDiagnostics = true
        });
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { ReadDocument } = require(path.join(root, 'api/readDocument/readDocument.nextjs.js'));
            const response = new Response('body', { headers: { 'Content-Type': 'application/pdf' } });
            const events = [];
            (async () => {
              const result = await ReadDocument({}, {
                cache: 'force-cache', next: { tags: ['unused'] },
                onValioDiagnostic(event) { events.push(event.code); }
              }, undefined, async (url, init) => {
                assert.equal(init.cache, 'no-store');
                assert.equal(init.next, undefined);
                assert.equal('onValioDiagnostic' in init, false);
                return response;
              });
              assert.equal(result.status, 200);
              assert.equal(result.body, response.body);
              assert.equal(response.bodyUsed, false);
              assert.deepEqual(events, ['request_sent', 'response_received']);
              await result.body.cancel();
              events.length = 0;
              const missing = await ReadDocument({}, { onValioDiagnostic(event) { events.push(event.code); } },
                undefined, async () => new Response('{', { status: 404, headers: { 'Content-Type': 'application/problem+json' } }));
              assert.equal(missing.status, 404);
              assert.equal(missing.isFailed, true);
              assert.equal(missing.body, undefined);
              assert.deepEqual(events, ['request_sent', 'response_received', 'http_error', 'invalid_json']);
              console.log('Next.js diagnostics passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
        output.Should().Contain("Next.js diagnostics passed");
    }

    /// <summary>Exercises the shared retry parser and preserves the phase when arbitrary causes mimic native cancellation.</summary>
    /// <returns>Completion after Node exercises the actual generated state machine without a network dependency.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task DiagnosticPolicyPreservesExplicitFailuresAndUsesAnUnambiguousServerClock()
    {
        // Arrange
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/response-metadata-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"], TransportDiagnostics = true,
        });

        // Act
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { createValioCall, valioRetryAfterSeconds: retry } = require(path.join(root, "runtime/call-diagnostics.js"));
            const now = "Sun, 06 Nov 1994 08:49:37 GMT";
            assert.equal(retry("Sun, 06 Nov 1994 08:50:22 GMT", now), 45);
            assert.equal(retry("Sun, 06 Nov 1994 08:49:36 GMT", now), 0);
            assert.equal(retry("0030"), 30);
            assert.equal(retry("0"), 0);
            for (const invalid of ["42\\n", "42 ", "-1", "3.5", "1e2", "9007199254740992", 30, null, {}, "",
              "Mon, 06 Nov 1994 08:50:22 GMT", "2027-01-02T00:00:00Z", "Nov 06 1994 08:50:22 GMT"]) {
              assert.equal(retry(invalid, now), undefined);
            }
            const events = [];
            const operation = () => createValioCall("fetch", "ReadReport", "GET", "/reports?omit=true", d => events.push(d));
            const signal = new AbortController();
            const misleading = Object.assign(new Error("not for telemetry"), { name: "AbortError" });
            const request = operation();
            assert.equal(request.failure(misleading).diagnostic.code, "request_validation_failed");
            request.serializing();
            assert.equal(request.failure(misleading).diagnostic.code, "request_serialization_failed");
            const response = operation();
            response.sending(undefined, signal.signal);
            response.received(200, { "Retry-After": "33" });
            response.validating();
            signal.abort();
            const rejected = response.failure(misleading);
            assert.equal(rejected.diagnostic.stage, "response-validation");
            assert.equal(rejected.diagnostic.status, 200);
            assert.equal(rejected.diagnostic.retryAfterSeconds, 33);
            assert.equal(rejected.cause, misleading);
            assert.equal(rejected.diagnostic.path, "/reports");
            assert.equal(rejected.diagnostic, events.at(-1));
            response.sending();
            const inaccessible = new Proxy({}, { getPrototypeOf() { throw new Error("not for telemetry"); } });
            const transport = response.failure(inaccessible);
            assert.equal(transport.diagnostic.code, "transport_failed");
            assert.equal(transport.diagnostic.attempt, 2);
            assert.equal(transport.diagnostic.retryAfterSeconds, undefined);
            assert.equal(transport.diagnostic.status, undefined);
            assert.equal(transport.cause, inaccessible);
            assert.ok(!JSON.stringify(events).includes("not for telemetry"));
            console.log("Shared retry and rejection policy passed");
            """);

        // Assert
        output.Should().Contain("Shared retry and rejection policy passed");
    }
}
