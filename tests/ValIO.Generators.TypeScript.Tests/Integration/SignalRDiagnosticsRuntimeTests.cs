using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the generated hub factories, including observers on shared native connections.</summary>
/// <remarks>The transport double controls scheduling. The protocol tests use the official SignalR JSON codec.</remarks>
[TestFixture]
[Category("NodeIntegration")]
public sealed class SignalRDiagnosticsRuntimeTests
{
    /// <summary>Exercises independent clients on one connection and monotonic lifecycle snapshots across retries.</summary>
    /// <returns>The generated-module compilation and runtime assertions.</returns>
    [Test]
    public async Task LifecycleHasIsolatedOwnershipAndStableSnapshots()
    {
        await Exercise("""
            const connection = hub();
            const states = [], events = [], failures = [], store = [];
            const observer = createSupportSignalRDiagnostics({
              onStateChange(state, previous, event) { states.push([previous, state, event]); },
              onFailure: event => failures.push(event),
              onValioDiagnostic(event) { events.push(event); throw new Error("broken analytics"); },
            });
            const client = createSupportSignalRClient(connection, undefined, observer);
            const other = createSupportSignalRClient(connection);
            assert.equal(client.diagnostics, observer);
            assert.throws(() => createNotificationsSignalRClient(hub(), undefined, observer), typed("incompatible_hub"));
            assert.throws(() => createSupportSignalRClient(hub(), undefined, observer), typed("already_bound"));
            assert.deepEqual(connection.registrations, { close: 1, reconnecting: 1, reconnected: 1 });

            const initial = observer.getServerSnapshot();
            const stopStore = observer.subscribe(() => store.push(observer.getSnapshot()));
            const broken = observer.subscribe(() => Promise.reject(new Error("broken state listener")));
            const expected = observer.getSnapshot();
            assert.equal(expected, observer.getSnapshot());
            assert.equal(initial.state, "disconnected");
            assert.equal(initial.lastFailure, undefined);
            assert.equal(expected.failures, 2);

            const cause = Object.assign(new Error("private-access-token"), { statusCode: 401 });
            await assert.rejects(observer.start(async () => { throw cause; }), error => {
              assert.ok(typed("unauthorized", "connection")(error));
              assert.equal(error.statusCode, 401);
              assert.equal(error.cause, cause);
              assert.equal(error.diagnostic, failures.at(-1));
              assert.ok(!JSON.stringify(error).includes("private-access-token"));
              return true;
            });
            assert.equal(observer.getSnapshot().attempt, 1);
            assert.equal(observer.getSnapshot().state, "disconnected");
            assert.equal(observer.getSnapshot().lastFailure.status, 401);
            assert.equal(observer.getSnapshot().failures, 3);

            const gate = deferred();
            let starts = 0;
            const start = observer.start(() => { starts++; return gate.promise; });
            assert.equal(start, observer.start(async () => { starts++; }));
            assert.equal(observer.getSnapshot().state, "connecting");
            assert.equal(observer.getSnapshot().attempt, 2);
            gate.resolve();
            await start;
            assert.equal(starts, 1);
            await observer.start(async () => { starts++; });
            assert.equal(starts, 1);
            assert.equal(observer.getSnapshot().connections, 1);
            assert.equal(observer.getSnapshot().state, "connected");
            assert.equal(observer.getServerSnapshot(), initial);
            assert.equal(other.diagnostics.getSnapshot().connections, 0);

            connection.callbacks.reconnecting(Object.assign(new Error("private-url"), { statusCode: 503 }));
            const interruption = observer.getSnapshot().lastInterruption;
            assert.equal(interruption, observer.getSnapshot().lastEvent);
            assert.equal(states.at(-1)[2], interruption);
            assert.equal(interruption.code, "reconnecting");
            assert.equal(interruption.status, 503);
            assert.equal(interruption.causeStage, "connection");
            assert.equal(interruption.causeCode, "connection_lost");
            assert.equal(interruption.outcome, "started");
            assert.equal(observer.getSnapshot().failures, 3);
            connection.callbacks.reconnecting(new Error("duplicate"));
            assert.equal(observer.getSnapshot().lastInterruption, interruption);
            assert.equal(observer.getSnapshot().attempt, 3);
            connection.callbacks.reconnected("private-connection-id");
            assert.equal(observer.getSnapshot().connections, 2);
            assert.equal(observer.getSnapshot().lastEvent.code, "reconnected");
            assert.equal(observer.getSnapshot().lastEvent.operationSequence, interruption.operationSequence);
            assert.equal(observer.getSnapshot().lastInterruption, interruption);
            assert.equal(other.diagnostics.getSnapshot().connections, 1);
            assert.ok(!JSON.stringify(events).includes("private-"));
            const old = observer.getSnapshot();
            assert.ok(Object.isFrozen(old));
            assert.ok(Object.isFrozen(old.lastEvent));
            assert.equal(old.lastFailure, failures.at(-1));
            const beforeStore = store.length;
            broken(); stopStore(); stopStore();

            other.diagnostics.dispose();
            connection.callbacks.close(Object.assign(new Error("private-url"), { statusCode: 502 }));
            assert.equal(other.diagnostics.getSnapshot().state, "disposed");
            assert.equal(observer.getSnapshot().state, "disconnected");
            assert.equal(observer.getSnapshot().lastFailure.code, "connection_lost");
            assert.equal(observer.getSnapshot().lastFailure.status, 502);
            assert.equal(states.at(-1)[2], observer.getSnapshot().lastFailure);
            assert.equal(observer.getSnapshot().lastInterruption, interruption);
            assert.equal(store.length, beforeStore);
            assert.equal(old.state, "connected");
            await observer.start(async () => {});
            assert.equal(observer.getSnapshot().attempt, 4);
            assert.equal(observer.getSnapshot().connections, 3);
            await observer.stop(async () => { connection.callbacks.close(); });
            observer.dispose(); observer.dispose();
            const final = observer.getSnapshot();
            assert.equal(final.state, "disposed");
            assert.equal(final.failures, 4);
            assert.equal(final.lastInterruption, interruption);
            assert.equal(final.lastEvent.code, "disposed");
            assert.deepEqual(states.map(s => s[1]), [
              "connecting", "disconnected", "connecting", "connected", "reconnecting", "connected",
              "disconnected", "reconnecting", "connected", "disconnecting", "disconnected", "disposed"
            ]);
            for (let i = 1; i < events.length; i++) assert.ok(events[i].sequence > events[i-1].sequence);
            await assert.rejects(client.methods.Heartbeat(), typed("client_disposed"));
            await assert.rejects(observer.start(async () => {}), typed("client_disposed"));
            assert.equal(observer.getSnapshot(), final);
            """);
    }

