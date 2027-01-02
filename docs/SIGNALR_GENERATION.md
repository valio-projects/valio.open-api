# Generate ASP.NET Core SignalR contracts

Put the hub surface in an OpenAPI 3.1 document under the `x-valio-signalr` extension. Reference its
`components.schemas` for DTOs and enums. A SignalR-only document can use `"paths": {}`. An existing
OpenAPI document can describe its HTTP operations and hubs together.

```json
{
  "openapi": "3.1.0",
  "info": { "title": "Support", "version": "1.0.0" },
  "paths": {},
  "components": {
    "schemas": {
      "RealtimeResult": {
        "type": "object",
        "required": ["succeeded"],
        "properties": { "succeeded": { "type": "boolean" } }
      },
      "SupportChanged": {
        "type": "object",
        "required": ["visibleSequence"],
        "properties": { "visibleSequence": { "type": "string" } }
      }
    }
  },
  "x-valio-signalr": {
    "hubs": [
      {
        "name": "Support",
        "path": "/hubs/support",
        "methods": [
          {
            "name": "SubscribeTicket",
            "parameters": [{ "name": "ticketId", "schema": { "type": "string", "format": "uuid" } }],
            "result": { "$ref": "#/components/schemas/RealtimeResult" }
          }
        ],
        "events": [
          {
            "name": "SupportChanged",
            "parameters": [{ "name": "message", "schema": { "$ref": "#/components/schemas/SupportChanged" } }]
          },
          { "name": "WalletChanged" }
        ]
      }
    ]
  }
}
```

Use unique PascalCase alphanumeric hub and method names. Event names start with an ASCII letter and
keep their declared casing in generated subscriptions and server proxies. Names within each direction
are checked for duplicates without regard to case. Use a literal rooted endpoint path and preserve
argument order. Omitting `result` declares a method that can be awaited without a
return value. Omitting `parameters` declares a zero-argument method or signal. Nullable arguments
are still positional and receive an explicit JSON null.

The TypeScript generator uses the same model and enum file settings as the HTTP generator. To preserve
values such as sequence numbers beyond JavaScript's safe integer range, declare them as JSON strings.
The JavaScript SignalR JSON protocol decodes numbers before a generated handler sees them. ValIO
rejects declared exact decimals and unrestricted 64-bit integers in hub signatures, including values
inside referenced models. With the default JavaScript number mapping, an integer counter can use
`format: int64` or `uint64` when its schema proves both bounds fit the safe range. For example,
`{"type":["integer","null"],"format":"int64","minimum":0,"maximum":9007199254740991}`
can represent an optional revision value. A required nullable field must still be sent as `null`
when there is no revision. The `exactJsonNumbers` profile keeps rejecting these numeric hub fields
because the SignalR JSON protocol cannot construct a `LosslessNumber` for them.

## Generate

Example `valio.config.json` with one profile for the server, one for the .NET client and one for the browser.

```json
{
  "projects": {
    "supportServer": {
      "language": "CSharp",
      "schema": "support.json",
      "namespace": "Generated.Support",
      "outputPath": "Server/Generated",
      "generateClients": false,
      "options": { "generateSignalRHubs": true },
      "namingConvention": { "properties": "PascalCase" }
    },
    "supportDotNetClient": {
      "language": "CSharp",
      "schema": "support.json",
      "namespace": "Generated.Support",
      "outputPath": "Client/Generated",
      "namingConvention": { "properties": "PascalCase" }
    },
    "supportBrowser": {
      "language": "TypeScript",
      "schema": "support.json",
      "outputPath": "web/generated"
    }
  }
}
```

```console
valio generate --config valio.config.json --projects supportServer supportDotNetClient supportBrowser
```

A models-only profile sets `generateClients: false` and leaves `generateSignalRHubs` at its default
`false`. The .NET client needs `Microsoft.AspNetCore.SignalR.Client`. The browser SDK uses the
types from `@microsoft/signalr` and accepts the application's existing connection.

## Use the generated hub and clients

The C# server profile generates `SupportHubBase : Hub<ISupportClientEvents>`. Implement the hub
methods on a concrete class and apply the service's access policy when mapping it.

```csharp
app.MapHub<SupportHub>(SupportHubBase.HubPath).RequireAuthorization("SupportRead");
```

In the application-owned implementation, `Clients.Caller.SupportChanged(message)` is a typed send.
The .NET SDK's `SupportSignalRClient` accepts a `HubConnection` and exposes the typed
`SubscribeTicket` call and the disposable `OnSupportChanged` registration.

```typescript
import { createSupportSignalRClient } from "./generated";

const support = createSupportSignalRClient(connection);
const unsubscribe = support.events.SupportChanged(message => refresh(message));
await support.methods.SubscribeTicket(ticketId);
unsubscribe();
```

Each event registration has its own listener. Registering the same callback twice produces two
notifications, and calling either unsubscribe function repeatedly leaves the other listener active.
An optional second argument to the factory accepts `(eventName, listener) => unsubscribe`.
A custom subscriber can validate the raw argument count and run generated model schemas before
dispatch. Register the handlers before starting the connection and restore any server-side groups
after reconnecting.

