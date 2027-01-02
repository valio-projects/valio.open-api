import { deepEqual, equal, ok, rejects } from "node:assert/strict";
import { HubConnectionBuilder, HttpTransportType, JsonHubProtocol, LogLevel } from "@microsoft/signalr";
import { TracerProvider } from "@opentelemetry/sdk-trace";
import {
    createSupportSignalRClient, createSupportSignalRDiagnostics, createValioSignalRTelemetry,
    supportHubPath, ValioSignalRError, type ValioSignalRDiagnostic, type ValioSignalRTelemetry
} from "./generated";

async function main() {
    const origin = process.argv[2];
    if (!origin) throw new Error("Missing probe origin");
    const url = new URL(supportHubPath, origin).href;
    const provider = new TracerProvider({});
    const events: ValioSignalRDiagnostic[] = [];
    const spans: string[] = [];
    const bridge = createValioSignalRTelemetry({
        tracer: provider.getTracer("signalr-round-trip"),
        log: event => events.push(event),
    });
    const telemetry: ValioSignalRTelemetry = {
        observe: bridge.observe,
        start(operation) {
            const span = bridge.start(operation);
            if (operation.stage === "invocation") {
                const parent = span?.traceparent?.();
                if (parent) spans.push(parent);
            }
            return span;
        }
    };
    const diagnostics = createSupportSignalRDiagnostics({ telemetry });
    const connection = new HubConnectionBuilder()
        .withUrl(url, { transport: HttpTransportType.LongPolling })
        .configureLogging(LogLevel.None)
        .withHubProtocol(diagnostics.protocol(new JsonHubProtocol()))
        .build();
    const client = createSupportSignalRClient(connection, undefined, diagnostics);
    const repeated: (number | null)[] = [];
    const observe = (_message: object, attempt: number | null) => { repeated.push(attempt); };
    const removeFirst = client.events.SupportChanged(observe);
    const removeSecond = client.events.SupportChanged(observe);
    const retained: [string, number | null][] = [];
    const removed: (number | null)[] = [];
    const unsubscribe = client.events.SupportChanged((_message, attempt) => removed.push(attempt));
    const unsubscribeRetained = client.events.SupportChanged((message, attempt) => retained.push([message.visibleSequence, attempt]));
    const heartbeat = new Promise<void>(resolve => { client.events.WalletChanged(resolve); });
    const ticket = "23d74627-be7d-408e-9bf5-77a21e9f6b28";
    try {
        await diagnostics.start(() => connection.start());
        await rejects(client.methods.SubscribeTicket("private-malformed-value"),
            (error: unknown) => error instanceof ValioSignalRError &&
                error.code === "invalid_arguments" && error.diagnostic.argumentIndex === 0);
        equal(diagnostics.getSnapshot().invocations, 0);
        deepEqual(await client.methods.SubscribeTicket(ticket), { succeeded: true });
        deepEqual(retained, [["9007199254740993", null]]);
        deepEqual(removed, [null]);

        deepEqual(repeated, [null, null]);
        removeFirst();
        removeFirst();
        unsubscribe();
        deepEqual(await client.methods.SubscribeTicket(ticket), { succeeded: true });
        await client.methods.Heartbeat();
        await heartbeat;
        equal(retained.length, 2);
        equal(removed.length, 1);
        deepEqual(repeated, [null, null, null]);
        equal(diagnostics.getSnapshot().inFlight, 0);
        equal(diagnostics.getSnapshot().invocations, 3);
        equal(events.filter(event => event.code === "invocation_completed").length, 3);
        equal(events.filter(event => event.code === "message_serialized").length, 3);
        ok(events.some(event => event.code === "message_deserialized"));
        ok(!JSON.stringify(events).includes(ticket));
        await rejects(client.methods.SubscribeTicket("00000000-0000-0000-0000-000000000000"),
            (error: unknown) => error instanceof ValioSignalRError && error.code === "hub_error");
        const rejected = diagnostics.getSnapshot().lastFailure;
        equal(rejected?.stage, "invocation");
        equal(rejected?.member, "SubscribeTicket");
        ok(events.some(e => e.code === "message_received" && e.operationSequence === rejected?.operationSequence));
        ok(!JSON.stringify(events).includes("private-"));
        equal(diagnostics.getSnapshot().failures, 2);
        equal(diagnostics.getSnapshot().invocations, 4);
        equal(new Set(spans).size, 4);

        await diagnostics.stop(() => connection.stop());
        await diagnostics.start(() => connection.start());
        equal(diagnostics.getSnapshot().connections, 2);
        equal(diagnostics.getSnapshot().lastEvent?.code, "reconnected");
        const delivered = new Promise<void>(resolve => { client.events.WalletChanged(resolve); });
        // send() completes before the server may have acted. Wait for the application's own delivery signal.
        await client.send.Heartbeat();
        await delivered;
        equal(events.filter(event => event.code === "message_sent").length, 1);
        equal(diagnostics.getSnapshot().invocations, 4);
        // Only the parent probe sees the trace context. It compares each pair against the server activities.
        process.stdout.write(spans.join("\n") + "\n");
    } finally {
        removeSecond();
        unsubscribeRetained();
        await diagnostics.stop(() => connection.stop());
        diagnostics.dispose();
        equal(diagnostics.getSnapshot().state, "disposed");
        equal(diagnostics.getSnapshot().subscriptions, 0);
        await provider.shutdown();
    }
}

void main().catch(error => { console.error(error); process.exitCode = 1; });