    /// <summary>Prevents late completion from resurrecting an old connection or repeating starts from an observer.</summary>
    /// <returns>Completion after the abandoned starts and deliberate stop failures settle.</returns>
    [Test]
    public async Task ReentrantStartAndLateSettlementDoNotClobberTheActiveGeneration()
    {
        await Exercise("""
            const gate = deferred();
            let observer, nested, starts = 0, stops = 0;
            const events = [];
            observer = createSupportSignalRDiagnostics({
              onStateChange(next) {
                if (next === "connecting") nested = observer.start(async () => { starts++; });
              },
            });
            observer.onDiagnostic(event => events.push(event));
            const first = observer.start(() => { starts++; return gate.promise; });
            assert.equal(nested, first);
            assert.equal(starts, 1);
            const stopping = observer.stop(async () => { stops++; });
            assert.equal(stopping, observer.stop(async () => { stops++; }));
            await stopping;
            await observer.start(async () => { starts++; });
            gate.resolve(); await first;
            assert.equal(stops, 1);
            assert.equal(starts, 2);
            assert.equal(observer.getSnapshot().connections, 1);
            assert.equal(observer.getSnapshot().state, "connected");
            assert.equal(observer.getSnapshot().failures, 0);
            const cancellation = events.find(e => e.outcome === "cancelled");
            assert.equal(cancellation.operationSequence, events[0].sequence);
            assert.equal(cancellation.attempt, 1);
            assert.equal(observer.getSnapshot().attempt, 2);
            await assert.rejects(observer.stop(async () => { throw new Error("local shutdown failed"); }),
              typed("stop_failed", "connection"));
            assert.equal(observer.getSnapshot().state, "connected");
            await observer.stop(async () => {});
            const late = deferred();
            const stale = observer.start(() => late.promise);
            observer.dispose();
            const terminal = observer.getSnapshot();
            late.reject(Object.assign(new Error(), { statusCode: 403 }));
            await assert.rejects(stale, typed("cancelled"));
            assert.equal(observer.getSnapshot(), terminal);
            assert.equal(terminal.state, "disposed");

            let cancelled, opened = 0;
            const order = [];
            const reentrant = createSupportSignalRDiagnostics({
              onStateChange(next) {
                if (next === "connecting") cancelled = reentrant.stop(async () => {});
              },
            });
            reentrant.onDiagnostic(e => order.push(e.sequence));
            await reentrant.start(async () => { opened++; });
            await cancelled;
            assert.equal(opened, 0);
            assert.equal(reentrant.getSnapshot().state, "disconnected");
            assert.deepEqual(order, [...order].sort((a,b) => a-b));
            """);
    }