The service owns connection setup, URL selection (including BFF routes), authorization, reconnect,
and application behavior. The extension describes unary calls and server notifications using the
standard SignalR JSON protocol. Streaming, client return values, and reflection-based export from
existing hub classes are outside this profile.

See the [two-hub contract fixture](../tests/Fixtures/OpenApi/SignalR/support.json) for a typed RPC,
a multi-argument event and independent Inbox, Wallets, and Payments signals. The [round-trip probe](../samples/signalr-pipeline/README.md) generates both SDKs and exercises them against a local ASP.NET Core hub.

## Observe a TypeScript connection

Enable the features you need in the project's `options`. Each option defaults to off. Hubs are emitted only when the document declares them and the project generates clients.

```json
{
  "signalRDiagnostics": true,
  "signalRValidation": true,
  "validation": "zod4",
  "signalROpenTelemetry": true,
  "signalRFrameworks": ["react"]
}
```

| Option | Effect |
|---|---|
| `signalRDiagnostics` | Typed lifecycle, invocation, subscription and protocol observations, a stable snapshot and local exceptions. One-way methods also expose `send`. |
| `signalRValidation` | Generates one positional schema table per hub using Zod 3 or 4. Defaults to Zod 4 when omitted. Implies diagnostics. |
| `signalROpenTelemetry` | Imports `@opentelemetry/api` and supplies the optional trace and metric bridge. Implies diagnostics. |
| `signalRFrameworks` | Selects one binding or an array of `react`, `vue`, `angular`, `solid` or `svelte`. Only selected bindings are emitted. Implies diagnostics. |

```ts
import { HubConnectionBuilder, JsonHubProtocol, LogLevel } from "@microsoft/signalr";
import {
  createSupportSignalRClient, createSupportSignalRDiagnostics, supportHubPath,
  ValioSignalRError
} from "./generated";

const diagnostics = createSupportSignalRDiagnostics({
  onFailure: failure => reportFailure(failure),
  onStateChange: (state, previous) => showConnectionStatus(previous, state),
  onValioDiagnostic: event => recordLocally(event),
});
const connection = new HubConnectionBuilder()
  .withUrl(supportHubPath, { accessTokenFactory: readSessionToken })
  .configureLogging(LogLevel.None)
  .withHubProtocol(diagnostics.protocol(new JsonHubProtocol()))
  .withAutomaticReconnect()
  .build();
const client = createSupportSignalRClient(connection, undefined, diagnostics);
const unsubscribe = client.events.SupportChanged(message => refresh(message));

try {
  await diagnostics.start(() => connection.start());
  const result = await client.methods.SubscribeTicket(ticketId);
  updateScreen(result);
} catch (error) {
  if (!(error instanceof ValioSignalRError)) throw error;
  handleFailure(error.diagnostic);
}

// On teardown by the connection owner
unsubscribe();
try { await diagnostics.stop(() => connection.stop()); }
finally { diagnostics.dispose(); }
```

