using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the optional SignalR bridge against the OpenTelemetry API in isolated Node processes.</summary>
[TestFixture]
public sealed class SignalRTelemetryRuntimeTests
{
    /// <summary>Checks that default clients do not import OpenTelemetry and that no SDK is required when opted in.</summary>
    /// <returns>The generation, compiler and no-provider runtime assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task OptionalBridgeWorksWithoutAnInstalledSdk()
    {
        var plain = await Generate(enabled: false);
        plain.GeneratedFiles.Should().NotContain(file => file.RelativePath == "runtime/signalr-telemetry.ts" ||
            file.Content.Contains("@opentelemetry", StringComparison.Ordinal));

        var context = await Generate();
        var runtime = context.GeneratedFiles.Where(file => file.RelativePath.StartsWith("runtime/", StringComparison.Ordinal));
        var consumer = new GeneratedFile("telemetry-consumer.ts", """
            import { type Tracer, type Meter } from "@opentelemetry/api";
            import { createValioSignalRTelemetry } from "./runtime/signalr-telemetry";
            import type { ValioSignalRTelemetry } from "./runtime/signalr-diagnostics";
            declare const tracer: Tracer;
            declare const meter: Meter;
            const defaults: ValioSignalRTelemetry = createValioSignalRTelemetry();
            const observed: ValioSignalRTelemetry = createValioSignalRTelemetry({
              tracer, meter, log(event) {
                const ms: number = event.durationMs;
                // @ts-expect-error The logging contract excludes native connection state and payloads.
                void event.connectionId;
                // @ts-expect-error No invocation arguments reach the logger.
                void event.arguments;
              }
            });
            """);
        await GeneratedTypeScriptCompiler.Compile([.. runtime, consumer], "SignalR telemetry", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { createValioSignalRTelemetry } = require(path.join(root, "runtime/signalr-telemetry.js"));
            const telemetry = createValioSignalRTelemetry();
            const op = { hub: "Support", member: "Heartbeat", stage: "invocation", attempt: 1 };
            const span = telemetry.start(op);
            assert.equal(span.traceparent(), undefined);
            const promise = Promise.resolve(42);
            assert.equal(span.run(() => promise), promise);
            const original = new Error("invocation failed");
            assert.throws(() => span.run(() => { throw original; }), error => error === original);
            const event = { ...op, state: "connected", code: "invocation_completed", durationMs: 2, sequence: 1, outcome: "succeeded" };
            span.end(event);
            telemetry.observe(event);
            console.log("no SDK required");
            """, "@opentelemetry/api", "@microsoft/signalr");
        output.Should().Contain("no SDK required");
    }

    /// <summary>Checks active span isolation, W3C propagation, duration units and metadata-only logging.</summary>
    /// <returns>The asynchronous assertions using recorded calls to the standard API.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task PropagatesIndependentSpansAndRecordsOnlyApprovedFields()
    {
        var output = await GeneratedTypeScriptRuntime.Run(await Generate(), """
            const api = require("@opentelemetry/api");
            const { createValioSignalRTelemetry } = require(path.join(root, "runtime/signalr-telemetry.js"));
            const storage = new (require("node:async_hooks").AsyncLocalStorage)();
            api.context.setGlobalContextManager({
              active() { return storage.getStore() ?? api.ROOT_CONTEXT; },
              disable() { storage.disable(); },
              with(ctx, fn, receiver, ...args) { return storage.run(ctx, () => fn.apply(receiver, args)); }
            });
            const spans = [], counts = [], durations = [], logs = [], scopes = [];
            const tracer = {
              startSpan(name, options) {
                const id = spans.length + 1;
                const span = {
                  name, options, ended: 0, events: [],
                  addEvent(name, labels) { this.events.push({ name, labels }); },
                  spanContext: () => ({ traceId: "a".repeat(32), spanId: String(id).repeat(16), traceFlags: id === 1 ? 3 : 0 }),
                  setAttributes(labels) { this.labels = labels; },
                  setStatus(status) { this.status = status; },
                  end() { this.ended++; }
                };
                spans.push(span);
                return span;
              }
            };
            const meter = {
              createCounter(name) { return { add(value, labels) { counts.push({ name, value, labels }); } }; },
              createHistogram(name, { unit }) { return { record(value, labels) { durations.push({ name, unit, value, labels }); } }; }
            };
            api.trace.setGlobalTracerProvider({ getTracer(name) { scopes.push(name); return tracer; } });
            api.metrics.setGlobalMeterProvider({ getMeter(name) { scopes.push(name); return meter; } });
            const telemetry = createValioSignalRTelemetry({ log: event => logs.push(event) });
            assert.deepEqual(scopes, ["ValIO.SignalR", "ValIO.SignalR"]);
            const secret = "private invocation data";
            const op = { hub: "Support", member: "SubscribeTicket", stage: "invocation", attempt: 2,
              arguments: [secret], connectionId: secret, url: secret, exception: secret };
            const event = { ...op, code: "invocation_completed", state: "connected", sequence: 2, durationMs: 125, outcome: "succeeded" };
            (async () => {
              const first = telemetry.start(op);
              const second = telemetry.start(op);
              assert.equal(first.traceparent(), "00-" + "a".repeat(32) + "-" + "1".repeat(16) + "-01");
              assert.equal(second.traceparent(), "00-" + "a".repeat(32) + "-" + "2".repeat(16) + "-00");
              await Promise.all([first, second].map((span, index) => span.run(async () => {
                await Promise.resolve();
                assert.equal(api.trace.getActiveSpan(), spans[index]);
              })));
              assert.equal(api.trace.getActiveSpan(), undefined);
              const error = { ...event, code: "invocation_failed", sequence: 3, operationSequence: 1, status: 503, outcome: "failed" };
              first.end(event);
              first.end(error);
              assert.equal(first.traceparent(), undefined);
              second.end(error);
              assert.equal(spans[0].name, "Support/SubscribeTicket");
              assert.equal(spans[0].options.kind, api.SpanKind.CLIENT);
              assert.equal(spans[0].options.attributes["rpc.system.name"], "signalr");
              assert.equal(spans[0].ended, 1);
              assert.equal(spans[0].status, undefined);
              assert.equal(spans[1].status.code, api.SpanStatusCode.ERROR);
              assert.equal(spans[1].labels["error.type"], "invocation_failed");
              assert.equal(spans[1].labels["http.response.status_code"], 503);
              const cancelled = { ...event, stage: "event", code: "cancelled", sequence: 4, outcome: "cancelled" };
              const handler = telemetry.start(cancelled);
              assert.equal(handler.traceparent(), undefined);
              handler.end(cancelled);
              assert.equal(spans[2].options.kind, api.SpanKind.CONSUMER);
              assert.equal(spans[2].status, undefined);
              telemetry.observe({ ...event, outcome: "started", code: "invocation_started", sequence: 1 });
              telemetry.observe(event);
              telemetry.observe(error);
              telemetry.observe(cancelled);
              telemetry.observe({ ...event, outcome: "observed", code: "connected", stage: "connection", sequence: 5 });
              assert.equal(counts.length, 5);
              assert.ok(counts.every(c => c.name === "valio.signalr.events" && c.value === 1));
              assert.deepEqual(durations.map(d => d.name), ["rpc.client.call.duration", "rpc.client.call.duration", "valio.signalr.operation.duration"]);
              assert.ok(durations.every(d => d.unit === "s" && d.value === 0.125));
              assert.equal(durations[0].labels["rpc.method"], "Support/SubscribeTicket");
              assert.equal(durations[1].labels["error.type"], "invocation_failed");
              assert.equal(durations[2].labels["error.type"], undefined);
              assert.doesNotMatch(JSON.stringify([counts, durations]), /attempt|sequence|status/i);
              assert.ok(logs.every(Object.isFrozen));
              assert.deepEqual(logs.map(e => e.sequence), [1, 2, 3, 4, 5]);
              assert.equal(logs[2].operationSequence, 1);
              assert.equal(logs[2].status, 503);

              const { ValioSignalRDiagnostics } = require(path.join(root, "runtime/signalr-diagnostics.js"));
              let interrupt, restore;
              const lifecycle = new ValioSignalRDiagnostics("Support", { telemetry });
              lifecycle.bind({ state: "Connected", onreconnecting(fn) { interrupt = fn; }, onreconnected(fn) { restore = fn; } });
              interrupt(Object.assign(new Error(secret), { statusCode: 503 }));
              restore(secret);
              const recovered = spans.at(-1);
              assert.equal(recovered.name, "signalr.connection");
              assert.equal(recovered.events.length, 1);
              assert.equal(recovered.events[0].name, "reconnecting");
              assert.equal(recovered.events[0].labels["http.response.status_code"], 503);
              assert.equal(recovered.events[0].labels["valio.signalr.cause.code"], "connection_lost");
              assert.equal(recovered.labels["valio.signalr.code"], "reconnected");
              assert.equal(recovered.labels["http.response.status_code"], undefined);
              assert.equal(recovered.status, undefined);
              assert.equal(recovered.ended, 1);
              assert.equal(lifecycle.getSnapshot().failures, 0);
              assert.equal(logs.at(-2).status, 503);
              assert.equal(logs.at(-1).operationSequence, logs.at(-2).operationSequence);
              assert.doesNotMatch(JSON.stringify([counts, durations]), /attempt|sequence|status/i);
              lifecycle.dispose();
              assert.ok(!JSON.stringify([spans, counts, durations, logs]).includes(secret));
              console.log("trace and metrics passed");
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@opentelemetry/api", "@microsoft/signalr");
        output.Should().Contain("trace and metrics passed");
    }

    /// <summary>Ensures a throwing context manager, exporter or logger cannot replace or replay an application action.</summary>
    /// <returns>The runtime assertions for broken injected instruments and observers.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ProviderAndLoggerFailuresCannotChangeApplicationCalls()
    {
        var output = await GeneratedTypeScriptRuntime.Run(await Generate(), """
            const api = require("@opentelemetry/api");
            const { createValioSignalRTelemetry } = require(path.join(root, "runtime/signalr-telemetry.js"));
            const broken = () => { throw new Error("provider failed"); };
            let entered = false, calls = 0, ended = 0, logged = 0, recorded = 0;
            api.context.setGlobalContextManager({
              active() { return api.ROOT_CONTEXT; },
              disable() {},
              with(ctx, fn) { if (entered) { fn(); fn(); } broken(); }
            });
            const op = { hub: "Support", member: "Heartbeat", stage: "invocation", attempt: 1 };
            const event = { ...op, code: "invocation_failed", state: "connected", outcome: "failed", durationMs: 5, sequence: 2 };
            const telemetry = createValioSignalRTelemetry({
              tracer: { startSpan() { return { spanContext: broken, setAttributes: broken, setStatus: broken, end() { ended++; broken(); } }; } },
              meter: { createCounter: broken, createHistogram() { return { record() { recorded++; broken(); } }; } },
              async log() { logged++; broken(); }
            });
            const span = telemetry.start(op);
            assert.equal(span.traceparent(), undefined);
            assert.equal(span.run(() => ++calls), 1);
            entered = true;
            assert.equal(span.run(() => ++calls), 2);
            const original = new Error("application failure");
            assert.throws(() => span.run(() => { calls++; throw original; }), error => error === original);
            assert.equal(calls, 3);
            span.end(event);
            span.end(event);
            telemetry.observe(event);
            assert.deepEqual([ended, logged, recorded], [1, 1, 1]);
            const missing = createValioSignalRTelemetry({ tracer: { startSpan: broken }, log: broken });
            assert.equal(missing.start(op), undefined);
            missing.observe(event);
            setImmediate(() => console.log("provider failures isolated"));
            """, "@opentelemetry/api", "@microsoft/signalr");
        output.Should().Contain("provider failures isolated");
    }

    /// <summary>Generates the SignalR fixture with only the OpenTelemetry feature flag changed.</summary>
    /// <param name="enabled">Whether to emit the optional adapter.</param>
    /// <returns>The generated modules and their runtime sources.</returns>
    private static async Task<GenerationContext> Generate(bool enabled = true)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("SignalR/support.json");
        return await harness.RunAsync(document, new TypeScriptGenerationOptions { SignalROpenTelemetry = enabled });
    }
}