    /// <summary>Checks exact event detachment, reporting policy and both synchronous and asynchronous callback failures.</summary>
    /// <returns>Completion after all generated listeners and rejection handlers have settled.</returns>
    [Test]
    public async Task SubscriptionsAreIndependentAndGuarded()
    {
        await Exercise("""
            const connection = hub();
            const failures = [], received = [];
            const client = createSupportSignalRClient(connection, undefined, {
              eventFailure: "report",
              onFailure(event) { failures.push(event); return Promise.reject(new Error("bad logger")); },
              validateEvent: (member, values) => member !== "SupportChanged" || values[1] !== 0,
            });
            const handler = function (...args) { assert.equal(this, connection); received.push(args); };
            const first = client.events.SupportChanged(handler);
            const second = client.events.SupportChanged(handler);
            const current = connection.named("SupportChanged");
            assert.equal(current.length, 2);
            assert.notEqual(current[0], current[1]);
            assert.equal(client.diagnostics.getSnapshot().subscriptions, 2);
            const valid = [{ visibleSequence: "secret-ticket" }, 1];
            await current[0](...valid);
            first(); first();
            assert.deepEqual(connection.named("SupportChanged"), [current[1]]);
            await current[0](...valid);
            await current[1](...valid);
            await current[1](valid[0]);
            assert.equal(failures[0].code, "invalid_event");
            assert.equal(failures[0].receivedArity, 1);
            assert.equal(failures[0].expectedArity, 2);
            await current[1](valid[0], 0);
            assert.equal(failures[1].stage, "event-validation");
            assert.deepEqual(received, [valid, valid]);
            assert.equal(client.diagnostics.getSnapshot().notifications, 2);
            second();

            client.events.WalletChanged(async () => { throw new Error("secret-ticket"); });
            client.events.WalletChanged(() => { throw new ValioSignalRInvalidEventError(); });
            await Promise.all(connection.named("WalletChanged").map(listener => listener()));
            assert.deepEqual(failures.slice(2).map(event => event.code).sort(), ["handler_failed", "invalid_event"]);
            assert.equal(client.diagnostics.getSnapshot().failures, 4);
            assert.ok(!JSON.stringify(failures).includes("secret-ticket"));
            client.diagnostics.dispose();
            assert.equal(connection.named("WalletChanged").length, 0);
            assert.equal(client.diagnostics.getSnapshot().subscriptions, 0);

            const strict = createSupportSignalRClient(connection);
            strict.events.WalletChanged(() => { throw new Error("hidden handler error"); });
            const [listener] = connection.named("WalletChanged");
            await assert.rejects(listener("extra"), typed("invalid_event", "event-validation"));
            await assert.rejects(listener(), typed("handler_failed", "event"));

            let attempts = 0;
            const custom = createSupportSignalRClient(connection, (member, listener) => {
              if (member === "SupportChanged") throw new Error("unable to subscribe");
              return () => { attempts++; if (attempts === 1) throw new Error("unable to remove"); };
            });
            assert.throws(() => custom.events.SupportChanged(handler), typed("subscription_failed"));
            custom.events.WalletChanged(handler);
            custom.events.WalletChanged(handler);
            assert.throws(() => custom.diagnostics.dispose(), typed("dispose_failed"));
            assert.equal(attempts, 2);
            assert.equal(custom.diagnostics.getSnapshot().subscriptions, 0);
            assert.equal(custom.diagnostics.getSnapshot().state, "disposed");
            """);
    }

