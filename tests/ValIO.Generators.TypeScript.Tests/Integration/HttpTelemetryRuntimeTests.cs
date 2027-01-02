using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the opt-in HTTP observer with real OpenTelemetry API contracts in isolated Node processes.</summary>
[TestFixture]
[NonParallelizable]
public sealed class HttpTelemetryRuntimeTests
{
    /// <summary>All HTTP clients that share the same per-invocation diagnostic boundary.</summary>
    private static readonly string[] Transports =
        ["fetch", "axios", "nextjs", "solid", "ky", "got", "undici", "ofetch", "angular-promise", "angular-rxjs"];

    /// <summary>Guards the opt-in boundary independently of the older call and Axios diagnostic options.</summary>
    /// <returns>The descriptor and generated dependency assertions.</returns>
    [Test]
    public async Task OnlyExplicitTelemetryImportsThePeer()
    {
        var descriptor = new TypeScriptOptionsDescriptor();
        descriptor.ParseOptions(new() { ["transportOpenTelemetry"] = JsonSerializer.SerializeToElement("yes") }, out var errors);
        errors.Should().ContainSingle();
        var parsed = (TypeScriptGenerationOptions)descriptor.ParseOptions(
            new() { ["transportOpenTelemetry"] = JsonSerializer.SerializeToElement(true) }, out errors)!;
        errors.Should().BeEmpty();
        parsed.TransportOpenTelemetry.Should().BeTrue();

        foreach (var options in new[]
        {
            new TypeScriptGenerationOptions { Transports = ["fetch"] },
            new TypeScriptGenerationOptions { Transports = ["axios"], AxiosDiagnostics = true },
            new TypeScriptGenerationOptions { Transports = ["fetch"], TransportDiagnostics = true }
        })
        {
            var context = await Generate(options);
            context.GeneratedFiles.Should().NotContain(file => file.RelativePath == "runtime/http-telemetry.ts" ||
                file.Content.Contains("@opentelemetry", StringComparison.Ordinal) ||
                file.Content.Contains("./http-telemetry", StringComparison.Ordinal));
        }
    }

