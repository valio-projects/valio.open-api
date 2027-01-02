# ValIO.Generators.CSharp

The **C#** generator plugin (`LanguageId = "csharp"`). Generates class models and a typed
`HttpClient` client using `System.Text.Json`.

- HTTP client: `HttpClient`. Serialization: System.Text.Json.
- Options (e.g. `namespace`, model type, accessors, validation attributes) — see `Options/`.

Layout: `*GeneratorPlugin.cs` (entry point), `Steps/`, `Ast/` (nodes, builders, renderers), `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).

## HTTP transport diagnostics

Set `transportDiagnostics` in the C# generator options. It defaults to `false`. The following profile also enables structured schema errors and response metadata so both are available in the examples.

```json
{
  "namespace": "Generated.Contracts",
  "transportDiagnostics": true,
  "detailedValidation": true,
  "generateResponseMetadata": true
}
```

Attach the observer to the concrete client. The [HTTP integration example](../../tests/ValIO.Generators.CSharp.Tests/CSharpGeneratedCompilationTests.TransportDiagnostics.cs) uses an `Orders` client with `Read(string, string, CancellationToken)`. Supply the application's configured `HttpClient` with its base address. Pass unescaped parameter values. For example, `a/b` occupies one path component as `a%2Fb`. A simple path array such as `["a/b", "x,y"]` becomes `a%2Fb,x%2Cy` at each occurrence of its placeholder.

```csharp
using Generated.Contracts;

var api = new Orders(http)
{
    OnValioDiagnostic = d => Console.WriteLine(
        $"{d.OperationId} {d.Method} {d.Path} {d.Stage} {d.Code} {d.Status}")
};

try
{
    var value = await api.Read("a/b", "open", cancellationToken);
}
catch (ValioCallCanceledException) when (cancellationToken.IsCancellationRequested)
{
    throw;
}
catch (ValioCallException error) when (error.InnerException is ApiValidationException validation)
{
    foreach (var issue in validation.Issues)
        Console.WriteLine($"{issue.Path} {issue.Code}");
    throw;
}
```

Each invocation owns its diagnostic state. The callback runs synchronously and concurrent operations can call it on different threads. Keep it short and thread-safe. The client ignores observer exceptions. When a call throws, the observer has already seen the failure. Count it once.

Use `d.Phase` in C# and `d.Stage` to compare observations with [F#](../ValIO.Generators.FSharp/README.md#http-transport-diagnostics) and other generated clients.

| `ValioCallPhase` | `Stage` | `Code` |
|---|---|---|
| `RequestValidation` | `request-validation` | `request_validation_failed` |
| `RequestSerialization` | `request-serialization` | `request_serialization_failed` |
| `Transport` | `transport` | `request_sent`, `transport_failed`, `cancelled`, `timeout` |
| `ResponseReceive` | `response-receive` | `response_received`, `response_receive_failed` |
| `Http` | `http` | `http_error` |
| `ResponseJson` | `response-json` | `invalid_json` |
| `ResponseValidation` | `response-validation` | `response_validation_failed` |
| `ResponseProcessing` | `response-processing` | `response_processing_failed` |

### Reading an HTTP outcome

- `request_sent` marks entry into `HttpClient.SendAsync`. Deferred JSON serialization can still fail. Retries within a handler appear as a single dispatch to the generated client.
- `response_received` means the generated code has a response with a valid status. Decoding and validation can still fail. If buffering fails before `HttpClient` returns the response, the status can be absent.
- An ordinary method can throw after `http_error`. A declared 409 returned by `ReadWithResponse` can carry a typed body. In basic validation mode, a metadata response can retain its status and headers after decoding fails. Use `TryGetBody<T>` before consuming a body. For streaming methods the caller owns the returned `HttpResponseMessage`, its disposal and any subsequent read errors.
- `ValioCallException.Diagnostic` describes a fault. `ValioCallCanceledException` derives from `OperationCanceledException` and retains the native token. A timeout can surface through either wrapper depending on the underlying exception. Use `Diagnostic.Code` to distinguish `timeout` from `cancelled`.

Send only `Diagnostic` to telemetry. It contains the operation ID, verb, path template, optional status, validated UUIDs from `X-Request-Id` and `X-Response-Id`, a trace ID from `X-Trace-Id` or `traceparent`, and an optional `RetryAfterSeconds` delay. The delay is measured in whole seconds and leaves the retry decision to the caller. Keep identifiers out of metric labels. `InnerException` preserves the underlying error for local inspection and can contain private values.

### HTTP traces and metrics

`transportDiagnostics` provides observations without registering instruments. C# also supports independent `generateTraces` and `generateMetrics` decorators. With both enabled, use the application's long-lived `ActivitySource` and `Meter`. The example names below are chosen by the application. Configure listeners for those names.

```csharp
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Generated.Contracts;