    /// <summary>Releases a custom subscription even if its first synchronous event disposes the client during registration.</summary>
    /// <returns>Assertions after registration, a late delivery and repeated cleanup.</returns>
    [Test]
    public async Task ReentrantDisposeBeforeSubscriptionReturnsReleasesItsHandler()
    {
        await Exercise("""
            let detachments = 0, deliveries = 0, replay;
            const events = [], ended = [];
            const client = createSupportSignalRClient(hub(), (_member, listener) => {
              replay = listener;
              void listener();
              return () => { detachments++; };
            }, {
              onValioDiagnostic(event) { events.push(event); },
              telemetry: {
                observe() {},
                start() { return { run: action => action(), end: event => ended.push(event) }; }
              }
            });
            const off = client.events.WalletChanged(() => { deliveries++; client.diagnostics.dispose(); });
            await replay();
            off(); off(); client.diagnostics.dispose();
            assert.equal(deliveries, 1);
            assert.equal(detachments, 1);
            assert.equal(client.diagnostics.getSnapshot().subscriptions, 0);
            assert.equal(client.diagnostics.getSnapshot().state, "disposed");
            assert.equal(events.at(-1).code, "disposed");
            assert.ok(!events.some(event => event.code === "subscribed"));
            assert.deepEqual(ended.filter(e => e.stage === "subscription").map(e => e.outcome), ["cancelled"]);

            const broken = createSupportSignalRClient(hub(), (_member, listener) => {
              void listener();
              return () => { throw new Error("private-disposer"); };
            });
            assert.throws(() => broken.events.WalletChanged(() => broken.diagnostics.dispose()),
              typed("unsubscription_failed", "unsubscription"));
            assert.equal(broken.diagnostics.getSnapshot().state, "disposed");
            """);
    }

    /// <summary>Keeps the stage of each opened span and reports an invalid decoded notification only once.</summary>
    /// <returns>Assertions over the root cause and the linked terminal handler event.</returns>
    [Test]
    public async Task InvalidDecodedEventPreservesTheOuterSpanAndCountsOnlyOneFailure()
    {
        await Exercise("""
            const connection = hub();
            const failures = [], terminal = [];
            const client = createSupportSignalRClient(connection, undefined, {
              onFailure(e) { failures.push(e); },
              telemetry: {
                observe() {},
                start(operation) {
                  return { run: action => action(), end: event => terminal.push([operation.stage, event]) };
                }
              }
            });
            client.events.WalletChanged(() => { throw new ValioSignalRInvalidEventError(); });
            await assert.rejects(connection.named("WalletChanged")[0](), typed("invalid_event", "event-validation"));
            assert.equal(failures.length, 1);
            assert.equal(client.diagnostics.getSnapshot().failures, 1);
            assert.equal(client.diagnostics.getSnapshot().lastFailure, failures[0]);
            assert.equal(failures[0].code, "invalid_event");
            for (const [stage, event] of terminal) assert.equal(event.stage, stage);
            const handler = terminal.find(([stage]) => stage === "event")[1];
            assert.equal(handler.code, "handler_failed");
            assert.equal(handler.causeCode, failures[0].code);
            assert.equal(handler.causeStage, failures[0].stage);
            assert.equal(handler.causeSequence, failures[0].sequence);
            client.diagnostics.dispose();
            """);
    }

