# ValIO.Generators.FSharp

The **F#** generator plugin (`LanguageId = "fsharp"`). Generates records / discriminated unions and a
RestSharp-based client.

- HTTP client: RestSharp. Idiomatic discriminated unions. Options (e.g. `namespace`) — see `Options/`.

Model files import referenced model/enum modules explicitly and must be compiled in dependency order,
with enum modules before models. Generated API functions require
a `CancellationToken`; cancellation reaches `RestClient.ExecuteAsync`, including active requests.
Pass an application-owned `RestClient` configured with its interceptors/authenticator or an injected
`HttpClient`/`DelegatingHandler` pipeline for logging, dynamic headers and bounded refresh/retry.
Pass unescaped path and query values. For example, `"a/b"` is one path component and a literal
`"%2F"` becomes `"%252F"`. A simple path array such as `["a/b"; "x,y"]` becomes `a%2Fb,x%2Cy`.
Every occurrence of a placeholder receives the same encoded value. Header values use the original wire names without URL escaping.
Optional query arguments, headers and request bodies accept `None` to omit the value.
Generated enum cases expose their HTTP literal through `ToWireValue()`, including numeric codes.
JSON bodies still use the configured RestSharp serializer.

## Successful HTTP responses

The generated return type reflects body presence across the declared 2xx statuses.

- `Task<unit>` covers bodyless operations, including HEAD and responses limited to 204 or 205.
- `Task<T>` carries a typed body when every declared success has a payload.
- `Task<T option>` covers mixed success statuses. For example, a declared 200 with an integer body
  and a bodyless 202 return `Some 0` for a 200 containing zero and `None` for a 202.
  An exact status overrides `2XX`. A typed `2XX` range also allows bodyless 204 and 205.

For mixed operations the client sends the request once and selects the status before calling
RestSharp's decoder. An empty required body remains an error. When a typed response permits JSON
null, the outer option identifies body presence and the inner option represents the nullable value.
Incompatible successful payload schemas require an explicit result union and stop generation.

## HTTP transport diagnostics

The F# generator option `transportDiagnostics` defaults to `false`. With it disabled, HTTP failures
surface as `HttpRequestException` with the status when available. Enable the option to add
`api/ValioDiagnostics.fs` and a companion function for each generated operation.

```json
{
  "namespace": "Generated",
  "transportDiagnostics": true
}
```

In the consuming F# project, compile the diagnostics module before the API modules that use it.
For the [entry contract](../../tests/Fixtures/OpenApi/NativeClients/requests-3.1.json) the relevant
compile items are as follows.

```xml
<ItemGroup>
  <Compile Include="models/Entry.fs" />
  <Compile Include="api/ValioDiagnostics.fs" />
  <Compile Include="api/EntriesClient.fs" />
  <Compile Include="Program.fs" />
</ItemGroup>
```

The application supplies the configured `RestClient`. A companion such as `getEntryWithDiagnostics`
takes `ValioCallOptions` first. The ordinary `getEntry` uses `ValioCallOptions.Default` and retains
the same structured failures with no callback. A generated name collision can add a trailing
underscore to the companion.

```fsharp
open System
open System.Threading
open RestSharp
open Generated.Api.ValioDiagnostics
open Generated.Api.EntriesClient

let observe (d: ValioCallDiagnostic) =
    printfn "%s %s %s %s %s %A" d.OperationId d.Method d.Path d.Stage d.Code d.Status

let options = { OnValioDiagnostic = Some observe }

let tryGetEntry (client: RestClient) (key: string) (token: CancellationToken) = task {
    try
        let! entry = getEntryWithDiagnostics options client key (Some "open") None token
        return Some entry
    with
    | :? ValioCallException as error
        when error.Diagnostic.Stage = "http" && error.Diagnostic.Status = Some 404 ->
        return None
}

let getWithoutObserver (client: RestClient) (token: CancellationToken) =
    getEntry client "a/b" None None token

let cancellationCode (error: OperationCanceledException) =
    tryGetCallDiagnostic error |> Option.map (fun d -> d.Code)
```

The example treats a 404 as an absent entry. Other failures propagate. A caller cancellation
keeps the original `OperationCanceledException`, token and canceled task. The runtime attempts
to attach metadata to the exception's `Data`. `tryGetCallDiagnostic` also accepts a
`ValioCallException` and returns `None` for exceptions without an attached observation.
Use the diagnostic alone for logging. A native cause, request object or exception text can
contain a resolved URL, credentials or body data.