using var source = new ActivitySource("Orders.Http");
using var meter = new Meter("Orders.Http");
var observed = new OrdersTelemetryDecorator(api, source, new HttpClientMetrics(meter));
var result = await observed.ReadWithResponse("a/b", "open", cancellationToken);
```

The decorator emits `requests.success` and `requests.error` counters in `requests` and the `request.duration` histogram in `seconds`. Configuring `serviceName` prefixes each name with `<serviceName>.`. Dimensions are `client` and `method`. The counters follow task completion. A returned 409 counts as a completed call even though the observer reports `http_error`. The trace decorator can include exception messages and stack traces. Review its output separately from the safe callback before enabling export.

## SignalR contracts

The adapter uses the application's `HubConnection`. Each generated subscription returns its own `IDisposable`. Use `signalRDiagnostics` for callbacks and `signalROpenTelemetry` to add traces and metrics. The `generateSignalRHubs` option emits typed server bases and client event interfaces. With either diagnostic option it also emits an ASP.NET Core `IHubFilter` for each hub. Register the filter once per concrete hub. All three options default to `false`. HTTP instrumentation is configured separately.

See [client diagnostics](docs/signalr-diagnostics.md#observe-the-client-without-opentelemetry) for typed callbacks, exception handling and independent subscriptions. The [server guide](docs/signalr-diagnostics.md#register-the-generated-server-filter) covers server-only generation, filter registration, connection lifecycle events and OpenTelemetry units.

## Detailed HTTP validation

Set `"detailedValidation": true` in the C# generator options to emit structured checks. The default is `false`, which keeps the existing argument and HTTP exceptions. This switch is independent of `generateValidationAttributes` and `useRequired`.

The client checks path, query and header parameters and the request body before dispatch. It checks required and typed response headers and validates typed JSON before deserialization. This catches omitted members before CLR initializers can hide them. A call reports up to 64 issues and traverses at most 64 levels.

Each generated client publishes an operation's rules in a nested class. For example, a method named `Submit` with a query argument named `page` exposes `SubmitRules.query_page`. The ordinary and response-aware methods use the same read-only lists. Index zero describes the outer value. Each following index describes one level of array items or dictionary values.

```csharp
var page = OrdersClient.SubmitRules.query_page[0];
var minimum = page.Min;
int? declaredDefault = page.HasDefault ? page.GetDefault<int?>() : null;
var responseRules = OrdersClient.SubmitRules.SuccessBody;
```

The other parameter prefixes are `path_` and `headers_`. `RequestBody` and `SuccessBody` exist for declared body types. Separate status and media schemas have names such as `Response409_1`. Typed response headers use `ResponseHeader0`, `ResponseHeader1` and subsequent declaration indices. The first rule exposes the original `WireName`, `MediaType` and `StatusCode` where applicable. Generated properties carry public `ApiValidationRuleAttribute` instances, ordered by `Level`.

- `DefaultJson` is null for an absent keyword and contains the JSON text `"null"` for a declared null. Zero, false and empty strings remain distinct. `GetDefault<T>()` deserializes a fresh copy. The detailed client does not apply schema defaults to method arguments or initialize model fields from them. For optional non-nullable model fields with defaults, leave the CLR value null to omit the field. Explicit nullable fields retain their null semantics. Outside detailed validation, the existing typed model initializers remain enabled.
- `generateValidationConstants` exports model fields such as `Order.QuantityConstants.ExclusiveMin`, `MultipleOf`, `Format`, `DefaultJson` and a typed `DefaultValue` when a valid initializer exists. `generateValidationAttributes` includes `OpenApiStringAttribute` for Unicode-aware DataAnnotations and a typed `Range` for numeric bounds.
- Numeric rules compare inclusive and exclusive bounds and `multipleOf` against invariant round-trip request scalars or original JSON numeric tokens. Decimal responses that would round to fit the CLR type report `PRECISION`. Constrained floating-point tokens are limited to 1024 characters and exponents from −2048 to 2048. String lengths count Unicode scalar values. Patterns search using culture-invariant .NET regular expressions with a 100 ms timeout. An invalid expression or timeout fails validation.
- Arrays preserve `minItems`, `maxItems` and `uniqueItems`. Uniqueness compares JSON values structurally. Dictionaries and generated objects honor `minProperties` and `maxProperties`. Unrecognized string formats remain available through `Format` without enforcing extra checks.
- Mixed JSON primitives such as `type: ["integer", "string"]` use `ValioJsonPrimitive<TChoices>` when no numeric format selects a quoted-number representation. Its tuple type argument lists the permitted CLR types. Construct a value with `new(JsonSerializer.SerializeToElement("007"))` in a typed assignment and inspect `Value.ValueKind` on read. The converter checks each token on read and write, including array and dictionary items. Unsupported compositions such as overlapping `oneOf` branches still fail generation.
- HTTP scalars use invariant formatting. JSON byte strings and HTTP byte-string parameters use base64. Arrays of unsigned 8-bit integers use `List<byte>` to preserve numeric array semantics. URL-encoded and multipart forms repeat scalar array fields and omit null entries. URL-encoded forms support flat scalar values and scalar arrays. Response headers support typed scalars, simple comma-separated or repeated array values and JSON content declarations. Header validation chooses the exact status before a status family and the default declaration.
- An exploded label array uses dots between path items. Since `System.Uri` unescapes `%2E`, an item containing a dot would become multiple items. The client rejects this case and complete `.` or `..` path segments before dispatch. Ordinary dots within simple parameter values remain valid.
- Named scalar, array and dictionary components expand to their underlying CLR types at each use site. Configured `externalTypes` take precedence. Recursive DTOs can refer back to a named model. A cycle made solely of aliases cannot be expanded to a finite CLR type.

## Text and binary bodies

These media types work with either validation profile.

An exact success declaration overrides `2XX`. HEAD, 204 and 205 never carry a response body. When an operation has both typed and bodyless successes, the ordinary non-streaming method returns the CLR default on a bodyless status. With `generateResponseMetadata` enabled, use `WithResponse` and check `IsBodyless` to confirm an absent body. A returned zero or empty string can be a valid payload. `HasBody` alone cannot distinguish an absent body from JSON null or an unconfirmed value.

- `text/plain` transmits unquoted strings and invariant scalar values. The client uses UTF-8 by default and honors a declared charset. A zero-byte text response is an empty string. Whitespace, embedded quotes and line breaks in string bodies are preserved.
- `application/octet-stream` transmits `byte[]` directly. The ordinary download method returns an unread `HttpResponseMessage` for the caller to dispose. Its `WithResponse` companion reads up to `responseMetadataMaxBodyBytes` plus one byte to detect overflow. Use `TryGetBody<byte[]>` to retrieve a confirmed, bounded payload. An oversized payload reports `BODY_TOO_LARGE` with detailed validation enabled. Otherwise the response still exposes headers and status without a confirmed body.
- If an operation declares compatible JSON and text schemas for one success status, the ordinary method prefers JSON in its Accept header. Different result types still require an explicit union.

## Validation diagnostics

The following catch block assumes `detailedValidation` is enabled and `transportDiagnostics` is disabled. With both enabled, inspect the inner `ApiValidationException` as shown in [HTTP transport diagnostics](#http-transport-diagnostics).

```csharp
try
{
    await client.Submit(order);
}
catch (ApiValidationException error)
{
    foreach (var issue in error.Issues)
    {
        logger.LogWarning(
            "{Operation} {Stage} {StatusCode} {Path} {Code} expected {Expected} received {Actual}",
            issue.Operation, issue.Stage, issue.StatusCode, issue.Path, issue.Code, issue.Expected, issue.Actual);
    }
}
```

`error.Code` is `INVALID_REQUEST` or `INVALID_RESPONSE`. The stage is `request` or `response`, and the numeric status is zero before dispatch. Each issue has a rule code such as `REQUIRED`, `TYPE_MISMATCH`, `MIN_LENGTH`, `ENUM` or `INVALID_JSON`. Paths use declared wire names, for example `request.query.page`, `request.headers["X-Trace"]`, `response.body.items[2].quantity` and `response.body.map[*]`. Dictionary keys are hidden. The optional `Limit` and `Length` fields report a violated bound and a nonsensitive string length.

The exception contains no request URI, header values, raw bodies or parser exceptions. By default `issue.GetValue()` returns null. To inspect a known nonsensitive number or boolean locally, configure exact paths when constructing the client.

```csharp
var client = new OrdersClient(httpClient)
{
    ValidationOptions = new ApiValidationOptions("request.query.page", "response.body.items[2].quantity")
};
```

Only the selected scalar is available through the method. It stays out of the issue's public properties and string representation. Strings, objects, header values, dictionary entries and credential-like paths remain excluded. Keep the selection restricted to fields known to be safe.

Body-only methods throw `ApiException` for non-success statuses after header validation. In detailed mode they omit the URI, reason phrase and raw error body. With `generateResponseMetadata`, the `WithResponse` methods check the bounded representation selected by status and media type, including declared error payloads. An oversized selected body reports `BODY_TOO_LARGE`. Raw streaming responses remain unread. Nested property checks rely on the generated models' schema attributes. External CLR contracts retain their own serializer behavior.

If a schema named `JsonElement` represents arbitrary JSON, map it to the framework type to preserve undeclared fields and arrays across reads and writes.

```json
{
  "detailedValidation": true,
  "externalTypes": {
    "JsonElement": "global::System.Text.Json.JsonElement"
  }
}
```

The client treats this value as opaque and reports only the containing field path. Use `JsonElement.Clone()` to keep a value beyond its source document's lifetime. An uninitialized or disposed element is rejected before dispatch.