    /// <summary>Distinguishes command writes, RPC results, local validation and concurrent remote failures.</summary>
    /// <returns>Completion after accounting and observer isolation assertions run in Node.</returns>
    [Test]
    public async Task CallsPreserveRootFailureAndAccountForOutOfOrderResults()
    {
        await Exercise("""
            const connection = hub();
            const events = [], failures = [], calls = [], spans = [];
            const a = deferred(), b = deferred();
            connection.invoke = (method, ...args) => { calls.push([method, ...args]); return calls.length === 1 ? a.promise : b.promise; };
            connection.send = async (method, ...args) => { calls.push(["send", method, ...args]); };
            const observer = createSupportSignalRDiagnostics({
              validateArguments: (name, args) => !args.includes("private-invalid"),
              validateResult: (name, value) => name !== "SubscribeTicket" || value?.succeeded === true,
              onFailure: event => failures.push(event),
              telemetry: {
                start: operation => ({
                  run(action) { action(); action(); throw new Error("broken instrumentation"); },
                  end(event) { spans.push(event); throw new Error("observer error"); }
                }),
                observe: () => { throw new Error("observer offline"); }
              }
            });
            const client = createSupportSignalRClient(connection, undefined, observer);
            observer.onDiagnostic(e => events.push(e));
            assert.equal(client.send.SubscribeTicket, undefined);
            await assert.rejects(client.methods.SubscribeTicket("private-invalid"), typed("invalid_arguments"));
            assert.equal(calls.length, 0);
            assert.equal(observer.getSnapshot().invocations, 0);
            const first = client.methods.SubscribeTicket("private-A");
            const second = client.methods.SubscribeTicket("private-B");
            assert.equal(observer.getSnapshot().inFlight, 2);
            b.resolve({ succeeded: false });
            await assert.rejects(second, error => {
              assert.equal(error.diagnostic, failures.at(-1));
              return typed("invalid_result", "result-validation")(error);
            });
            const pending = observer.getSnapshot();
            assert.equal(pending.inFlight, 1);
            assert.equal(pending.failures, 2);
            assert.equal(pending.lastEvent.code, "invocation_failed");
            assert.equal(pending.lastEvent.causeSequence, pending.lastFailure.sequence);
            assert.equal(pending.lastEvent.causeStage, "result-validation");
            assert.equal(pending.lastFailure.code, "invalid_result");
            const expected = { succeeded: true };
            a.resolve(expected);
            assert.equal(await first, expected);
            const starts = events.filter(e => e.code === "invocation_started");
            assert.equal(pending.lastEvent.operationSequence, starts[1].sequence);
            assert.equal(observer.getSnapshot().lastEvent.operationSequence, starts[0].sequence);
            assert.equal(observer.getSnapshot().inFlight, 0);
            assert.equal(observer.getSnapshot().invocations, 2);
            await client.send.Heartbeat();
            assert.deepEqual(calls, [["SubscribeTicket","private-A"], ["SubscribeTicket","private-B"], ["send", "Heartbeat"]]);
            assert.equal(observer.getSnapshot().lastEvent.code, "message_sent");
            assert.equal(observer.getSnapshot().invocations, 2);
            assert.equal(spans.filter(e => e.stage === "invocation").length, 2);
            assert.ok(!JSON.stringify(events).includes("private-"));
            const statuses = [
              [new Error(), "invocation_failed"], [Object.assign(new Error(), { statusCode: 403 }), "forbidden"],
              [Object.assign(new Error(), { name: "HubException" }), "hub_error"],
              [Object.assign(new Error(), { name: "TimeoutError" }), "timeout"],
              [Object.assign(new Error(), { name: "AbortError" }), "cancelled"]
            ];
            for (const [cause, code] of statuses) {
              connection.invoke = () => { throw cause; };
              await assert.rejects(client.methods.Heartbeat(), error => {
                assert.equal(error.cause, cause);
                return typed(code, "invocation")(error);
              });
            }
            assert.equal(observer.getSnapshot().failures, 6);
            assert.equal(observer.getSnapshot().inFlight, 0);
            assert.equal(observer.getSnapshot().lastEvent.outcome, "cancelled");
            connection.send = () => Promise.reject(new Error("write rejected"));
            await assert.rejects(client.send.Heartbeat(), typed("send_failed"));
            connection.state = "Disconnected";
            await assert.rejects(client.methods.Heartbeat(), typed("not_connected"));
            await assert.rejects(client.send.Heartbeat(), typed("not_connected"));
            assert.equal(observer.getSnapshot().inFlight, 0);
            """);
    }

