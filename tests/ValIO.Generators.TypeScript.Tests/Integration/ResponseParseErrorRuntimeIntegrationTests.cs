using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the generated response parse contract through real Axios and native Fetch responses.</summary>
[TestFixture]
[Category("NodeIntegration")]
public sealed class ResponseParseErrorRuntimeIntegrationTests
{
    /// <summary>Exercises malformed typed success and failure bodies and the adjacent non-parse response cases.</summary>
    /// <remarks>The callback runs once with the native exchange and can override the default outcome in either direction.</remarks>
    /// <param name="transport">The native request client exposed by the generated module.</param>
    /// <param name="exactJsonNumbers">Whether the runtime uses lossless JSON decoding.</param>
    /// <param name="throwOnResponseParseError">Whether a malformed documented HTTP error rejects the operation.</param>
    /// <param name="emitResponseParseErrorHook">Whether the generated operation observes the parse failure through its options.</param>
    /// <param name="includeResponseHeaders">Whether successful and failed results expose headers apart from the parse error.</param>
    /// <returns>The asynchronous compilation and generated runtime assertions.</returns>
    [TestCase("axios", false, true, true, true)]
    [TestCase("axios", true, true, true, true)]
    [TestCase("fetch", false, true, true, true)]
    [TestCase("fetch", true, true, true, true)]
    [TestCase("nextjs", false, true, true, true)]
    [TestCase("nextjs", true, true, true, true)]
    [TestCase("axios", true, false, true, true)]
    [TestCase("fetch", false, true, false, true)]
    [TestCase("nextjs", false, false, false, true)]
    [TestCase("axios", true, true, true, false)]
    public async Task ResponseParseFailure_ReportsPhaseAndStatusWithoutReplacingTheOriginalFailure(
        string transport, bool exactJsonNumbers, bool throwOnResponseParseError, bool emitResponseParseErrorHook,
        bool includeResponseHeaders)
    {
        // Arrange
        const string expectedOutput = "response parse error contract passed";
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/response-metadata-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [transport],
            ExactJsonNumbers = exactJsonNumbers,
            IncludeResponseHeaders = includeResponseHeaders,
            ValidationLibrary = "zod4",
            ThrowOnResponseParseError = throwOnResponseParseError,
            EmitResponseParseErrorHook = emitResponseParseErrorHook,
        });

        // Act
        var sources = context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".ts", StringComparison.Ordinal)).ToList();
        var consumer = emitResponseParseErrorHook
            ? $$"""
                import { readReport } from './api/readReport/readReport.{{transport}}';

                void readReport({
                  onResponseParseError({ error, transport, method, url, request, response }) {
                    const phase: 'json' | 'schema' = error.phase;
                    const status: number = response.status;
                    const nativeTransport: 'axios' | 'fetch' | 'nextjs' = transport;
                    if (status === 403 && phase === 'schema' && method === 'GET' && url && request.headers && nativeTransport)
                      return 'return-undefined';
                    return 'throw';
                  }
                });
                // @ts-expect-error The callback decision must match the generated policy vocabulary.
                void readReport({ onResponseParseError: () => 'ignore' });
                """
            : $$"""
                import { readReport } from './api/readReport/readReport.{{transport}}';

                void readReport();
                // @ts-expect-error The disabled profile uses the native request options type.
                void readReport({ onResponseParseError: () => 'throw' });
                """;
        sources.Add(new GeneratedFile("response-parse-error-consumer.ts", consumer));
        await GeneratedTypeScriptCompiler.Compile(sources, $"response parse errors with {transport}", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const transport = {{JsonSerializer.Serialize(transport)}};
            const throwOnResponseParseError = {{JsonSerializer.Serialize(throwOnResponseParseError)}};
            const emitResponseParseErrorHook = {{JsonSerializer.Serialize(emitResponseParseErrorHook)}};
            const includeResponseHeaders = {{JsonSerializer.Serialize(includeResponseHeaders)}};
            const { readReport } = require(path.join(root, 'api', 'readReport', 'readReport.' + transport + '.js'));
            const requestId = 'cee0874e-62f9-4ad3-9c64-560aa84f1df1';
            const traceId = 'e4e6590a6806d7bcfaf4c853421f21da';
            const responseId = '16b923c6-3197-435a-847c-38e519a93040';
            const clientFailure = new Error('test callback failed');
            const seen = [];
            const json = 'application/json';
            const problemJson = 'application/problem+json';
            const successStatus = 200;
            const failureStatus = 403;
            const gatewayStatus = 503;
            const noContentStatus = 204;
            const malformed = '{"issueCode":';
            const route = '/reports';
            const method = 'GET';
            const fixtureHeader = 'x-valio-fixture';
            const fixtureHeaderValue = 'read-report';
            let received;

            const reply = (status, data, headers) => transport === 'axios'
              ? require('axios').create({ adapter: async config => (received = { config, status, data, headers }) })
              : async () => (received = new Response(data ?? null, { status, headers }));
            const read = (status, body, mediaType, { called = true, interrupt = false, decision, extraHeaders } = {}) => {
              const headers = { 'X-Request-ID': requestId, 'X-Response-ID': responseId, 'X-Trace-ID': traceId, ...extraHeaders };
              if (mediaType !== undefined) headers['Content-Type'] = mediaType;
              const options = { headers: { [fixtureHeader]: fixtureHeaderValue } };
              if (called) options.onResponseParseError = context => {
                  seen.push(context);
                  if (interrupt) throw clientFailure;
                  return decision;
              };
              return readReport(options, undefined, reply(status, body, headers));
            };
            const verifyError = (error, status, phase, contentType) => {
              assert.ok(error instanceof Error);
              assert.equal(error.name, 'ValioResponseParseError');
              assert.equal(error.operationId, 'readReport');
              assert.equal(error.status, status);
              assert.equal(error.phase, phase);
              assert.equal(error.contentType, contentType);
              assert.equal(error.requestId, requestId);
              assert.equal(error.traceId, traceId);
              assert.equal(error.responseId, responseId);
              assert.equal(typeof error.cause.message, 'string');
              if (phase === 'schema') assert.ok(Array.isArray(error.cause.issues));
              assert.notEqual(error.cause, clientFailure);
              assert.notEqual(error, clientFailure);
            };
            const verifyContext = (context, status, phase, contentType) => {
              verifyError(context.error, status, phase, contentType);
              assert.equal(context.transport, transport);
              assert.equal(context.method.toUpperCase(), method);
              assert.equal(new URL(context.url, 'https://valio.fixture.invalid').pathname, route);
              assert.equal(context.response, received);
              assert.equal(context.response.status, status);
              assert.equal(new Headers(context.request.headers).get(fixtureHeader), fixtureHeaderValue);
              assert.equal(Object.hasOwn(context.request, 'onResponseParseError'), false);
              if (transport !== 'axios') assert.ok(context.response instanceof Response);
            };
            const verifyHeaders = result => {
              if (!includeResponseHeaders) {
                assert.equal(result.headers, undefined);
                return;
              }
              assert.equal(result.headers['x-request-id'], requestId);
              assert.equal(result.headers['x-trace-id'], traceId);
              assert.equal(result.headers['x-response-id'], responseId);
            };
            const verifyUndefinedBody = (result, status) => {
              assert.equal(result.isSuccessful, false);
              assert.equal(result.isFailed, true);
              assert.equal(result.status, status);
              assert.equal(result.body, undefined);
              verifyHeaders(result);
            };

            (async () => {
              for (const [status, data, contentType, phase] of [
                [successStatus, '', json, 'json'],
                [successStatus, malformed, json, 'json'],
                [successStatus, '{"wrong":"shape"}', json, 'schema'],
                [failureStatus, malformed, problemJson, 'json'],
                [failureStatus, '{"issueCode":42}', problemJson, 'schema'],
              ]) {
                seen.length = 0;
                let rejected;
                if (throwOnResponseParseError || status === successStatus) {
                  await assert.rejects(read(status, data, contentType, { interrupt: true }), error => {
                    rejected = error;
                    return error !== clientFailure;
                  });
                } else {
                  verifyUndefinedBody(await read(status, data, contentType, { interrupt: true }), status);
                }
                assert.equal(seen.length, emitResponseParseErrorHook ? 1 : 0);
                if (emitResponseParseErrorHook) verifyContext(seen[0], status, phase, contentType);
                if (throwOnResponseParseError) verifyError(rejected, status, phase, contentType);
                if (emitResponseParseErrorHook && throwOnResponseParseError) assert.equal(rejected, seen[0].error);
              }

              if (emitResponseParseErrorHook) {
                for (const [status, contentType] of [[successStatus, json], [failureStatus, problemJson]]) {
                  seen.length = 0;
                  const handled = await read(status, malformed, contentType, { decision: 'return-undefined' });
                  verifyUndefinedBody(handled, status);
                  assert.equal(seen.length, 1);
                  verifyContext(seen[0], status, 'json', contentType);

                  seen.length = 0;
                  await assert.rejects(read(status, malformed, contentType, { decision: 'throw' }), error => {
                    assert.equal(seen.length, 1);
                    verifyContext(seen[0], status, 'json', contentType);
                    return error === seen[0].error;
                  });
                }
              }

              seen.length = 0;
              if (throwOnResponseParseError) {
                await assert.rejects(read(failureStatus, malformed, problemJson, { called: false }), error => {
                  verifyError(error, failureStatus, 'json', problemJson);
                  return true;
                });
              }
              assert.deepEqual(seen, []);

              const payload = { issueCode: 'denied' };
              const typed = await read(failureStatus, JSON.stringify(payload), problemJson);
              assert.equal(typed.status, failureStatus);
              assert.equal(typed.isFailed, true);
              assert.deepEqual(typed.body, payload);
              const ok = await read(successStatus, '"ready"', json);
              assert.equal(ok.status, successStatus);
              assert.equal(ok.body, 'ready');
              assert.equal((await read(successStatus, '', 'text/plain')).body, '');

              const unparsed = [[noContentStatus, undefined, undefined, undefined]];
              if (includeResponseHeaders) unparsed.push(
                [failureStatus, undefined, problemJson, undefined],
                [failureStatus, '', problemJson, { 'Content-Length': '0' }],
                [gatewayStatus, '<p>Unavailable</p>', 'text/html', undefined],
              );
              for (const [status, data, contentType, extraHeaders] of unparsed) {
                const result = await read(status, data, contentType, { extraHeaders });
                assert.equal(result.status, status);
                assert.equal(result.isFailed, status >= 400);
                assert.equal(result.body, undefined);
                verifyHeaders(result);
              }
              assert.deepEqual(seen, []);

              if (throwOnResponseParseError || emitResponseParseErrorHook) {
                const noIds = reply(failureStatus, malformed, { 'Content-Type': problemJson });
                await assert.rejects(readReport({ onResponseParseError: () => 'throw' }, undefined, noIds), error => {
                  assert.equal(error.name, 'ValioResponseParseError');
                  assert.equal(error.status, failureStatus);
                  assert.equal(error.phase, 'json');
                  assert.equal(error.requestId, undefined);
                  assert.equal(error.traceId, undefined);
                  assert.equal(error.responseId, undefined);
                  return true;
                });
              }

              const networkFailure = new TypeError('Fixture transport was interrupted');
              const unavailableClient = transport === 'axios'
                ? require('axios').create({ adapter: async () => { throw networkFailure; } })
                : async () => { throw networkFailure; };
              await assert.rejects(readReport({ onResponseParseError: context => seen.push(context) }, undefined, unavailableClient),
                error => error === networkFailure);
              assert.deepEqual(seen, []);

              console.log({{JsonSerializer.Serialize(expectedOutput)}});
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4", "lossless-json");

        // Assert
        output.Should().Contain(expectedOutput);
    }
}