    /// <summary>Checks observer sharing, lazy providers and per-call overrides on every client, including Axios and RxJS.</summary>
    /// <returns>The strict TypeScript consumer check and generated client execution.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task AllTransportsUseOneDefaultObserverAndRespectExplicitOverrides()
    {
        var context = await Generate(new TypeScriptGenerationOptions
        {
            Transports = [.. Transports], TransportOpenTelemetry = true,
            NextJs = new TypeScriptNextJsOptions { GenerateRevalidateHelpers = false }
        });
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "runtime/http-telemetry.ts");
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "runtime/call-diagnostics.ts");
        var consumer = new GeneratedFile("http-telemetry-consumer.ts", """
            import type { Tracer, Meter } from "@opentelemetry/api";
            import { createValioHttpTelemetry, defaultValioHttpObserver, type ValioCallOptions,
                     type ValioHttpLogEvent, type ValioHttpTelemetryOptions } from "./index";
            declare const tracer: Tracer, meter: Meter;
            const sinks: ValioHttpTelemetryOptions = {
              tracer, meter, log(event: ValioHttpLogEvent) {
                const status: number | undefined = event.status;
                const route: string = event.path;
                // @ts-expect-error Correlation identifiers are not logging dimensions.
                void event.traceId;
                // @ts-expect-error Native failures remain private.
                void event.cause;
              }
            };
            const custom: ValioCallOptions = { onValioDiagnostic: createValioHttpTelemetry(sinks) };
            const standard: ValioCallOptions = { onValioDiagnostic: defaultValioHttpObserver };
            const logsOnly: ValioCallOptions = { onValioDiagnostic: createValioHttpTelemetry({
              tracer: false, meter: false, log: sinks.log
            }) };
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer], "HTTP telemetry", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$$"""
            const otel = require('@opentelemetry/api');
            const axios = require('axios');
            const { firstValueFrom, of, Observable } = require('rxjs');
            const spans = [], events = [], elapsed = [], scopes = [];
            const tracer = {
              startSpan(name, options) {
                const span = { name, options, ended: 0, end() { this.ended++; } };
                spans.push(span);
                return span;
              }
            };
            const meter = {
              createCounter(name) { return { add(value, labels) { events.push({ name, value, labels }); } }; },
              createHistogram(name, { unit }) { return { record(value, labels) { elapsed.push({ name, unit, value, labels }); } }; }
            };
            otel.trace.setGlobalTracerProvider({ getTracer(name) { scopes.push(name); return tracer; } });
            otel.metrics.setGlobalMeterProvider({ getMeter(name) { scopes.push(name); return meter; } });
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function (name, ...args) {
              if (['ky', 'got', 'undici', 'ofetch'].includes(name)) return {};
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return { HttpHeaders: class extends Headers {
                set(key, value) { super.set(key, value); return this; }
              }, HttpParams: class extends URLSearchParams {
                set(key, value) { super.set(key, value); return this; }
              }};
              return load.call(this, name, ...args);
            };
            const api = path.join(root, 'api');
            const { ItemsService } = require(path.join(api, 'itemsService.service.js'));
            const { ItemsPromiseService } = require(path.join(api, 'itemsPromiseService.service.js'));
            const requestId = 'c3024707-5e1f-4900-88b6-6b862df20ce6';
            const responseId = 'ac390d40-4bdf-4995-84e3-7d12ba131d19';
            const secret = 'private/route';
            const input = { route: { id: secret }, query: { tags: [secret] }, headers: { X_Request_ID: requestId } };
            const headers = { 'Content-Type': 'application/json', 'X-Response-ID': responseId, 'Set-Cookie': secret };
            const body = { id: secret };
            let axiosRequests = 0, hostInterceptions = 0;
            const client = axios.create({ adapter: async config => {
              axiosRequests++;
              assert.equal('onValioDiagnostic' in config, false);
              return { config, status: 200, headers, data: body };
            } });
            client.interceptors.request.use(config => { hostInterceptions++; return config; });
            function invoke(transport, options) {
              const send = () => {
                if (transport.startsWith('angular-')) return of({ status: 200, headers: new Headers(headers), body });
                if (transport === 'ky') return { status: 200, headers: new Headers(headers), json: async () => body };
                if (transport === 'ofetch') return { status: 200, headers: new Headers(headers), _data: body };
                if (transport === 'got') return { statusCode: 200, headers, body };
                if (transport === 'undici') return { statusCode: 200, headers, body: { json: async () => body } };
                return new Response(JSON.stringify(body), { status: 200, headers });
              };
              if (transport === 'angular-rxjs') return firstValueFrom(new ItemsService({ get: send }).getItem(input, options));
              if (transport === 'angular-promise') return new ItemsPromiseService({ get: send }).getItem(input, undefined, options);
              const { getItem } = require(path.join(api, 'getItem', 'getItem.' + transport + '.js'));
              if (transport === 'ky') return getItem(input, {}, undefined, { get: send }, options);
              if (['got', 'ofetch', 'undici'].includes(transport))
                return getItem(input, undefined, transport === 'ofetch' ? { raw: send } : send, options);
              return getItem(input, options, undefined, transport === 'axios' ? client : send);
            }
            (async () => {
              await invoke('axios', { onValioDiagnostic: () => {} });
              assert.deepEqual(scopes, []);
              assert.equal(axiosRequests, 1);
              for (const transport of {{{JsonSerializer.Serialize(Transports)}}}) {
                spans.length = events.length = elapsed.length = 0;
                const redirected = [];
                await invoke(transport, { onValioDiagnostic: event => redirected.push(event.code) });
                assert.deepEqual(redirected, ['request_sent', 'response_received'], transport);
                assert.equal(spans.length + events.length + elapsed.length, 0, transport);
                const result = await invoke(transport);
                assert.deepEqual(transport === 'angular-rxjs' ? result : result.body, body, transport);
                const sent = { 'http.route': '/items/{id}', 'valio.http.stage': 'transport', 'valio.http.code': 'request_sent' };
                const received = { 'http.route': '/items/{id}', 'valio.http.stage': 'response-receive',
                  'valio.http.code': 'response_received', 'http.response.status_code': 200 };
                assert.deepEqual(spans.map(span => span.options.attributes), [sent, received], transport);
                assert.ok(spans.every(span => span.options.kind === otel.SpanKind.INTERNAL && span.ended === 1), transport);
                assert.deepEqual(events, [sent, received].map(labels => ({ name: 'valio.http.events', value: 1, labels })));
                assert.equal(elapsed.length, 1);
                assert.deepEqual(elapsed[0].labels, received);
                assert.equal(elapsed[0].name, 'valio.http.response.elapsed');
                assert.equal(elapsed[0].unit, 's');
                assert.ok(Number.isFinite(elapsed[0].value) && elapsed[0].value >= 0);
                for (const value of [secret, requestId, responseId])
                  assert.equal(JSON.stringify([spans, events, elapsed]).includes(value), false);
              }
              assert.deepEqual(scopes, ['ValIO.Http', 'ValIO.Http']);
              assert.equal(axiosRequests, 3);
              assert.equal(hostInterceptions, axiosRequests);
              let teardowns = 0;
              const service = new ItemsService({ get: () => new Observable(() => () => teardowns++) });
              spans.length = 0;
              const subscription = service.getItem(input).subscribe();
              assert.equal(spans.length, 1);
              assert.equal(spans[0].ended, 1);
              subscription.unsubscribe();
              assert.equal(teardowns, 1);
              assert.equal(spans[0].ended, 1);
              console.log('HTTP transport observers passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@opentelemetry/api", "axios", "rxjs");
        output.Should().Contain("HTTP transport observers passed");
    }

    /// <summary>Exercises cancellation, failure isolation and the limited logger projection without installing an SDK.</summary>
    /// <returns>The generated observer assertions against injected instruments.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task InjectedSinksNeverReceivePrivateDataOrChangeTheFailure()
    {
        var context = await Generate(new TypeScriptGenerationOptions { Transports = ["fetch"], TransportOpenTelemetry = true });
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const otel = require('@opentelemetry/api');
            const { createValioCall } = require(path.join(root, 'runtime/call-diagnostics.js'));
            const { createValioHttpTelemetry } = require(path.join(root, 'runtime/http-telemetry.js'));
            const spans = [], logs = [], durations = [], rejections = [];
            process.on('unhandledRejection', error => rejections.push(error));
            const secret = 'private-cookie';
            const original = new Error(secret);
            const tracer = {
              startSpan(name, options) {
                const span = { name, options, ended: 0,
                  setStatus(status) { this.status = status; throw new Error('SDK status failed'); },
                  end() { this.ended++; throw new Error('SDK end failed'); }
                };
                spans.push(span);
                return span;
              }
            };
            const meter = {
              createCounter() { return { add() { throw new Error('SDK counter failed'); } }; },
              createHistogram() { return { record(value) { durations.push(value); } }; }
            };
            const observer = createValioHttpTelemetry({ tracer, meter, log(event) {
              logs.push(event);
              return Promise.reject(new Error('logging failed'));
            } });
            (async () => {
              const plain = createValioCall('fetch', 'item', 'GET', '/items/{id}');
              plain.sending();
              plain.received(200);
              const call = createValioCall('fetch', 'item', 'GET', '/items/{id}?token=' + secret, observer);
              call.sending({ 'Authorization': secret, 'X-Request-ID': 'c3024707-5e1f-4900-88b6-6b862df20ce6' });
              call.received(404, { 'Set-Cookie': secret, 'Retry-After': '37', 'X-Trace-ID': 'a'.repeat(32) });
              call.decoded({ message: secret });
              assert.equal(call.failure(original).cause, original);
              const controller = new AbortController();
              const interrupted = createValioCall('fetch', 'stream', 'GET', '/stream', observer);
              interrupted.sending(undefined, controller.signal);
              controller.abort(original);
              const failure = interrupted.failure(original);
              assert.equal(failure.cause, original);
              assert.equal(failure.diagnostic.code, 'cancelled');
              assert.deepEqual(logs, [
                { path: '/items/{id}', stage: 'transport', code: 'request_sent' },
                { path: '/items/{id}', stage: 'response-receive', code: 'response_received', status: 404 },
                { path: '/items/{id}', stage: 'http', code: 'http_error', status: 404 },
                { path: '/stream', stage: 'transport', code: 'request_sent' },
                { path: '/stream', stage: 'transport', code: 'cancelled' },
              ]);
              assert.ok(logs.every(Object.isFrozen));
              assert.equal(spans.length, logs.length);
              assert.ok(spans.every(span => span.ended === 1));
              assert.deepEqual(spans[2].status, { code: otel.SpanStatusCode.ERROR });
              assert.equal(spans[4].status, undefined);
              assert.equal(JSON.stringify([spans, logs]).includes(secret), false);
              assert.equal(durations.length, 1);
              observer({ path: '/stream?secret=' + secret, stage: 'response-receive', code: 'response_received', status: 200,
                elapsedMs: 125, cause: original, headers: { Authorization: secret }, body: secret });
              assert.equal(durations[1], 0.125);
              assert.deepEqual(logs.at(-1), { path: '/stream', stage: 'response-receive', code: 'response_received', status: 200 });
              otel.trace.setGlobalTracerProvider({ getTracer() { return tracer; } });
              otel.metrics.setGlobalMeterProvider({ getMeter() { return meter; } });
              const logOnly = createValioHttpTelemetry({ tracer: false, meter: false, log: event => logs.push(event) });
              logOnly(failure.diagnostic);
              logOnly({ path: 'https://private.example/path', stage: 'response-receive', code: 'response_received',
                status: 9999, elapsedMs: 125 });
              assert.deepEqual(logs.at(-1), { path: '', stage: 'response-receive', code: 'response_received' });
              assert.equal(logs.length, 8);
              assert.equal(durations.length, 2);
              assert.equal(spans.length, 6);
              await new Promise(resolve => setImmediate(resolve));
              assert.deepEqual(rejections, []);
              console.log('HTTP injected telemetry passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@opentelemetry/api");
        output.Should().Contain("HTTP injected telemetry passed");
    }

    /// <summary>Verifies rejection handling for application callbacks from other JavaScript realms and thenable libraries.</summary>
    /// <returns>The isolated Node rejection and native failure identity assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task DiagnosticObserversHandleForeignPromisesAndThenablesWithoutTelemetry()
    {
        var context = await Generate(new TypeScriptGenerationOptions { Transports = ["fetch"], TransportDiagnostics = true });
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { createValioCall } = require(path.join(root, 'runtime/call-diagnostics.js'));
            const vm = require('node:vm');
            const rejections = [];
            process.on('unhandledRejection', error => rejections.push(error));
            const original = new Error('transport failed');
            let thenables = 0;
            const observer = event => event.code === 'request_sent'
              ? vm.runInNewContext('Promise.reject(new Error("foreign rejection"))')
              : { then(resolve, reject) { thenables++; reject(new Error('observer failed')); } };
            const call = createValioCall('fetch', 'item', 'GET', '/items/{id}', observer);
            call.sending();
            const failure = call.failure(original);
            assert.equal(failure.cause, original);
            assert.equal(failure.diagnostic.code, 'transport_failed');
            setImmediate(() => {
              assert.equal(thenables, 1);
              assert.deepEqual(rejections, []);
              console.log('foreign observer rejections handled');
            });
            """);
        output.Should().Contain("foreign observer rejections handled");
    }

    /// <summary>Builds a client with a route parameter, optional query and headers, and status-specific response schemas.</summary>
    /// <param name="options">The transport selection and observation features under test.</param>
    /// <returns>The files emitted by the complete TypeScript generation pipeline.</returns>
    private static async Task<GenerationContext> Generate(TypeScriptGenerationOptions options)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScriptCompile/compile-contracts-3.1.json");
        return await harness.RunAsync(document, options);
    }
}