    /// <summary>Confines W3C propagation to the matching call and preserves protocol, logger and frame contents.</summary>
    /// <returns>Completion after the official JSON codec has processed both valid and malformed frames.</returns>
    [Test]
    public async Task ProtocolKeepsTheWireAndDoesNotCountControlTraffic()
    {
        await Exercise("""
            const { MessageType, JsonHubProtocol, NullLogger } = require("@microsoft/signalr");
            const events = [], failures = [], frames = [];
            const traceparent = "00-0123456789abcdef0123456789abcdef-1234567890abcdef-01";
            let header = traceparent;
            const observer = createSupportSignalRDiagnostics({
              telemetry: {
                observe(event) { events.push(event); },
                start(operation) {
                  return { run: action => action(), traceparent: () => header, end() {} };
                }
              },
              onFailure(event) { failures.push(event); }
            });
            const native = new JsonHubProtocol();
            const protocol = observer.protocol(native);
            assert.equal(protocol.version, native.version);
            assert.equal(protocol.transferFormat, native.transferFormat);
            assert.equal(protocol.name, native.name);
            const ping = { type: MessageType.Ping };
            const heartbeat = native.writeMessage(ping);
            assert.equal(protocol.writeMessage(ping), heartbeat);
            assert.deepEqual(protocol.parseMessages(heartbeat, NullLogger.instance), [ping]);
            assert.equal(events.length, 0);
            const connection = hub();
            const client = createSupportSignalRClient(connection, undefined, observer);
            let customHeaders = { extra: "private-marker" }, target;
            connection.invoke = async (method, ...args) => {
              const message = {
                type: MessageType.Invocation, invocationId: "private-invocation", target: target || method,
                arguments: args, headers: customHeaders,
              };
              const value = protocol.writeMessage(message);
              assert.equal(message.headers, customHeaders);
              frames.push(native.parseMessages(value, NullLogger.instance)[0]);
              return { succeeded: true };
            };
            await client.methods.SubscribeTicket("private-ticket");
            assert.equal(frames[0].headers.traceparent, traceparent);
            assert.equal(frames[0].headers.extra, "private-marker");
            assert.equal(customHeaders.traceparent, undefined);
            assert.deepEqual(frames[0].arguments, ["private-ticket"]);
            assert.equal(frames[0].target, "SubscribeTicket");
            customHeaders = { TraceParent: "preserved" };
            await client.methods.Heartbeat();
            assert.deepEqual(frames[1].headers, customHeaders);
            customHeaders = {};
            target = "private-unrelated-target";
            await client.methods.Heartbeat();
            assert.equal(frames[2].headers.traceparent, undefined);
            target = undefined;
            header = "00-" + "0".repeat(32) + "-" + "1".repeat(16) + "-01";
            await client.methods.Heartbeat();
            assert.equal(frames[3].headers.traceparent, undefined);
            const incoming = native.writeMessage(frames[2]) + heartbeat + native.writeMessage(frames[0]);
            assert.deepEqual(protocol.parseMessages(incoming, NullLogger.instance),
              native.parseMessages(incoming, NullLogger.instance));
            assert.equal(events.filter(e => e.code === "message_received").length, 2);
            assert.equal(events.filter(e => e.code === "message_deserialized").length, 1);
            const cyclic = {}; cyclic.self = cyclic;
            await assert.rejects(client.methods.SubscribeTicket(cyclic), error => {
              assert.ok(error.cause instanceof TypeError);
              assert.equal(error.diagnostic, failures[0]);
              return typed("serialization_failed", "serialization")(error);
            });
            assert.equal(observer.getSnapshot().lastFailure.code, "serialization_failed");
            assert.equal(observer.getSnapshot().lastEvent.causeSequence, failures[0].sequence);
            assert.equal(observer.getSnapshot().inFlight, 0);
            assert.throws(() => protocol.parseMessages("{private-frame}\x1e", NullLogger.instance),
              typed("deserialization_failed", "deserialization"));
            assert.deepEqual(failures.map(e => e.code), ["serialization_failed", "deserialization_failed"]);
            assert.equal(observer.getSnapshot().failures, 2);
            assert.ok(!JSON.stringify(events).includes("private-"));
            observer.dispose();
            const count = events.length;
            const original = native.writeMessage(frames[0]);
            assert.equal(protocol.writeMessage(frames[0]), original);
            assert.deepEqual(protocol.parseMessages(original, NullLogger.instance), [frames[0]]);
            assert.equal(events.length, count);
            """);
    }