The connection owner chooses whether to use automatic reconnect or a manual backoff policy. The wrapper coalesces concurrent starts and stops and observes native reconnect callbacks. For an automatic reconnect, rejoin application groups before marking a view current. [ASP.NET Core group membership](https://learn.microsoft.com/en-us/aspnet/core/signalr/groups) is scoped to the connection. A hub notification can invalidate a query, but the committed HTTP result remains authoritative for a write. Keep a slower fallback read for missed events.

### State and ownership

- The initial state is `disconnected`. A wrapped start publishes `connecting`, then `connected` or a failure returning to `disconnected`. A later successful restart increments the connection count and reports `reconnected`. The attempt counter measures observed starts or reconnect cycles, not internal transport probes.
- `disconnecting` is an intentional stop. An unexpected close can be observed independently. A completion from an earlier generation cannot restore a stopped channel. `disposed` is terminal for that observer. Disposal releases owned listeners and leaves the native connection under the application's control.
- On a shared native connection each generated client owns its subscriptions. The underlying lifecycle callbacks fan out through a weakly keyed registration. Associate one diagnostics context with one generated client, and install the matching observer on the native protocol if you want wire detail. A protocol wrapper belongs to its connection. It cannot observe unrelated sockets.
- `getSnapshot()` returns the same frozen object until the next event. It contains `state`, `attempt`, `connections`, `subscriptions`, `notifications`, `invocations`, `inFlight`, `failures`, `lastEvent` and `lastFailure`. `getServerSnapshot()` is the initial value for hydration. `subscribe(listener)` and `onDiagnostic(listener)` return independent cleanup functions.
- `client.methods` awaits server invocation completion. `client.send` contains only methods with no declared result. It resolves on the native write. Use an application notification or receipt when server execution must be confirmed.
- A bare call to `connection.start()` does not expose a first-connect callback in the JavaScript client. Use `diagnostics.start` to include that attempt. Constructing a client around an already connected socket observes its current state.

### Validation and error context

Arguments are checked before dispatch. The generated schemas validate results and inbound notifications before returning them to the application. `validateArguments`, `validateResult` and `validateEvent` are additional synchronous guards for cross-field invariants. A false result or thrown error rejects the corresponding operation. Throw `ValioSignalRInvalidEventError` inside a decoder to identify an invalid application event. Set `eventFailure: "report"` when the consumer can drop the notification and recover with a read. Otherwise the registered listener rejects. In both cases the observer receives the failure.

`ValioSignalRError` carries `code`, `stage`, optional `statusCode`, a frozen `diagnostic` and a local, non-enumerable `cause`. A schema rejection may also include `argumentIndex`, or `expectedArity` and `receivedArity`. The index is zero-based. The schema message and its rejected value remain local. The runtime cannot reconstruct an HTTP status already discarded by an external transport.

Each start and finish shares an `operationSequence`. Overlapping calls can finish in any order. When a codec or result check already reported a failure, the terminal invocation links to it through `causeSequence`, `causeStage` and `causeCode`. Both boundaries finish their spans. `onFailure` and the snapshot's failure count apply to the original failure once. Cancellation is a separate outcome.

The protocol decorator observes serialization and parsing, skips keep-alives and links a completion frame to the pending invocation while it is in flight. A completion carrying an error can be classified as `hub_error` without inspecting its text. Unmatched frames never contribute an arbitrary member name. A new W3C `traceparent` is injected only into the corresponding invocation and preserves an existing parent. No token, connection ID, arguments, result or error text is stored in a snapshot.

The `onStateChange(state, previous, event)` callback receives the exact transition event even if another
listener starts a new operation before the first notification has drained. Dispatching a SignalR completion
does not wait for independent event listeners. Await the application's delivery condition separately.

A native automatic reconnect records a frozen `lastInterruption` snapshot. Its `causeCode`, optional HTTP `status`
and `operationSequence` identify the trigger and the subsequent `reconnected` or terminal event. These metadata
survive later messages. A deliberate stop and restart does not replace them. The trigger alone does not count
as a failed invocation or a terminal failure. A native close that exhausts retries has its own diagnostic.
When an HTTP status is available, the optional OpenTelemetry bridge records `http.response.status_code`
on the interrupting span event and preserves it in the local log. If recovery succeeds, the span ends
as `reconnected` without copying the failed poll's HTTP status to the successful result. Metric labels contain the bounded cause code and no HTTP status. It never uses the transport error message as a label.

### Framework bindings

| Framework | Binding | Lifetime |
|---|---|---|
| React | `useValioSignalR(diagnostics)` or `useValioSignalRSelector(diagnostics, select, equal?)` | React subscribes through `useSyncExternalStore`. A selector reuses the previous result on equality and has a separate hydration cache. |
| Vue | `useValioSignalRRef(diagnostics)` | A shallow readonly ref in an active effect scope. |
| Angular | `valioSignalRSignal(diagnostics, destroyRef?)` | A readonly signal bound to the injected or supplied `DestroyRef`. |
| Solid | `createValioSignalRSignal(diagnostics)` | Read `snapshot()`. Owner cleanup detaches the listener, or call `dispose()` outside an owner. |
| Svelte | `valioSignalRStore(diagnostics)` | A readable store with synchronous initial delivery and separate unsubscribe functions. No Svelte runtime import. |

Keep a single authoritative application session and one server cache. Views select connection state. A read cache can coalesce a burst of signals and reject stale versions. None of the bindings creates a connection, retries a write or establishes another cache.

### Traces, metrics and logs

Use `createValioSignalRTelemetry({ tracer, meter, log })` when the application supplies instruments or a logging sink. A client can override the default bridge through `telemetry`, including `telemetry: false`. The SDK never installs a global exporter. The JavaScript metrics are `valio.signalr.events`, `rpc.client.call.duration` and `valio.signalr.operation.duration`. Histogram units are seconds. Callback `durationMs` is in milliseconds. Operation and attempt numbers are excluded from metric labels. Do not send the local error cause to an exporter.

### .NET server and client

Set `generateSignalRHubs` and `signalRDiagnostics` in the C# profile. Set `signalROpenTelemetry` to emit the optional instrument bridge. The server-only profile can set `generateClients: false` and does not need the .NET client package.

```csharp
var filter = new SupportSignalRHubFilter(onValioDiagnostic: Observe);
builder.Services.AddSignalR()
    .AddHubOptions<SupportHub>(options => filter.Register(options));
```

Register a filter once for its corresponding hub. The generated filter observes connection hooks and hub invocations. It preserves the original application exception or cancellation and uses the existing server Activity when available. It cannot see pre-hub authorization failures, raw transport decode errors or proof that a client processed a notification. See the [C# client and server guide](../src/ValIO.Generators.CSharp/docs/signalr-diagnostics.md) for precise events and instrument names.
