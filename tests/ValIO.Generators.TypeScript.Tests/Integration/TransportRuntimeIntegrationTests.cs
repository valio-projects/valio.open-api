using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Tests.Fixtures;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Executes generated request serialization against native FormData, Blob, and Headers values.</summary>
[TestFixture]
[Category("NodeIntegration")]
public sealed class TransportRuntimeIntegrationTests
{
    /// <summary>Exercises Next.js bodyless response decoding alongside a JSON receipt with the same status.</summary>
    /// <param name="exactJsonNumbers">Whether to use the lossless JSON decoder.</param>
    /// <returns>The asynchronous generated-code runtime check.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task NextJs_RespectsDeclaredBodylessStatusesAndDecodesJsonAccepted(bool exactJsonNumbers)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync(AcceptedResponsesDocument);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["nextjs"],
            ExactJsonNumbers = exactJsonNumbers,
            ValidationLibrary = "zod4",
        });

        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { submit } = require(path.join(root, 'api', 'submit', 'submit.nextjs.js'));
            const { submitWithReceipt } = require(path.join(root, 'api', 'submitWithReceipt', 'submitWithReceipt.nextjs.js'));
            (async () => {
              for (const status of [202, 204, 205, 304]) {
                const result = await submit(undefined, undefined, async () => new Response(null, { status }));
                assert.equal(result.status, status);
                assert.equal(result.body, undefined);
                assert.equal(result.isSuccessful, status < 300);
              }
              const error = await submit(undefined, undefined,
                async () => Response.json({ message: 'invalid' }, { status: 400 }));
              assert.deepEqual(error.body, { message: 'invalid' });
              assert.equal(error.isSuccessful, false);
              const receipt = await submitWithReceipt(undefined, undefined,
                async () => Response.json({ receipt: 'accepted' }, { status: 202 }));
              assert.equal(receipt.status, 202);
              assert.equal(receipt.isSuccessful, true);
              assert.deepEqual(receipt.body, { receipt: 'accepted' });
              console.log('next response decoding passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4", "lossless-json");

        output.Should().Contain("next response decoding passed");
    }

    /// <summary>Describes bodyless follow-up responses and a separate JSON acceptance receipt.</summary>
    private const string AcceptedResponsesDocument = "Transport/accepted-responses-3.1.json";

    /// <summary>Retains the status and headers of failures with documented JSON, fallback HTML, or no body.</summary>
    /// <remarks>Empty bodies and schema-incompatible failures retain their response metadata.</remarks>
    /// <param name="transport">The generated client transport that reads a native Fetch response.</param>
    /// <param name="exactJsonNumbers">Whether the documented JSON contract is decoded losslessly.</param>
    /// <returns>The generated client assertions against the received HTTP response and headers.</returns>
    [TestCase("fetch", false)]
    [TestCase("fetch", true)]
    [TestCase("nextjs", false)]
    [TestCase("nextjs", true)]
    public async Task FetchFailures_PreserveStatusHeadersAndAvailableBody(string transport, bool exactJsonNumbers)
    {
        // Arrange
        const string expectedOutput = "failure response variants passed";
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/response-metadata-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [transport],
            IncludeResponseHeaders = true,
            ExactJsonNumbers = exactJsonNumbers,
            ValidationLibrary = "zod4",
        });

        // Act
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const transport = {{JsonSerializer.Serialize(transport)}};
            const { readReport } = require(path.join(root, 'api', 'readReport', 'readReport.' + transport + '.js'));
            (async () => {
              const requestId = 'report-42';
              const traceId = 'abcdef';
              const unauthorizedStatus = 401;
              const unavailableStatus = 503;
              const deniedStatus = 403;
              const timeoutStatus = 504;
              const html = '<p>Unavailable</p>';
              const timeoutBody = { title: 'Gateway timeout' };
              const read = (status, data, mediaType, extraHeaders) => readReport(undefined, undefined, async () =>
                new Response(data, {
                  status, headers: { ...extraHeaders, 'Content-Type': mediaType, 'X-Request-ID': requestId, 'X-Trace-ID': traceId }
                }));
              const unavailable = await read(unavailableStatus, html, 'text/html');
              assert.equal(unavailable.isFailed, true);
              assert.equal(unavailable.status, unavailableStatus);
              assert.equal(unavailable.body, undefined);
              assert.equal(unavailable.headers['x-request-id'], requestId);
              assert.equal(unavailable.headers['x-trace-id'], traceId);
              let discarded = false;
              const unsolicitedHtml = new ReadableStream({ cancel() { discarded = true; } });
              assert.equal((await read(unavailableStatus, unsolicitedHtml, 'text/html')).body, undefined);
              assert.equal(discarded, true);

              const unauthorized = await read(unauthorizedStatus, null, 'application/problem+json');
              assert.equal(unauthorized.isFailed, true);
              assert.equal(unauthorized.status, unauthorizedStatus);
              assert.equal(unauthorized.body, undefined);
              assert.equal(unauthorized.headers['x-request-id'], requestId);

              const denied = await read(deniedStatus, null, 'application/problem+json');
              assert.equal(denied.isFailed, true);
              assert.equal(denied.status, deniedStatus);
              assert.equal(denied.body, undefined);
              assert.equal(denied.headers['x-request-id'], requestId);
              assert.equal(denied.headers['x-trace-id'], traceId);
              const emptyStream = await read(deniedStatus, '', 'application/problem+json', { 'Content-Length': '0' });
              assert.equal(emptyStream.status, deniedStatus);
              assert.equal(emptyStream.body, undefined);
              assert.equal(emptyStream.headers['x-trace-id'], traceId);

              const typedProblem = { issueCode: 'denied' };
              const typedDenial = await read(deniedStatus, JSON.stringify(typedProblem), 'application/problem+json');
              assert.equal(typedDenial.status, deniedStatus);
              assert.deepEqual(typedDenial.body, typedProblem);
              const invalidDenial = await read(deniedStatus, '{"issueCode":42}', 'application/problem+json');
              assert.equal(invalidDenial.isFailed, true);
              assert.equal(invalidDenial.status, deniedStatus);
              assert.equal(invalidDenial.body, undefined);
              assert.equal(invalidDenial.headers['x-request-id'], requestId);
              assert.equal(invalidDenial.headers['x-trace-id'], traceId);
              const foreignJson = await read(deniedStatus, JSON.stringify(typedProblem), 'application/json');
              assert.equal(foreignJson.status, deniedStatus);
              assert.equal(foreignJson.body, undefined);
              assert.equal(foreignJson.headers['x-request-id'], requestId);
              await assert.rejects(read(200, '{"answer":"wrong shape"}', 'application/json'));
              await assert.rejects(read(200, html, 'text/html'), /HTTP 200 unexpected Content-Type/);

              const problem = await read(timeoutStatus, JSON.stringify(timeoutBody), 'Application/Problem+JSON; charset=utf-8');
              assert.equal(problem.isFailed, true);
              assert.equal(problem.status, timeoutStatus);
              assert.deepEqual(problem.body, timeoutBody);
              assert.equal(problem.headers['x-request-id'], requestId);
              assert.equal(problem.headers['x-trace-id'], traceId);

              const brokenBody = (status, error, signal) => readReport(undefined, signal, async () => {
                const body = new ReadableStream({ start(controller) { controller.error(error); } });
                return new Response(body, {
                  status, headers: { 'Content-Type': status === 200 ? 'application/json' : 'application/problem+json',
                    'X-Request-ID': requestId, 'X-Trace-ID': traceId }
                });
              });
              const interrupted = new TypeError('Fixture response stream was interrupted');
              for (const status of [unavailableStatus, timeoutStatus]) {
                const failure = await brokenBody(status, interrupted);
                assert.equal(failure.isFailed, true);
                assert.equal(failure.status, status);
                assert.equal(failure.body, undefined);
                assert.equal(failure.headers['x-request-id'], requestId);
                assert.equal(failure.headers['x-trace-id'], traceId);
              }
              await assert.rejects(brokenBody(200, interrupted), error => error === interrupted);
              const cancelled = new AbortController();
              const reason = new Error('Fixture caller cancelled');
              cancelled.abort(reason);
              await assert.rejects(brokenBody(timeoutStatus, reason, cancelled.signal), error => error === reason);
              const abort = new DOMException('Fixture Fetch cancelled', 'AbortError');
              await assert.rejects(brokenBody(timeoutStatus, abort), error => error === abort);
              console.log({{JsonSerializer.Serialize(expectedOutput)}});
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4", "lossless-json");

        // Assert
        output.Should().Contain(expectedOutput);
    }

    /// <summary>Reads bytes from the generated Fetch download while preserving the other HTTP response readers.</summary>
    /// <remarks>Full and partial downloads return validated Blob values with their MIME types. A documented rejection remains JSON, and a bodyless response skips decoding.</remarks>
    /// <param name="exactJsonNumbers">Whether to decode JSON responses with the lossless JSON codec.</param>
    /// <returns>The generated client's assertions against native Fetch responses.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FetchDownload_ReadsBinarySuccessWithoutChangingJsonOrNoContent(bool exactJsonNumbers)
    {
        // Arrange
        const string expectedOutput = "Fetch binary response passed";
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("CoreIR/csharp-binary-response-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"],
            IncludeResponseHeaders = true,
            ExactJsonNumbers = exactJsonNumbers,
            ValidationLibrary = "zod4",
        });

        // Act
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { ReadDocument } = require(path.join(root, 'api', 'readDocument', 'readDocument.fetch.js'));
            const read = response => ReadDocument({}, undefined, undefined, async () => response);
            (async () => {
              for (const [status, mediaType] of [[200, 'application/pdf'], [206, 'application/octet-stream']]) {
                const bytes = new Uint8Array([0, 255, 1, 128]);
                const result = await read(new Response(bytes, { status, headers: { 'Content-Type': mediaType } }));
                assert.equal(result.status, status);
                assert.equal(result.isSuccessful, true);
                assert(result.body instanceof Blob);
                assert.equal(result.body.type, mediaType);
                assert.deepEqual(new Uint8Array(await result.body.arrayBuffer()), bytes);
                assert.equal(result.headers['content-type'], mediaType);
              }

              const problem = { title: 'Document missing' };
              const missing = await read(new Response(JSON.stringify(problem), {
                status: 404, headers: { 'Content-Type': 'application/problem+json' }
              }));
              assert.equal(missing.status, 404);
              assert.equal(missing.isFailed, true);
              assert.deepEqual(missing.body, problem);

              const empty = await read(new Response(null, { status: 204 }));
              assert.equal(empty.status, 204);
              assert.equal(empty.body, undefined);
              console.log({{JsonSerializer.Serialize(expectedOutput)}});
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4", "lossless-json");

        // Assert
        output.Should().Contain(expectedOutput);
    }

    /// <summary>Uses repeated keys for default and explicit explode, and comma delimiters for explode disabled.</summary>
    /// <remarks>Empty, absent, and null arrays emit no query parameter. The Axios case also retains deep-object and escaped string values.</remarks>
    /// <param name="transport">The generated Fetch, Next.js, or Axios URL serializer.</param>
    /// <param name="exactJsonNumbers">The precise Axios case also preserves both int64 values beyond JavaScript's safe integer range.</param>
    /// <returns>The generated client compilation and assertions against the transmitted URL.</returns>
    [TestCase("fetch", false)]
    [TestCase("nextjs", false)]
    [TestCase("axios", false)]
    [TestCase("axios", true)]
    public async Task QueryArrays_UseOpenApiFormDefaultsAndRespectExplodeOverride(string transport, bool exactJsonNumbers)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync(QueryArrayDocument);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [transport],
            ExactJsonNumbers = exactJsonNumbers,
            ValidationLibrary = "zod4",
            NextJs = new TypeScriptNextJsOptions { GenerateRevalidateHelpers = false },
        });
        var sources = context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".ts", StringComparison.Ordinal)).ToArray();
        await GeneratedTypeScriptCompiler.Compile(sources, $"query arrays with {transport}");

        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const transport = {{JsonSerializer.Serialize(transport)}};
            const exact = {{JsonSerializer.Serialize(exactJsonNumbers)}};
            const { list } = require(path.join(root, 'api', 'list', 'list.' + transport + '.js'));
            let requestUrl;
            const axios = require('axios');
            const client = transport === 'axios'
              ? axios.create({ adapter: async config => {
                  requestUrl = axios.getUri(config);
                  return { config, status: 204, data: undefined, headers: {} };
                } })
              : async url => {
                  requestUrl = url;
                  return new Response(null, { status: 204 });
                };
            (async () => {
              const precise = exact ? ['9007199254740993', '9007199254740995']
                .map(value => new (require('lossless-json').LosslessNumber)(value)) : undefined;
              const filter = transport === 'axios' ? { term: 'kept' } : undefined;
              await list({ ids: ['a,b', 'space + π'], explicit: [0, 2], csv: [1, 3], precise, preciseCsv: precise, filter }, undefined, undefined, client);
              assert.equal(requestUrl.split('&filter')[0], '/items?ids=a%2Cb&ids=space+%2B+%CF%80&explicit=0&explicit=2&csv=1%2C3'
                + (exact ? '&precise=9007199254740993&precise=9007199254740995&preciseCsv=9007199254740993%2C9007199254740995' : ''));
              if (filter) assert.equal(new URL(requestUrl, 'https://fixture.invalid').searchParams.get('filter[term]'), 'kept');
              await list({ ids: [], explicit: null }, undefined, undefined, client);
              assert.equal(requestUrl, '/items');
              await list({}, undefined, undefined, client);
              assert.equal(requestUrl, '/items');
              console.log('query array serialization passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "lossless-json");

        output.Should().Contain("query array serialization passed");
    }

    /// <summary>Describes omitted, explicit, and overridden OpenAPI form array serialization settings.</summary>
    private const string QueryArrayDocument = "Transport/query-arrays-3.1.json";

    /// <summary>Verifies actual wire field values and omitted bodies through each generated transport boundary.</summary>
    /// <param name="transport">The generated HTTP client transport.</param>
    /// <returns>The asynchronous generated-code runtime check.</returns>
    [TestCase("fetch")]
    [TestCase("axios")]
    [TestCase("ky")]
    [TestCase("got")]
    [TestCase("ofetch")]
    [TestCase("undici")]
    [TestCase("nextjs")]
    [TestCase("solid")]
    [TestCase("angular-rxjs")]
    [TestCase("angular-promise")]
    public async Task GeneratedRequests_PreserveMultipartHeadersAndNoContentSemantics(string transport)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [transport],
            ValidationLibrary = transport == "angular-promise" ? "zod4" : null,
        });
        var captionName = context.IrDocument.Models.SelectMany(model => model.Properties)
            .First(property => property.OriginalName == "Title.Text").Name;
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const transport = {{JsonSerializer.Serialize(transport)}};
            const Module = require('node:module');
            const originalLoad = Module._load;
            let captured;
            const unexpectedJson = async () => { throw new Error('A bodyless response was decoded as JSON'); };
            const response = () => ({ ok: true, status: 204, statusCode: 204, data: undefined, _data: undefined,
                                      json: unexpectedJson, body: { json: unexpectedJson } });
            async function send(url, options) { captured = options; return response(); }
            const axios = { request: async options => { captured = { ...options, body: options.data }; return response(); } };
            const ky = Object.assign(send, { get: send, post: send, put: send, patch: send, delete: send, head: send });
            class HttpFields {
              constructor(values = {}) { this.values = { ...values }; }
              set(name, value) { return new HttpFields({ ...this.values, [name]: value }); }
            }
            Module._load = function(name, parent, isMain) {
              if (name === 'axios') return { __esModule: true, default: axios };
              if (name === 'ky') return { __esModule: true, default: ky };
              if (name === 'got') return { __esModule: true, default: send };
              if (name === 'ofetch') return { $fetch: { raw: send } };
              if (name === 'undici') return { request: send };
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return { HttpParams: HttpFields, HttpHeaders: HttpFields };
              return originalLoad.call(this, name, parent, isMain);
            };
            globalThis.fetch = send;
            function endpoint(name) {
              if (transport === 'angular-promise') {
                const { UploadsPromiseService } = require(path.join(root, 'api', 'uploadsPromiseService.service.js'));
                const { of } = require('rxjs');
                const http = { post: (url, body, options = {}) => {
                  captured = { ...options, body };
                  return of(options.observe === 'response' ? { status: 204, body: null } : null);
                } };
                const service = new UploadsPromiseService(http);
                return service[name].bind(service);
              }
              if (transport === 'angular-rxjs') {
                const { UploadsService } = require(path.join(root, 'api', 'uploadsService.service.js'));
                const http = { post: async (url, body, options = {}) => { captured = { ...options, body }; } };
                const service = new UploadsService(http);
                return service[name].bind(service);
              }
              return require(path.join(root, 'api', name, name + '.' + transport + '.js'))[name];
            }
            function headers() {
              return new Headers(captured.headers instanceof HttpFields ? captured.headers.values : captured.headers);
            }
            (async () => {
              const form = { file: new File(['picture'], 'photo.bin'), metadata: { published: true }, tags: ['one', null, 'two'],
                             bytes: new Uint8Array([0, 255]), [{{JsonSerializer.Serialize(captionName)}}]: 'wire caption' };
              const mergeHeaders = ['fetch', 'axios', 'nextjs'].includes(transport);
              await endpoint('upload')({ form, headers: { X_Request_ID: 'request-42' } },
                mergeHeaders ? { headers: { 'X-Extra': 'extra' } } : undefined);
              assert(captured.body instanceof FormData, transport + ' did not send FormData');
              assert.equal(headers().get('X-Request-ID'), 'request-42');
              if (mergeHeaders) assert.equal(headers().get('X-Extra'), 'extra');
              assert.equal(headers().has('X-Trace-ID'), false);
              assert.equal(headers().has('Content-Type'), false, 'multipart boundary must be generated by the transport');
              assert.equal(await captured.body.get('file').text(), 'picture');
              assert.equal(captured.body.get('Title.Text'), 'wire caption');
              assert.equal(captured.body.get('metadata'), JSON.stringify(form.metadata));
              assert.deepEqual(captured.body.getAll('tags'), ['one', 'two']);
              assert.deepEqual(Array.from(new Uint8Array(await captured.body.get('bytes').arrayBuffer())), [0, 255]);

              await endpoint('uploadOptional')({});
              assert.equal(captured.body, undefined, transport + ' serialized an absent optional body');

              await endpoint('encoded')({ form: { [{{JsonSerializer.Serialize(captionName)}}]: 'space & + Unicode: π', count: 0, active: false, tags: ['one', 'two'] } });
              assert.equal(typeof captured.body, 'string', transport + ' did not send URL-encoded text');
              const encoded = new URLSearchParams(captured.body);
              assert.equal(encoded.get('Title.Text'), 'space & + Unicode: π');
              assert.equal(encoded.get('count'), '0');
              assert.equal(encoded.get('active'), 'false');
              assert.deepEqual(encoded.getAll('tags'), ['one', 'two']);
              assert.equal(headers().get('Content-Type'), 'application/x-www-form-urlencoded');

              if (transport !== 'angular-rxjs') {
                const result = await endpoint('mixed')({ body: 'input' });
                assert.deepEqual(result, { status: 204, body: undefined, isSuccessful: true, isFailed: false });
                if (transport === 'nextjs' || transport === 'undici')
                  assert.equal(headers().get('Content-Type'), 'application/json');
                if (transport === 'angular-promise')
                  await assert.rejects(async () => endpoint('mixed')({ body: 42 }), 'Promise requests must validate before dispatch');
                if (transport === 'nextjs') {
                  await endpoint('mixed')({ body: 'input' }, { headers: new Headers([['content-type', 'application/custom'], ['x-extra', 'extra']]) });
                  assert.equal(headers().get('Content-Type'), 'application/custom');
                  assert.equal(headers().get('X-Extra'), 'extra');
                  await endpoint('mixed')({ body: 'input' }, { headers: [['x-tuple', 'tuple']] });
                  assert.equal(headers().get('X-Tuple'), 'tuple');
                  assert.equal(headers().get('Content-Type'), 'application/json');
                }
              }
              console.log('transport runtime passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);

        output.Should().Contain("transport runtime passed");
    }

    /// <summary>Returns undefined for a bodyless 204, reports 401 and 500 as HTTP failures, and forwards caller cancellation.</summary>
    /// <param name="transport">The Fetch or Next.js client issuing the bodyless mutation.</param>
    /// <param name="exactJsonNumbers">Whether Fetch uses the lossless response decoder for otherwise typed bodies.</param>
    /// <returns>The generated client's HTTP status and abort assertions.</returns>
    [TestCase("nextjs", false)]
    [TestCase("fetch", false)]
    [TestCase("fetch", true)]
    public async Task VoidMutation_ResolvesForNoContentAndRejectsHttpFailure(string transport, bool exactJsonNumbers)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [transport],
            ExactJsonNumbers = exactJsonNumbers,
            ValidationLibrary = "zod4",
        });
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const endpoint = 'uploadOptional.' + {{JsonSerializer.Serialize(transport)}} + '.js';
            const { uploadOptional } = require(path.join(root, 'api', 'uploadOptional', endpoint));
            const controller = new AbortController();
            (async () => {
              const status = code => async (url, options) => {
                assert.equal(options.signal, controller.signal);
                return new Response(null, { status: code });
              };
              assert.equal(await uploadOptional({}, undefined, controller.signal, status(204)), undefined);
              await assert.rejects(uploadOptional({}, undefined, controller.signal, status(401)), /HTTP 401/);
              await assert.rejects(uploadOptional({}, undefined, controller.signal, status(500)), /HTTP 500/);

              controller.abort();
              const abortedFetch = async (url, options) => options.signal.throwIfAborted();
              await assert.rejects(uploadOptional({}, undefined, controller.signal, abortedFetch), { name: 'AbortError' });
              console.log('void response runtime passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "lossless-json");

        output.Should().Contain("void response runtime passed");
    }

    /// <summary>Checks that header exposure preserves a typed 202 result and a typed 404 result.</summary>
    /// <remarks>An invalid 404 body preserves its status and diagnostic headers with an undefined body.</remarks>
    /// <param name="transport">The generated transport whose response headers are exposed.</param>
    /// <returns>The asynchronous generated-code runtime check.</returns>
    [TestCase("axios")]
    [TestCase("fetch")]
    [TestCase("nextjs")]
    public async Task TypedResponse_ExposesLocationAndPreservesDocumentedFailures(string transport)
    {
        // Arrange
        const string expectedOutput = "typed response headers runtime passed";
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var rawOptions = new Dictionary<string, JsonElement>
        {
            ["transports"] = JsonSerializer.SerializeToElement(new[] { transport }),
            ["includeResponseHeaders"] = JsonSerializer.SerializeToElement(true),
            ["validation"] = JsonSerializer.SerializeToElement("zod4"),
        };
        var configured = (TypeScriptGenerationOptions)new TypeScriptOptionsDescriptor().ParseOptions(rawOptions, out var errors)!;

        // Act
        var context = await harness.RunAsync(document, configured);
        var results = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("mixed.results.ts", StringComparison.Ordinal));
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const transport = {{JsonSerializer.Serialize(transport)}};
            const { mixed } = require(path.join(root, 'api', 'mixed', 'mixed.' + transport + '.js'));
            const axios = transport === 'axios' ? require('axios') : undefined;
            const requestId = 'request-42';
            const failureHeaders = { 'Content-Type': 'application/json', 'X-Request-ID': requestId };
            const headers = { ...failureHeaders, Location: '/jobs/42' };
            const client = (status, body, headers) => transport !== 'axios'
              ? async () => Response.json(body, { status, headers })
              : axios.create({ adapter: async config => {
                  assert.equal(config.validateStatus(status), true);
                  return { status, data: body, headers, config };
                } });

            (async () => {
              const accepted = await mixed({ body: 'input' }, undefined, undefined, client(202, 'job-42', headers));
              assert.equal(accepted.status, 202);
              assert.equal(accepted.body, 'job-42');
              assert.equal(accepted.isSuccessful, true);
              assert.equal(accepted.headers.location, '/jobs/42');
              assert.equal(accepted.headers['x-request-id'], requestId);
              assert.equal(accepted.headers['Location'], undefined);

              const missingStatus = 404;
              const missing = await mixed({ body: 'input' }, undefined, undefined, client(missingStatus, { reason: 'missing' }, failureHeaders));
              assert.equal(missing.status, missingStatus);
              assert.equal(missing.isFailed, true);
              assert.deepEqual(missing.body, { reason: 'missing' });
              assert.equal(missing.headers.location, undefined);

              const invalid = await mixed({ body: 'input' }, undefined, undefined, client(missingStatus, { reason: 42 }, failureHeaders));
              assert.equal(invalid.status, missingStatus);
              assert.equal(invalid.isFailed, true);
              assert.equal(invalid.body, undefined);
              assert.equal(invalid.headers['x-request-id'], requestId);
              console.log({{JsonSerializer.Serialize(expectedOutput)}});
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);

        // Assert
        errors.Should().BeEmpty();
        results.Content.Should().Contain("headers?: Readonly<Record<string, string | undefined>>");
        output.Should().Contain(expectedOutput);
    }

    /// <summary>Chooses the schema for the received status and media type and preserves headers on typed and bodyless responses.</summary>
    /// <remarks>
    /// A 400 can carry a JSON integer, plain text, or a typed problem. Media matching accepts case and charset variation.
    /// Opted-in transports retain HTTP metadata for a failure with unrecognized media or an invalid schema.
    /// </remarks>
    /// <param name="transport">The generated Axios, Fetch, or Next.js client exercised against the same responses.</param>
    /// <param name="exactJsonNumbers">Whether JSON variants use the lossless decoder before schema validation.</param>
    /// <param name="includeResponseHeaders">Whether the client explicitly opts into response metadata.</param>
    /// <returns>The generated result type compilation and runtime assertions for statuses, media, and response headers.</returns>
    [TestCase("fetch", false, true)]
    [TestCase("fetch", true, true)]
    [TestCase("fetch", false, false)]
    [TestCase("nextjs", false, true)]
    [TestCase("nextjs", true, true)]
    [TestCase("nextjs", false, false)]
    [TestCase("axios", false, true)]
    [TestCase("axios", true, true)]
    [TestCase("axios", false, false)]
    public async Task ResponseMetadata_SelectsTheSchemaByStatusAndMediaType(string transport, bool exactJsonNumbers,
        bool includeResponseHeaders)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/response-metadata-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [transport],
            IncludeResponseHeaders = includeResponseHeaders,
            ExactJsonNumbers = exactJsonNumbers,
            ValidationLibrary = "zod4",
        });
        var results = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("readReport.results.ts", StringComparison.Ordinal));
        results.Content.Should().Contain("number | string | ReportProblem");
        var client = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith($"readReport.{transport}.ts", StringComparison.Ordinal));
        if (includeResponseHeaders)
        {
            results.Content.Should().Contain("\"location\"?: string").And.Contain("\"x-request-id\"?: string");
            Regex.Matches(client.Content, @"\bconst hasResponseData\b").Count.Should().Be(1);
            Regex.Matches(client.Content, @"&&\s*hasResponseData\b").Count.Should().BeGreaterThan(1);
            client.Content.Should().Contain("const declaredFailureMedia").And.Contain("[403, 503].includes(");
        }
        else
        {
            client.Content.Should().NotContain("const hasResponseData");
        }
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".ts", StringComparison.Ordinal)).ToArray(),
            $"response media types with {transport}");
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const transport = {{JsonSerializer.Serialize(transport)}};
            const includeResponseHeaders = {{JsonSerializer.Serialize(includeResponseHeaders)}};
            const endpoint = 'readReport.' + transport + '.js';
            const { readReport } = require(path.join(root, 'api', 'readReport', endpoint));
            const reply = (status, data, headers) => transport === 'axios'
              ? require('axios').create({ adapter: async config => ({ config, status, data, headers }) })
              : async () => new Response(data, { status, headers });
            (async () => {
              const read = (status, data, headers) => readReport(undefined, undefined, reply(status, data, headers));
              const json = await read(200, '"report"', { 'Content-Type': 'application/json' });
              assert.equal(json.body, 'report');
              const text = await read(200, 'report', { 'Content-Type': 'text/plain' });
              assert.equal(text.body, 'report');

              const accepted = await read(202, 'accepted without JSON quoting', {
                'Content-Type': 'text/plain; charset=utf-8', Location: '/reports/42'
              });
              assert.equal(accepted.status, 202);
              assert.equal(accepted.body, 'accepted without JSON quoting');
              if (includeResponseHeaders) assert.equal(accepted.headers.location, '/reports/42');

              const bodyless = await read(204, null, { 'X-Request-ID': 'report-42' });
              assert.equal(bodyless.body, undefined);
              if (includeResponseHeaders) assert.equal(bodyless.headers['x-request-id'], 'report-42');

              const numberError = await read(400, '42', { 'Content-Type': 'application/json' });
              assert.equal(numberError.isFailed, true);
              assert.equal(numberError.body, 42);
              const textError = await read(400, '42', { 'Content-Type': 'TEXT/PLAIN; charset=utf-8' });
              assert.equal(textError.body, '42');
              const problemPayload = readFixture('Payloads/TypeScript/report-problem.json');
              const problem = await read(400, problemPayload, { 'Content-Type': 'Application/Problem+JSON; charset=utf-8' });
              assert.deepEqual(problem.body, { issueCode: 'conflict' });
              const nullableFailure = await read(422, 'null', { 'Content-Type': 'application/json' });
              assert.equal(nullableFailure.isFailed, true);
              assert.equal(nullableFailure.status, 422);
              assert.equal(nullableFailure.body, null);

              const invalidProblem = () => read(400, '42', {
                'Content-Type': 'application/problem+json', 'X-Request-ID': 'report-42', 'X-Trace-ID': 'abcdef'
              });
              const invalidJson = () => read(400, '{"issueCode":', {
                'Content-Type': 'application/problem+json', 'X-Request-ID': 'report-42', 'X-Trace-ID': 'abcdef'
              });
              const foreignMedia = () => read(400, '<error/>', {
                'Content-Type': 'application/xml', 'X-Request-ID': 'report-42', 'X-Trace-ID': 'abcdef'
              });
              const missingMedia = () => read(400, new Uint8Array([52, 50]), {
                'X-Request-ID': 'report-42', 'X-Trace-ID': 'abcdef'
              });
              if (!includeResponseHeaders) {
                await assert.rejects(invalidProblem());
                await assert.rejects(invalidJson());
                await assert.rejects(foreignMedia(), /HTTP 400 unexpected Content-Type/);
                await assert.rejects(missingMedia(), /HTTP 400 unexpected Content-Type/);
              } else {
                for (const invalid of await Promise.all([invalidProblem(), invalidJson(), foreignMedia(), missingMedia()])) {
                  assert.equal(invalid.status, 400);
                  assert.equal(invalid.isFailed, true);
                  assert.equal(invalid.body, undefined);
                  assert.equal(invalid.headers['x-request-id'], 'report-42');
                  assert.equal(invalid.headers['x-trace-id'], 'abcdef');
                }
              }
              console.log('response metadata passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4", "lossless-json");

        output.Should().Contain("response metadata passed");
    }

    /// <summary>Keeps Axios response metadata when the exact JSON transformer rejects a failure body before dispatch.</summary>
    /// <param name="includeResponseHeaders">Whether metadata may replace an unconfirmed body.</param>
    /// <returns>The generated Axios runtime assertions.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AxiosExactJsonFailure_PreservesOptedInMetadata(bool includeResponseHeaders)
    {
        // Arrange
        const string expectedOutput = "axios exact response metadata passed";
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync(AcceptedResponsesDocument);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["axios"],
            IncludeResponseHeaders = includeResponseHeaders,
            ExactJsonNumbers = true,
            ValidationLibrary = "zod4",
        });
        var client = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("submit.axios.ts", StringComparison.Ordinal));
        client.Content.Should().Contain("const rawContentType").And.Contain("const normalizedContentType").And.Contain("const isJsonContentType");
        Regex.Matches(client.Content, @"headers\.getContentType\(\)").Count.Should().Be(1);
        if (includeResponseHeaders)
            client.Content.Should().Contain("const statusType").And.Contain("const numericStatus");

        // Act
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".ts", StringComparison.Ordinal)).ToArray(),
            "exact Axios transformer with an optional HTTP status");
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const axios = require('axios');
            const { submit } = require(path.join(root, 'api', 'submit', 'submit.axios.js'));
            const { submitWithReceipt } = require(path.join(root, 'api', 'submitWithReceipt', 'submitWithReceipt.axios.js'));
            const includeResponseHeaders = {{JsonSerializer.Serialize(includeResponseHeaders)}};
            const send = (operation, status, data, contentType = 'application/json') => operation(undefined, undefined,
              axios.create({ adapter: async config => ({ config, status, data, headers: {
                'Content-Type': contentType, 'X-Request-ID': 'report-42', 'X-Trace-ID': 'abcdef'
              } }) }));
            (async () => {
              const typed = await send(submit, 400, '{"message":"invalid"}');
              assert.deepEqual(typed.body, { message: 'invalid' });
              if (includeResponseHeaders) {
                for (const invalid of await Promise.all([
                  send(submit, 400, '{"message":'),
                  send(submit, 400, '{"message":"invalid"}', 'application/problem+json')
                ])) {
                  assert.equal(invalid.status, 400);
                  assert.equal(invalid.body, undefined);
                  assert.equal(invalid.headers['x-request-id'], 'report-42');
                  assert.equal(invalid.headers['x-trace-id'], 'abcdef');
                }
              } else {
                await assert.rejects(send(submit, 400, '{"message":'));
              }
              await assert.rejects(send(submitWithReceipt, 202, '{"receipt":'));
              const withoutBody = await send(submit, 204, undefined);
              assert.equal(withoutBody.status, 204);
              assert.equal(withoutBody.body, undefined);
              console.log({{JsonSerializer.Serialize(expectedOutput)}});
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4", "lossless-json");

        // Assert
        output.Should().Contain(expectedOutput);
    }

}