    /// <summary>Uses the protocol completion shape to distinguish remote rejections from local errors with identical messages.</summary>
    /// <returns>Completion after two concurrent invocations, an unmatched reply and reuse of a released native ID.</returns>
    [Test]
    public async Task RemoteRejectionsStayCorrelatedWhenMultipleCallsFinishOutOfOrder()
    {
        await Exercise("""
            const { MessageType, JsonHubProtocol, NullLogger } = require("@microsoft/signalr");
            const events = [], calls = [];
            const observer = createSupportSignalRDiagnostics({ onValioDiagnostic(event) { events.push(event); } });
            const protocol = observer.protocol(new JsonHubProtocol());
            function finish(invocationId, fields) {
              const frame = { type: MessageType.Completion, invocationId, ...fields };
              protocol.parseMessages(new JsonHubProtocol().writeMessage(frame), NullLogger.instance);
            }
            const connection = hub();
            connection.invoke = (target, ...args) => {
              const call = deferred();
              calls.push(call);
              const invocationId = calls.length === 2 ? "private-B" : "private-A";
              protocol.writeMessage({ type: MessageType.Invocation, invocationId, target, arguments: args });
              return call.promise;
            };
            const client = createSupportSignalRClient(connection, undefined, observer);
            const first = client.methods.Heartbeat();
            const second = client.methods.SubscribeTicket("private-ticket");
            const error = "private-message";
            finish("private-B", { error });
            calls[1].reject(new Error(error));
            await assert.rejects(second, typed("hub_error", "invocation"));
            assert.equal(observer.getSnapshot().lastFailure.member, "SubscribeTicket");
            finish("private-unknown", { error });
            calls[0].reject(new Error(error));
            await assert.rejects(first, typed("invocation_failed", "invocation"));
            finish("private-A", { error });
            const third = client.methods.Heartbeat();
            finish("private-A", { result: null });
            calls[2].resolve(undefined);
            await third;
            const inbound = events.filter(e => e.code === "message_received");
            const start = events.filter(e => e.code === "invocation_started");
            assert.deepEqual(inbound.map(e => e.operationSequence), [start[1].sequence, undefined, undefined, start[2].sequence]);
            assert.deepEqual(inbound.map(e => e.member), ["SubscribeTicket", undefined, undefined, "Heartbeat"]);
            assert.ok(!JSON.stringify(events).includes("private-"));
            assert.equal(observer.getSnapshot().inFlight, 0);
            assert.equal(observer.getSnapshot().invocations, 3);
            observer.dispose();
            """);
    }

    /// <summary>Generates the real multi-hub SDK and executes a deterministic asynchronous scenario to completion.</summary>
    /// <param name="scenario">JavaScript statements executed with the generated factories and the isolated transport double.</param>
    /// <returns>A task completed after Node reports success including asynchronous observer cleanup.</returns>
    private static async Task Exercise(string scenario)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("SignalR/support.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { SignalRDiagnostics = true });
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { createSupportSignalRClient, createSupportSignalRDiagnostics } =
              require(path.join(root, "signalr/supportSignalR.js"));
            const { createNotificationsSignalRClient } = require(path.join(root, "signalr/notificationsSignalR.js"));
            const { ValioSignalRError, ValioSignalRInvalidEventError } =
              require(path.join(root, "runtime/signalr-diagnostics.js"));
            function typed(code, stage) {
              return error => {
                assert.ok(error instanceof ValioSignalRError, "typed failure was required");
                assert.equal(error.code, code);
                if (stage !== undefined) assert.equal(error.stage, stage);
                return true;
              }
            }
            function deferred() {
              let resolve, reject;
              const promise = new Promise((ok, fail) => { resolve = ok; reject = fail; });
              return { promise, resolve, reject };
            }
            function hub() {
              const registrations = { close: 0, reconnecting: 0, reconnected: 0 };
              const callbacks = {}, listeners = new Map();
              return {
                registrations, callbacks,
                onclose(fn) { registrations.close++; callbacks.close = fn; },
                onreconnecting(fn) { registrations.reconnecting++; callbacks.reconnecting = fn; },
                onreconnected(fn) { registrations.reconnected++; callbacks.reconnected = fn; },
                on(name, fn) {
                  if (!listeners.has(name)) listeners.set(name, new Set());
                  listeners.get(name).add(fn);
                },
                off(name, fn) { listeners.get(name)?.delete(fn); },
                named(name) { return [...(listeners.get(name) || [])]; },
                async invoke() {}, async send() {}
              };
            }
            (async () => {
              {{scenario}}
              await new Promise(resolve => setImmediate(resolve));
              console.log("SignalR scenario completed");
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@microsoft/signalr");
        output.Should().Contain("SignalR scenario completed");
    }
}
