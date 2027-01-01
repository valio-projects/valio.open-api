using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Verifies Axios stage reporting, safe metadata and compatibility with native retry interceptors.</summary>
[TestFixture]
public sealed class AxiosDiagnosticsRuntimeTests
{
    /// <summary>Ensures the option is explicit and leaves the default client and other transports unchanged.</summary>
    /// <returns>The asynchronous pipeline checks.</returns>
    [Test]
    public async Task Diagnostics_RequireAnExplicitBooleanAndAnAxiosClient()
    {
        var descriptor = new TypeScriptOptionsDescriptor();
        descriptor.ParseOptions(new() { ["axiosDiagnostics"] = JsonSerializer.SerializeToElement("yes") }, out var errors);
        errors.Should().ContainSingle();
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(
            new() { ["axiosDiagnostics"] = JsonSerializer.SerializeToElement(true) }, out errors)!;
        errors.Should().BeEmpty();
        options.AxiosDiagnostics.Should().BeTrue();

        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/response-metadata-3.0.json");
        var fetch = await harness.RunAsync(document, options);
        var axios = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["axios"] });
        foreach (var context in new[] { fetch, axios })
        {
            context.GeneratedFiles.Should().NotContain(file => file.RelativePath == "runtime/axios-diagnostics.ts");
            context.GeneratedFiles.Should().NotContain(file => file.Content.Contains("ValioCall", StringComparison.Ordinal));
        }
    }

    /// <summary>Checks bodyless operations and generated form serialization before Axios receives a request.</summary>
    /// <returns>The asynchronous SDK execution checks.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task AxiosDiagnostics_MarkMultipartSerializationAndBodylessReplies()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["axios"], AxiosDiagnostics = true
        });
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { uploadOptional, ValioCallError } = require(path.join(root, 'index.js'));
            const axios = require('axios');
            const events = [];
            const options = { onValioDiagnostic(event) { events.push(event.code); } };
            const client = axios.create({ adapter: async config => ({ config, status: 204, headers: {} }) });
            (async () => {
              const original = globalThis.FormData;
              const native = new Error('form not available');
              globalThis.FormData = class { constructor() { throw native; } };
              try {
                await assert.rejects(uploadOptional({}, options, undefined, client),
                  error => error instanceof ValioCallError && error.cause === native);
              } finally {
                globalThis.FormData = original;
              }
              assert.equal(await uploadOptional({}, options, undefined, client), undefined);
              assert.deepEqual(events, ['request_serialization_failed', 'request_sent', 'response_received']);
              console.log('multipart diagnostics passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios");
        output.Should().Contain("multipart diagnostics passed");
    }

    /// <summary>Executes real Axios interceptors and transformations against a deterministic local adapter.</summary>
    /// <param name="detailed">Whether to combine structured validation and the native parser hook with call diagnostics.</param>
    /// <returns>The asynchronous SDK compilation and execution checks.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Category("NodeIntegration")]
    public async Task AxiosDiagnostics_PreserveTheCallContractAndNeverReportPayloads(bool detailed)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/query-policy-runtime.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["axios"], ValidationLibrary = "zod4", AxiosDiagnostics = true,
            ThrowOnResponseParseError = true, IncludeResponseHeaders = true,
            DetailedValidation = detailed, EmitResponseParseErrorHook = detailed
        });
        var sources = context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".ts", StringComparison.Ordinal)).ToList();
        sources.Add(new GeneratedFile("diagnostic-consumer.ts", """
            import { queryGraph, ValioCallError, type ValioCallOptions, type ValioCallDiagnostic } from './index';

            const observer: ValioCallOptions = {
              onValioDiagnostic(event: ValioCallDiagnostic) {
                if (event.stage === 'response-json') {
                  const code: 'invalid_json' = event.code;
                  const retryAfterSeconds: number | undefined = event.retryAfterSeconds;
                  // @ts-expect-error a diagnostic never exposes a raw response
                  void event.response;
                }
              }
            };
            void queryGraph({ body: { query: 'x', profile: 'y' } }, observer).catch((error: unknown) => {
              if (error instanceof ValioCallError) {
                const cause: unknown = error.cause;
                // @ts-expect-error success events cannot represent a thrown failure
                if (error.diagnostic.code === 'response_received') throw cause;
              }
            });
            """));
        await GeneratedTypeScriptCompiler.Compile(sources, "Axios call diagnostics", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const detailed = {{JsonSerializer.Serialize(detailed)}};
            const { queryGraph, ValioCallError, ValioResponseParseError, ValioValidationError } = require(path.join(root, 'index.js'));
            const axios = require('axios');
            const secret = 'private-secret-value';
            const ids = {
              requestId: '44d9f524-bf16-42c5-97e2-90e7ce171772',
              responseId: '43a1ad63-516b-4daa-8de0-bc0d61f87acf',
              traceId: '9126fe0afbf99381d415c42b15b3c10d'
            };
            const headers = { 'X-Request-Id': ids.requestId, 'X-Response-ID': ids.responseId, 'X-Trace-Id': ids.traceId };
            const valid = { query: secret, profile: secret };
            const events = [];
            const observer = event => {
              assert.ok(Object.isFrozen(event));
              events.push(event);
              throw new Error('ignored observer exception');
            };
            const invoke = (client, options = {}, body = valid) => {
              events.length = 0;
              return queryGraph({ body }, { onValioDiagnostic: observer, url: '/' + secret,
                headers: { Authorization: 'Bearer ' + secret }, ...options }, undefined, client);
            };
            const reply = (config, status = 200, data = JSON.stringify(valid), extra = {}) => {
              assert.equal('onValioDiagnostic' in config, false);
              assert.equal('onResponseParseError' in config, false);
              return { status, data, config, headers: { 'Content-Type': 'application/json', 'Set-Cookie': secret, ...extra } };
            };
            const client = (...args) => axios.create({ adapter: async config => reply(config, ...args) });
            const checkSafe = (value) => {
              assert.equal(JSON.stringify(value).includes(secret), false);
              for (const event of events) {
                assert.equal(event.operationId, 'queryGraph');
                assert.equal(event.path, '/graph/query');
                assert.equal(event.method, 'POST');
                assert.equal(JSON.stringify(event).includes(secret), false);
              }
            };
            async function rejects(promise, code, cause) {
              let failure;
              await assert.rejects(promise, error => {
                assert.ok(error instanceof ValioCallError);
                assert.equal(error.diagnostic.code, code);
                assert.equal(events.at(-1), error.diagnostic);
                assert.equal(Object.keys(error).includes('cause'), false);
                if (cause) assert.equal(error.cause, cause);
                checkSafe(error);
                failure = error;
                return true;
              });
              return failure;
            }
            (async () => {
              const native = new Error(secret);
              const invalid = await rejects(invoke(client(), {}, { query: secret }), 'request_validation_failed');
              assert.ok(invalid.cause.issues.length);
              assert.equal(events.length, 1);
              await rejects(invoke(client(), { transformRequest() { throw native; } }), 'request_serialization_failed', native);
              assert.equal(events.length, 1);
              const before = client();
              before.interceptors.request.use(() => { throw native; });
              await rejects(invoke(before), 'request_interceptor_failed', native);
              const after = client(200, '{}', headers);
              after.interceptors.response.use(() => { throw native; });
              const post = await rejects(invoke(after), 'response_interceptor_failed', native);
              assert.equal(post.diagnostic.responseId, ids.responseId);
              const invalidHeaders = client();
              invalidHeaders.interceptors.response.use(reply => ({ ...reply,
                headers: new Proxy({}, { ownKeys() { throw native; } }) }));
              await rejects(invoke(invalidHeaders), 'response_processing_failed', native);
              const replacement = axios.create({ adapter: async () => { throw new Error('socket'); } });
              replacement.interceptors.response.use(undefined, () => { throw native; });
              await rejects(invoke(replacement), 'response_interceptor_failed', native);
              for (const [cause, code] of [
                [new axios.AxiosError(secret, 'ERR_NETWORK'), 'transport_failed'],
                [new axios.AxiosError(secret, 'ERR_BAD_RESPONSE'), 'response_receive_failed'],
                [new axios.AxiosError(secret, 'ECONNABORTED'), 'timeout'],
                [new axios.CanceledError(secret), 'cancelled']
              ]) {
                const broken = axios.create({ adapter: async () => { throw cause; } });
                await rejects(invoke(broken), code, cause);
              }
              const malformed = await rejects(invoke(client(200, '{"' + secret, headers)), 'invalid_json');
              assert.equal(malformed.diagnostic.status, 200);
              for (const [key, id] of Object.entries(ids)) assert.equal(malformed.diagnostic[key], id);
              assert.ok(malformed.cause instanceof (detailed ? ValioValidationError : ValioResponseParseError));
              if (!detailed) assert.ok(malformed.cause.cause instanceof SyntaxError);
              for (const [status, wireHeaders, seconds] of [
                [429, { 'rEtRy-AfTeR': '45' }, 45],
                [503, { 'Retry-After': 'Sun, 06 Nov 1994 08:50:22 GMT', Date: 'Sun, 06 Nov 1994 08:49:37 GMT' }, 45],
                [503, { 'Retry-After': 'Sun, 06 Nov 1994 08:49:00 GMT' }, 0],
                [429, { 'Retry-After': secret, Date: secret }, undefined],
                [429, { 'Retry-After': '9007199254740992' }, undefined],
                [503, { 'Retry-After': '-1' }, undefined],
                [503, { 'Retry-After': ['45', '60'] }, undefined],
                [503, { 'Retry-After': 'Sun, 06 Nov 1994 08:49:99 GMT' }, undefined]
              ]) {
                const limited = await rejects(invoke(client(status, '{', wireHeaders)), 'invalid_json');
                assert.equal(limited.diagnostic.status, status);
                assert.equal(limited.diagnostic.retryAfterSeconds, seconds);
                assert.equal(events.find(event => event.code === 'response_received').retryAfterSeconds, seconds);
                assert.equal(events.find(event => event.code === 'http_error').retryAfterSeconds, seconds);
                assert.equal('headers' in limited.diagnostic, false);
              }
              const invalidFailure = await rejects(invoke(client(500, '{}', { 'Retry-After': '60' })), 'response_validation_failed');
              assert.equal(invalidFailure.diagnostic.retryAfterSeconds, 60);
              const rejectedStatus = axios.create({ adapter: async config => {
                throw new axios.AxiosError(secret, 'ERR_BAD_RESPONSE', config, undefined,
                  reply(config, 503, '{', { 'Retry-After': '90' }));
              } });
              const unavailable = await rejects(invoke(rejectedStatus), 'http_error');
              assert.equal(unavailable.diagnostic.status, 503);
              assert.equal(unavailable.diagnostic.retryAfterSeconds, 90);
              rejectedStatus.interceptors.response.use(undefined, error => ({ ...error.response,
                headers: { 'Content-Type': 'application/json', 'Retry-After': '30' } }));
              const recoveredStatus = await rejects(invoke(rejectedStatus), 'invalid_json');
              assert.equal(recoveredStatus.diagnostic.status, 503);
              assert.equal(recoveredStatus.diagnostic.retryAfterSeconds, 30);
              const invalidBody = await rejects(invoke(client(200, JSON.stringify({ ...ids, query: secret }))), 'response_validation_failed');
              for (const [key, id] of Object.entries(ids)) assert.equal(invalidBody.diagnostic[key], id);
              const badIds = await rejects(invoke(client(200, JSON.stringify({ requestId: secret }), {
                'X-Response-Id': secret, 'X-Trace-Id': secret })), 'response_validation_failed');
              assert.equal(badIds.diagnostic.requestId, undefined);
              assert.equal(badIds.diagnostic.traceId, undefined);
              const denied = await invoke(client(500, JSON.stringify({ ...ids, message: secret })));
              assert.equal(denied.status, 500);
              assert.equal(denied.isSuccessful, false);
              assert.equal(denied.body.message, secret);
              assert.equal(events.at(-1).code, 'http_error');
              assert.equal(events.at(-1).responseId, ids.responseId);
              checkSafe(events);
              if (detailed) {
                const handled = await invoke(client(500, '{'), { onResponseParseError: () => 'return-undefined' });
                assert.equal(handled.isFailed, true);
                assert.equal(handled.body, undefined);
                assert.deepEqual(events.map(event => event.code), ['request_sent', 'response_received', 'http_error', 'invalid_json']);
              }
              let attempts = 0;
              const retry = axios.create({ adapter: async config => {
                assert.deepEqual(JSON.parse(config.data), valid);
                if (++attempts === 1) throw new axios.AxiosError(secret, 'ERR_NETWORK', config);
                return reply(config);
              } });
              retry.interceptors.response.use(undefined, error => {
                if (!axios.isAxiosError(error) || attempts > 1) throw error;
                return retry.request(error.config);
              });
              assert.deepEqual((await invoke(retry)).body, valid);
              assert.equal(attempts, 2);
              assert.deepEqual(events.map(event => event.code), ['request_sent', 'request_sent', 'response_received']);
              checkSafe(events);
              let stage = 0;
              const replay = axios.create({ adapter: async config => ++stage === 1
                ? reply(config, 401, '{}', { ...headers, 'Retry-After': '90' })
                : reply(config, 200, '{') });
              replay.interceptors.response.use(response => response.status === 401
                ? replay.request(response.config) : response);
              const replayFailure = await rejects(invoke(replay), 'invalid_json');
              assert.equal(replayFailure.diagnostic.status, 200);
              assert.equal(replayFailure.diagnostic.responseId, undefined);
              assert.equal(replayFailure.diagnostic.retryAfterSeconds, undefined);
              console.log('Axios diagnostics passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios", "zod4");
        output.Should().Contain("Axios diagnostics passed");
    }
}