### Reading the callback

| `Stage` | `Code` | What the client observed |
|---|---|---|
| `request-validation` | `request_validation_failed` | A generated input guard rejected an argument. |
| `request-serialization` | `request_serialization_failed` | Formatting or serialization failed before dispatch. |
| `transport` | `request_sent`, `transport_failed`, `cancelled`, `timeout` | RestSharp reached dispatch or classified a transport failure. |
| `response-receive` | `response_received`, `response_receive_failed` | A valid HTTP status arrived or the transport reported an invalid or incomplete response. |
| `http` | `http_error` | The response had a non-success status. |
| `response-json` | `invalid_json` | A JSON parser rejected malformed content. |
| `response-validation` | `response_validation_failed` | A required body was empty or null, or a typed decoder rejected valid JSON. |
| `response-processing` | `response_processing_failed` | Another response step failed, such as a custom interceptor. |

`response_received` precedes body checks. A successful call normally emits `request_sent` and
`response_received`. A later failure produces its own observation. Count that failure once if
the application also catches the exception. A pre-canceled call can skip dispatch altogether.
The callback runs synchronously. It can be shared across concurrent calls, and exceptions
from the callback are ignored.

`Path` is the template. `Status`, `RequestId`, `ResponseId`, `TraceId` and `RetryAfterSeconds`
are options. Correlation uses validated UUIDs from `X-Request-Id` and `X-Response-Id` and a
nonzero hexadecimal trace ID from `X-Trace-Id` or `traceparent`. A valid `Retry-After` delay or
HTTP date becomes a nonnegative delay in whole seconds. A timeout after response headers
can include a status. Retry policy belongs to the application.

RestSharp 111 or later supplies the request-level interceptors. They observe the exchange
visible to RestSharp, including the final response from retries inside an injected handler.
The extra .NET receive-error classification uses `NET8_0_OR_GREATER`. JSON error
classification depends on the configured codec exposing a `JsonException`. Generated response
guards cover body presence and typed decoding. They provide no full JSON Schema validator.

### Application metrics

The option provides a callback. The application owns any instruments, listeners and exporters.
For example, the following application-defined counter counts observations, so a successful call
can increment it twice. Keep request IDs, trace IDs, URLs and argument values out of the labels.

```fsharp
open System.Collections.Generic
open System.Diagnostics.Metrics

let observeWithMetrics (meter: Meter) =
    let counter = meter.CreateCounter<int64>("entries.http.observations", "{event}")
    let count (d: ValioCallDiagnostic) =
        counter.Add(1L,
            KeyValuePair<string, obj>("operation", box d.OperationId),
            KeyValuePair<string, obj>("stage", box d.Stage),
            KeyValuePair<string, obj>("code", box d.Code))
    { OnValioDiagnostic = Some count }
```

Create these options once with an application-owned meter and reuse them across operations.
The [F# integration example](../../tests/ValIO.Generators.FSharp.Tests/Integration/FSharpTransportDiagnosticsTests.cs)
includes late timeouts, in-flight cancellation and an observer that throws.

## Native integration and limits

Native model tests use `VALIO_FSHARP_FSI` (an FSI executable or SDK `fsi.dll`). Client execution also
requires `VALIO_RESTSHARP_ASSEMBLY` pointing to a real RestSharp assembly. The integration consumer
checks typed collections, injected refresh/retry handlers and pre-send/in-flight cancellation.
Missing opt-in variables skip the corresponding gate; invalid configured paths fail it.

Discriminated unions provide a model representation; they do not by themselves validate exact `oneOf`
matches. Applications must configure JSON codecs for F# options/unions. Mixed typed/bodyless success
responses and multipart/form serialization still require separate generator work.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).

### RestSharp path and trace boundaries

The generated client checks the assembled route before dispatch. It rejects standalone
`.` and `..` path segments. `System.Uri` decodes `%2E`, so a dot inside an exploded
label array item would silently split the item. These inputs produce an `ArgumentException`
before transport, classified as `request_serialization_failed` when observation is enabled.
Dots in ordinary strings such as `book.1` and non-exploded arrays are still valid.
Trace correlation ignores a `traceparent` with version `ff` or an all-zero trace or parent ID.
