# HTTP diagnostics in generated SDKs

Set `"transportDiagnostics": true` in the **language project's** `options`. Generation is opt-in. The option enables observation for the selected HTTP implementation. It does not configure an exporter, attach credentials, insert retries or select a business policy. SignalR uses independent [hub settings](SIGNALR_GENERATION.md).

## Choose a boundary

| Target | Integration point | Scope and limitations |
|---|---|---|
| [TypeScript](../src/ValIO.Generators.TypeScript/README.md) | `onValioDiagnostic`, `ValioCallError.diagnostic`, optional `transportOpenTelemetry` | Fetch, Next.js, SolidStart, Axios, Ky, Got, OFetch, Undici and Angular HttpClient (RxJS or Promise). The generated client observes the stages exposed by the selected transport. |
| [C#](../src/ValIO.Generators.CSharp/README.md) | Diagnostic callback and typed exceptions, separate tracing and metrics options | HttpClient and generated codecs. Timeouts, cancellation and HTTP status have distinct handling. Use the application's configured client and handler chain. |
| [F#](../src/ValIO.Generators.FSharp/README.md) | `ValioCallOptions` and `*WithDiagnostics` | RestSharp owns serialization. Include the diagnostics file before generated API modules in the project. |
| [Java](../src/ValIO.Generators.Java/README.md) | Constructor observer and `diagnostic()` on typed failures | Native cause chains are preserved. Inspect the error category and HTTP status rather than parsing the exception text. |
| [Kotlin](../src/ValIO.Generators.Kotlin/README.md) | `onValioDiagnostic` and typed failure metadata | Coroutine cancellation keeps its native control flow. A missing optional nullable body is omitted. A required nullable body can carry JSON null. |
| [Python](../src/ValIO.Generators.Python/README.md) | `on_valio_diagnostic` and `valio_failure(error)` | Both sync and async HTTPX clients accept a synchronous observer. Native exceptions stay available to the caller. |
| [PHP](../src/ValIO.Generators.Php/README.md) | `onValioDiagnostic` on the generated Guzzle client | Guzzle transfer statistics, headers, PSR-7 responses and native exceptions. The caller parses a returned response body. |
| [Ruby](../src/ValIO.Generators.Ruby/README.md) | `on_valio_diagnostic:` on a Faraday service | Transport and response events follow Faraday's actual middleware behavior. |
| [Swift](../src/ValIO.Generators.Swift/README.md) | `onValioDiagnostic` in a URLSession client | Generated request and response conversion with native URLSession errors. |
| [Dart](../src/ValIO.Generators.Dart/README.md) | `onValioDiagnostic` for Dio | Configure the HTTP adapter and transformer before the first observed call. A returned stream remains owned by the caller. |
| [Rust](../src/ValIO.Generators.Rust/README.md) | `*_with_diagnostics` with a Reqwest observer | Serde reports invalid JSON separately from type conversion. Dropping an in-flight future reports cancellation once it reaches transport or body reception. |
| [C++](../src/ValIO.Generators.Cpp/README.md) | `ValIO::HttpConfig::OnValioDiagnostic` in the standard runtime | Synchronous and asynchronous calls queue observations until the transport lock has been released. |
| [Unreal Engine](../src/ValIO.Generators.Cpp/README.md) | HTTP telemetry hook in the Unreal runtime | The option selects the same hook as `emitHttpTelemetry`. Enabling both still emits once. The native HTTP span ends before generated typed validation. |
| [GDScript](../src/ValIO.Generators.GDScript/README.md) | `transport_diagnostic` signal on the client | Use a matching addon and connect the signal before a direct or grouped HTTP call. |

A provider may perform several operations behind a single callback. For example, Guzzle reports a completed transfer through `on_stats`. In an Axios client, replacing the whole adapter or transformation chain can also replace the observation point. A diagnostic marks the SDK's visible boundary. It is not proof of TCP delivery or successful application of a command.

## TypeScript profile

```json
{
  "transports": ["axios", "fetch"],
  "validation": "zod4",
  "transportDiagnostics": true,
  "throwOnResponseParseError": true,
  "transportOpenTelemetry": true
}
```

`axiosDiagnostics` continues to select only the Axios client. `transportDiagnostics` enables all selected transports. `transportOpenTelemetry` enables their diagnostics and generates the bridge that imports `@opentelemetry/api`. Omit it if you already instrument the call in the application. Neither flag installs a global interceptor.

```ts
import {
  createValioHttpTelemetry, ValioCallError,
  type ValioCallDiagnostic, type ValioCallOptions
} from "./generated";

const observe = createValioHttpTelemetry({
  log: event => console.info(event.stage, event.code, event.status)
});

const options: ValioCallOptions = {
  onValioDiagnostic(event: ValioCallDiagnostic) {
    observe(event);
    if (event.code === "timeout") showTransportWarning(event.operationId);
  }
};

function describe(error: unknown) {
  if (!(error instanceof ValioCallError)) throw error;
  const { operationId, stage, code, status, attempt, elapsedMs, retryAfterSeconds } = error.diagnostic;
  return { operationId, stage, code, status, attempt, elapsedMs, retryAfterSeconds };
}
```

Use this observer in the operation's generated options. The application's callback replaces the default bridge for this invocation. Calling the bridge explicitly inside the callback, as above, retains both behaviors. Omitting the callback selects the generated default. An empty callback suppresses the default for this call. `tracer: false` or `meter: false` disables one instrument. Configure providers, resource attributes, sampling and exporters in the host.

- `valio.http.events` counts observed events. `valio.http.response.elapsed` records seconds from entering the operation until response headers, including earlier observed attempts.
- The bridge records internal diagnostic spans for observed events. A separate transport instrumentation may own the network span. Keep one owner for propagation and retries.
- Labels are the route template, stage, code and valid status. Identifiers, URLs with actual parameters, request bodies and exception messages are excluded from the generated logging projection.

## Failure handling

1. A failure at request validation or serialization can be corrected before dispatch. `attempt` is zero until an observed send. Check whether a previous attempt already reached the server.
2. An interceptor can reject before dispatch or after a response. Do not retry a command solely because an interceptor failed.
3. Network timeout, connection loss or cancellation can leave a command outcome unknown. Reconcile against a receipt or authoritative read using the same operation identity. Retrying a read should respect the caller's lifetime and a bounded retry policy.
4. A declared HTTP error may be an ordinary typed result. An error diagnostic is not a request for the SDK to throw or replay the operation. Malformed JSON or an unexpected response schema can be a second, more specific event for that status.
5. Validation and envelope verification are separate. A valid UUID in `X-Request-Id` alone does not establish that the reply belongs to the expected operation. Compare route, status, correlation identifiers and an application version or receipt when required.

The TypeScript helper `valioRetryAfterSeconds(after, date?)` accepts non-negative safe integral seconds or an HTTP date in canonical IMF-fixdate form. It prefers a valid server `Date`, falls back to the local clock for an absolute date and clamps elapsed delays to zero. Invalid values return `undefined`. Apply the result through your own retry policy.

Use approved diagnostic fields for logging. A native error, `cause`, `InnerException`, raw validator issue, HTTP object or returned payload can include private data. Preserve these objects locally for handling and debugging. Avoid unbounded metric labels such as request IDs, trace IDs, player IDs or connection IDs.
