# ValIO HTTP for Godot

Requires Godot 4.5 or later for abstract GDScript classes. The loopback suite was run on Godot 4.7.2.

Copy the entire [addons/valio](addons/valio) directory to `res://addons/valio` in your Godot project. All scripts in that folder belong together. Keep the runtime outside the generated directory so that regenerating the API leaves it intact. The transport is a plain GDScript node. It needs no editor plugin, autoload, engine patch or external package. The surrounding project and test scripts are only needed for the loopback suite.

## Transport and generator settings

Generated clients depend on the abstract [valio_transport.gd](addons/valio/valio_transport.gd) contract. The supplied [valio_http.gd](addons/valio/valio_http.gd) implementation owns Godot's `HTTPRequest` nodes. A test double can extend the contract directly and implement `request(method, path, query, request_headers, body)` to return a `Response`. Inject the implementation through the generated client's constructor.

| GDScript option | Default | Purpose |
| --- | --- | --- |
| `stack` | `godot` | Selects Godot GDScript. |
| `transport` | `httprequest` | Selects the supported HTTP adapter. |
| `transportPath` | `res://addons/valio/valio_transport.gd` | Sets the abstract transport preload in generated clients. |
| `validationPath` | `res://addons/valio/valio_validation.gd` | Sets the validation resource shared by generated models and the HTTP transport. |
| `generateContracts` | `true` | Adds per-operation request, parameter and response types alongside direct methods. |
| `transportDiagnostics` | `false` | Adds the `transport_diagnostic` signal and records typed failures for generated calls. |

If you relocate the runtime, point `transportPath` and `validationPath` at the new locations of `valio_transport.gd` and `valio_validation.gd`. Update the application preloads below and the two absolute preloads in [valio_optional.gd](addons/valio/valio_optional.gd) for the validation and scalar scripts.

## Generated client

The [generator guide](../src/ValIO.Generators.GDScript/README.md) explains the configuration and generated types. See [forms and file uploads](forms.md) for wire encoding examples.

This example assumes the generated client lives in `res://generated`. Set the service URL and attach the transport to the scene tree before the first call.

```gdscript
extends Node

const Transport := preload("res://addons/valio/valio_http.gd")
const ApiClient := preload("res://generated/api_client.gd")

var http := Transport.new()
var api := ApiClient.new(http)

func _ready() -> void:
    http.base_url = "https://api.example.com"
    add_child(http)
```

Await the generated methods on `api`. Each direct method returns its own `Transport.Response`. The client can convert a successful JSON payload in `data` into a generated model. The same transport also works independently.

```gdscript
## Fetches one item and asks for repeated query parameters.
func fetch_item(id: String) -> Transport.Response:
    var path := "/items/" + Transport.encode_path_segment(id)
    return await http.request(HTTPClient.METHOD_GET, path, {"include": ["size", "price"]})
```

## Sharing concurrent reads

The optional [valio_queries.gd](addons/valio/valio_queries.gd) wrapper lets identical in-flight GETs share one request within a session. Choose paths explicitly and pass the wrapper to the generated client. Create one wrapper per session.

```gdscript
const Queries := preload("res://addons/valio/valio_queries.gd")
var reads := Queries.new(http)

func _make_client() -> ApiClient:
    add_child(reads)
    reads.include_path = func(path: String) -> bool: return path == "/items"
    return ApiClient.new(reads)
```

Only GETs with matching paths and encoded query values can share a call. A request body, custom request headers or another HTTP method bypass sharing. Each waiter gets its own mutable payload. Completed responses are discarded. Call `reads.invalidate()` before changing the user, locale, service or authorization policy. This stops sharing prior calls. Use `http.cancel_all()` as well to cancel those calls.

`include_path(path)` must return the boolean `true` synchronously to enable sharing. An unset or incompatible predicate, `null`, or a value such as `1` sends each call separately. The wrapper checks the source transport before and after the predicate. A freed source or one queued for deletion returns `CANCELLED`. If the source returns a null response, both shared and direct calls through this wrapper report `INVALID_RESPONSE` with `MISSING_RESPONSE` at `response`.

## Middleware and authentication

Call `_configure_http()` once during setup and assign `token` after signing in. In this example a 401 on a protected route invalidates the session and cancels other pending calls. The transport never resends a failed operation, including a payment or a token refresh.

```gdscript
var token := ""

func _configure_http() -> void:
    http.bearer_token_provider = func() -> String: return token
    http.before_request(_prepare)
    http.after_response(_inspect)
    http.on_status(401, _expire)
    http.on_error(_handle_error)

func _prepare(req: Transport.Request) -> void:
    req.skip_auth = req.path == "/sessions"
    req.headers["Accept"] = "application/json"

func _inspect(req: Transport.Request, reply: Transport.Response) -> void:
    req.context["elapsed"] = reply.duration_ms

func _expire(req: Transport.Request, _reply: Transport.Response) -> void:
    if not req.skip_auth:
        token = ""
        http.cancel_all()

func _handle_error(_req: Transport.Request, reply: Transport.Response) -> void:
    if reply.error == "TIMEOUT":
        push_warning("The server did not respond before the deadline.")
```

For a single anonymous call you can use the typed API directly.

```gdscript
## Reads a public resource without supplying any Authorization header.
func fetch_public() -> Transport.Response:
    var req := Transport.Request.new(HTTPClient.METHOD_GET, "/public")
    req.skip_auth = true
    return await http.send(req)
```

Each call snapshots the request, default headers, token provider and handler lists. Mutate the copy passed to middleware. Use `req.context` for local metadata. Only the URL, headers and body reach the network. The steps run in this order.

1. The client awaits each `before_request(req)` callback in registration order. A true `skip_auth` on the original request or after any callback suppresses the provider and removes every case variant of `Authorization`.
2. The optional zero-argument bearer provider runs once for that call and may await. Return the plain token as a string or an empty string to omit it. An explicit `Authorization` header takes precedence. The provider's token is added only to the serialized headers. It stays out of the request object shared with handlers.
3. Godot sends the request once. The client awaits each `after_response(req, reply)` callback in registration order with the decoded HTTP response. A handler can reject a response by assigning a stable code to `reply.error`.
4. The call leaves the active set. Synchronous `on_status(code, handler)` observers for its HTTP status run in order, followed by synchronous `on_error(handler)` observers if it failed. Both receive `(req, reply)`. Input validation failures and local deadlines go directly to error observers. The caller then receives the result. Generated model conversion happens afterwards.

`clear_handlers()` resets middleware and status/error observers for future calls. Set `bearer_token_provider = Callable()` to remove the supplier. Avoid recording headers, bodies, query values or tokens in diagnostics.

### Callback validation

The runtime checks each callable immediately before invocation. Its receiver must still be alive and outside the deletion queue. The check accounts for bound arguments and trailing defaults on named methods. Keep the parameter types compatible with the supplied arguments. The arity check alone cannot verify their types.

```gdscript
## Both registrations accept the one Request supplied by before_request.
func configure_labels() -> void:
    http.before_request(_label)
    http.before_request(_label.bind("store"))

func _label(req: Transport.Request, name: String = "default") -> void:
    req.context[name] = true
```

| Hook | Runtime arguments | Effect of an incompatible callable |
| --- | --- | --- |
| `before_request` | `req` | Stops before dispatch with `INVALID_REQUEST` and `INVALID_HANDLER` at `transport.before_request`. |
| `bearer_token_provider` | None | A configured provider that cannot be called yields `INVALID_REQUEST` and `INVALID_HANDLER` at `transport.bearer_token_provider`. A return value other than `String` or `StringName`, including `null`, yields `TYPE_MISMATCH` there. |
| `after_response` | `req, reply` | Stops response middleware with `INVALID_RESPONSE` and `INVALID_HANDLER` at `transport.after_response`. The decoded reply retains its HTTP status. |
| `on_status`, `on_error` | `req, reply` | Skips that observer and continues with the remaining observers. |
| `web_csp_blocked` | None | Falls back to the browser's offline or rejected classification. Only a synchronous boolean `true` confirms a policy block. |

## Request contract

- `base_url` accepts an absolute HTTP or HTTPS URL with an optional path prefix. Supply the route as a leading slash and encoded path segments. Supply query parameters separately.
- `Transport.encode_path_segment(value)` encodes a scalar or a comma-separated array in the default `simple` style. For an exploded label, `Transport.encode_path_segment(["a.b", "x/y"], Transport.PathStyle.LABEL, true)` returns `.a%2Eb.x%2Fy`. For an exploded matrix, `Transport.encode_path_segment(["a;b", "x/y"], Transport.PathStyle.MATRIX, true, "item-keys")` returns `;item-keys=a%3Bb;item-keys=x%2Fy`. Pass the original matrix key. Generated clients select [the declared style](forms.md#parameter-serialization) automatically.
- Query and header values accept strings, `StringName`, booleans, integers, finite floats and arrays of those values. Query arrays repeat the encoded key. Header arrays join with commas. The transport skips null values.
- For a delimited query list, use `Transport.QueryList.new(items, ",")`. Separators can be a comma, `%20` or `%7C`.
- Set client defaults on `http.headers`. Per-request headers override matching names regardless of case. The HTTP stack owns `Host`, `Content-Length` and `Transfer-Encoding`. Keep credentials in headers and use HTTPS for authenticated traffic. The runtime does not log requests or responses.
- Use `null` to omit the body. A `PackedByteArray` sends bytes unchanged with a default type of `application/octet-stream`. Other supported values are JSON primitives, arrays and dictionaries with string keys. JSON defaults to `application/json` and uses UTF-8. To send a literal JSON null, pass `"null".to_utf8_buffer()` and an explicit JSON content type.
- Every call owns a separate Godot `HTTPRequest`. The default response size limit is 4 MiB. The 12-second real-time deadline covers middleware, token acquisition and network I/O. It continues during pause and when game time stops. Set `body_size_limit` and `timeout` before sending to change these defaults.
- `http.cancel_all()`, changing `base_url` and removing the transport from the scene tree complete pending calls with `CANCELLED`. A call outside the tree returns `CANCELLED` immediately. Reattach the node to send more requests. Cancellation skips observers and any remaining middleware. Code already running in an application callback may resume independently. Its late return cannot dispatch a cancelled request or deliver a second response.

### Deadlines and cleanup

Set `http.timeout` to a finite, positive number of seconds and `http.body_size_limit` to a nonnegative byte count. Invalid settings fail before middleware with `INVALID_REQUEST` and `OUT_OF_RANGE` at `transport.timeout` or `transport.body_size_limit`. An elapsed deadline returns `TIMEOUT`, sets `transport_failure` to `Transport.TransportFailure.TIMEOUT`, and records a `TIMEOUT` issue at `transport.timeout`. Error observers run on a deadline expiry and are skipped on cancellation.

Each call completes once, even if cancellation occurs while Godot is attaching the HTTP node or awaiting middleware. On completion the transport drops the pending entry, stops its timer, disconnects deadline, dispatch and HTTP completion callbacks, and queues the HTTP node and its timer for deletion. After completion notifications the pipeline releases its request, header copy, provider and per-call handler lists. A suspended application callback can still hold its own arguments. Guard any application-side effects that might run after cancellation.

### Form bodies

`Transport.Form.new(fields)` sends `application/x-www-form-urlencoded`. Pass `true` as the second argument for `multipart/form-data`. Arrays repeat a field, and null fields are omitted. Multipart accepts JSON dictionaries and binary parts. A `PackedByteArray` part defaults to `file.bin` and `application/octet-stream`. Use `Form.File` to supply a filename and MIME type. The codec writes the matching Content-Type and boundary.

```gdscript
## Uploads one in-memory picture and its metadata.
func upload_preview(bytes: PackedByteArray) -> Transport.Response:
    var file := Transport.Form.File.new("preview.png", bytes, "image/png")
    var form := Transport.Form.new({"preview": file, "metadata": {"size": bytes.size()}}, true)
    return await http.request(HTTPClient.METHOD_POST, "/uploads", {}, {}, form)
```

### Redirects and web exports

The transport sets `HTTPRequest.max_redirects = 0`. Native Godot stops at a redirect. In Godot 4.7.2 web exports, browser Fetch can follow redirects before GDScript receives the response. Use a trusted same-origin API URL for web clients. Configure the service and reverse proxy to serve sensitive routes directly without redirects. A browser can otherwise forward a request body to another URL even when the response is inaccessible to the game.

## Response contract

`status` holds the HTTP status when available and zero otherwise. `headers` preserves repeated response headers. `raw` contains the bytes supplied by Godot. Empty responses have null `data`. HEAD, 204, 205 and 304 skip body decoding. Generated clients still check required response headers by their case-insensitive wire names. The transport parses `application/json` and `+json` media types, including HTTP error responses. Other nonempty payloads stay as `PackedByteArray`.

For a non-2xx response, the generated client leaves the transport payload in `data`. When the matching error schema decodes successfully, the client stores the typed result in `error_data` and sets `has_error_data`. Use that flag to distinguish an accepted JSON null from an absent result.

`reply.has_body()` recognizes either decoded data or nonempty wire bytes. A custom transport returning an explicit JSON null must populate `raw` with `"null".to_utf8_buffer()`. For a status with distinct JSON schemas, the generated reader selects the schema using `reply.media_type()` from the response headers. A missing or unrecognized Content-Type produces `UNSUPPORTED_MEDIA_TYPE` at `response.headers.content-type`. A malformed body stays associated with its declared schema.

`reply.can_decode()` checks for status 100–599 and successful validation. A 2xx response requires `ok` and an empty error. Other statuses require `ok == false` and either an empty error or `HTTP_ERROR`. If a custom transport returns null, `Transport.Response.missing()` provides an `INVALID_RESPONSE` with a `MISSING_RESPONSE` issue at `response`.

`duration_ms` measures elapsed time from the start of the transport pipeline through request middleware, token acquisition, network I/O and response middleware. All response callbacks see the elapsed time measured before the first `after_response` callback. Status and error observers see the final duration. The measurement excludes these observers and generated model conversion. Calls rejected before the pipeline starts report zero.

`http_failure()` classifies the received status even when the response body does not match OpenAPI. For example, a malformed body can produce `INVALID_RESPONSE` while the status category remains `FORBIDDEN` or `RATE_LIMITED`. Use `header_value("Retry-After")` if the caller needs the original retry hint.

`transport_failure` and `engine_result` distinguish timeouts, DNS, TLS, incomplete bodies and other failures commonly reported as `NETWORK`. The [Godot 4.7 HTTPRequest API](https://docs.godotengine.org/en/4.7/classes/class_httprequest.html) reports a TLS handshake failure as `RESULT_TLS_HANDSHAKE_ERROR`. GDScript cannot tell whether certificate validation, a hostname mismatch or another handshake problem caused it. The original `request_raw` return code is available in `start_error`. An active request aborted by the deadline or cancellation also records the last observed `HTTPClient.Status` in `client_status` before the engine resets the connection. Unknown status and engine result use -1.

On Web, `WEB_REJECTED` means Godot reported a generic browser connection error. A status of zero alone cannot distinguish CORS, TLS, DNS, local Fetch restrictions or a stream failure. `WEB_OFFLINE` records the browser's offline hint. A JavaScript host can set `http.web_csp_blocked` to a synchronous callable that reports an enforced `connect-src` restriction for the configured API. A report-only event must leave it false. `web_https_to_http` records an HTTPS page requesting an HTTP URL. The browser may allow, upgrade or reject that URL. This flag alone cannot establish the cause of failure.

For safe diagnostics, use `reply.issue_code()` or the `issue_code` field on an operation event or diagnostic. These expose a fixed engine result, dispatch error or first validation code such as `INVALID_URL`, `INVALID_PORT`, `INVALID_PATH`, `INVALID_INTEGER` or `INVALID_JSON`. Unknown validation text becomes `OTHER`. An empty code means there is no further detail. `json_error_line` is the one-based line reported for a JSON syntax error, or zero otherwise. `body_size_limit` records the response byte limit for the call, or -1 when unavailable. No URL, headers, parser text or body values are included.

Godot's JSON parser reads numbers as floating-point values. For exact integer identifiers outside ±(2⁵³ − 1), use strings in the API contract or decode `raw` with an appropriate parser.

| `error` | Meaning |
| --- | --- |
| Empty string | A successful 2xx response. `ok` is true. |
| `HTTP_ERROR` | Non-2xx response, including a refused redirect. |
| `INVALID_RESPONSE` | The response was missing, declared JSON failed to decode at any status, or response validation failed. |
| `INVALID_REQUEST` | Invalid URL, method, parameters, headers, body or limits. |
| `NETWORK` | The request could not start or the transport failed. |
| `TIMEOUT` | The deadline elapsed. |
| `BODY_TOO_LARGE` | The response exceeded the size limit. |
| `CANCELLED` | The request was cancelled or the transport was unavailable. |

## Validation diagnostics

Every response owns a [Validation](addons/valio/valio_validation.gd) result, including responses from shared GETs. Check `reply.ok` and `reply.error` for the outcome of the call. Inspect `reply.validation.issues` to locate malformed input, configuration errors or decoding failures. A 422 with valid `application/problem+json` can have `reply.error == "HTTP_ERROR"` and `reply.validation.ok == true`. A 500 with malformed `application/json` reports `INVALID_RESPONSE` and adds `INVALID_JSON` at `response.body`. The status, headers and original bytes remain available.

Each issue stores an absolute `path`, a stable `code` and an optional `expected` description. Paths use wire names and zero-based indices. Examples include `request.headers["X-Trace"]`, `request.body.docs[1].filename`, `response.body` and `transport.timeout`. Standalone models use `$` as their root. Rejected field values, bearer tokens, filenames and parser messages are excluded from runtime diagnostics. Treat dynamic field names as application data when deciding what to log.

```gdscript
## Preflights upload metadata without sending the form or creating a multipart body.
func validate_upload(form: Transport.Form) -> Transport.Validation:
    var result := Transport.Validation.new()
    form.validate(result, "request.body")
    return result
```

Generated decoders use `value` for the decoded model. Serialization uses `payload` and `has_payload` to distinguish a valid null from a missing result. These fields can contain application data. A result retains at most 64 issues, and `enter(path)` rejects nesting beyond 64 levels with `MAX_DEPTH`. Pair each successful entry with `leave()`. A union branch created by `fork()` inherits the current depth with a fresh result. Use `merge(child)` to copy child issues without changing their paths.

## Optional and nullable scalar fields

Use [valio_optional.gd](addons/valio/valio_optional.gd) when reading a dictionary where omission and an explicit JSON null mean different things. Choose a wrapper with `new(source, key, required = false, nullable = true, coerce = false)`. Each wrapper reads the key once. The `required` flag controls whether the key must exist. The `nullable` flag independently controls whether a present key may hold null.

| Input | `state()` | Effect of `write_to(target, validation, parent)` |
| --- | --- | --- |
| Optional key absent | `Optional.State.MISSING` | Removes the key, including any stale value in a reused dictionary. |
| Allowed null | `Optional.State.NULL_VALUE` | Writes the key with a null value. |
| Accepted scalar | `Optional.State.VALUE` | Writes the decoded value, including `0`, `false` or `""`. |
| Required key absent, forbidden null or rejected scalar | `Optional.State.INVALID` | Returns `false` and leaves the target unchanged for this field. The respective issue codes are `REQUIRED`, `NULL_NOT_ALLOWED` and `TYPE_MISMATCH`. |

`has_value()` is true only for `VALUE`. The typed `value_or(fallback)` returns the fallback for every other state without changing the state. Check `validate(validation, parent)` before using a fallback if malformed input must fail. The parent path defaults to `$`. Each call to `write_to` already validates its field, so choose one validation pass to avoid duplicate issues.

```gdscript
const Optional := preload("res://addons/valio/valio_optional.gd")

## Only quantity accepts a decimal string. A missing note preserves omission.
func encode_patch(source: Dictionary) -> Transport.Validation:
    var result := Transport.Validation.new()
    var output := {}
    var quantity := Optional.IntValue.new(source, "quantity", true, false, true)
    var enabled := Optional.BoolValue.new(source, "enabled", false, false)
    var note := Optional.TextValue.new(source, "note")
    for field: Optional.Field in [quantity, enabled, note]:
        field.write_to(output, result, "request.body")
    if result.ok:
        result.payload = output
        result.has_payload = true
    return result
```

`encode_patch({"quantity": "002", "enabled": false, "note": null})` produces `{"quantity": 2, "enabled": false, "note": null}`. Omitting `note` removes it from the payload. A quantity of `"2.5"` produces `TYPE_MISMATCH` at `request.body.quantity`. Building a temporary dictionary keeps partial writes out of a failed result.

### Scalar conversions

Enable `coerce` only for fields whose wire contract allows alternative representations. For a single value without presence tracking, [valio_scalar.gd](addons/valio/valio_scalar.gd) exposes the conversions directly and returns `null` on failure.

| Wrapper | Default input | Additional input with `coerce = true` |
| --- | --- | --- |
| `IntValue` | Signed 64-bit integer or finite integral float in ±(2⁵³ − 1). | Decimal text within the signed 64-bit range. Fractional digits must all be zero. Conversion preserves integer precision. |
| `FloatValue` | Finite float or integer in ±(2⁵³ − 1). | Decimal text within the same magnitude limit. A nonzero value that underflows to zero is rejected. |
| `BoolValue` | Boolean. | Numeric zero or one, or trimmed strings `"0"`, `"1"`, `"true"`, `"false"` ignoring letter case. |
| `TextValue` | String with its original spelling, including leading zeros and whitespace. | None. |
| `UtcValue` | Trimmed UTC timestamp with a valid Gregorian date, year 0001–9999, uppercase `T`, hours, minutes, seconds and `Z` or `+00:00`. Optional fractional seconds retain every digit. | None. |

When the destination contract requires scalar **text**, use `as_bool_text`, `as_int_text` or `as_number_text`. These functions return canonical strings or `null`. Keep `TextValue` strict for identifiers, signed material and formatted labels.

Decimal text allows surrounding whitespace, an optional sign and digits, optionally followed by a decimal point and more digits. Exponents, thousands separators and booleans are rejected as numeric input.

```gdscript
const Scalar := preload("res://addons/valio/valio_scalar.gd")

func check_scalar_examples() -> void:
    assert(Scalar.as_int("9223372036854775807") == 9223372036854775807)
    assert(Scalar.as_bool_text(0) == "false")
    assert(Scalar.as_int_text(123) == "123")
    assert(Scalar.as_number_text("001.2500") == "1.25")
    assert(Scalar.as_float("1e3") == null)
    assert(Scalar.as_bool(" FaLSe ") == false)
    assert(Scalar.as_utc_datetime("2025-02-29T00:00:00Z") == null)
```

## Opt-in operation diagnostics

Enable `transportDiagnostics` in the [generator options](../src/ValIO.Generators.GDScript/README.md#editor-and-runtime) to receive `api.transport_diagnostic` events for dispatch, receipt and failures. The read-only dictionary contains the operation ID, HTTP method, route template, stage and code. It can also include the status, validated correlation IDs and `retryAfterSeconds`. The transport never schedules a retry.

On failure, `reply.call_failure()` returns a `Transport.CallFailure` even without a signal listener. For a grouped call use `result.response.call_failure()`. Check `failure.code` against `Transport.DiagnosticCode`. Only `failure.diagnostic` is suitable for telemetry. Keep `failure.cause` local because it references the original response with headers and raw content. Successful calls and calls with diagnostics disabled return null from `call_failure()`.

Every generated call emits `operation_started(operation: String)` before its first validation check and one `operation_completed` at the end. Calling a typed request wrapper emits the same pair as a positional call. A batch produces one pair for the entire call. Use `operation_phase(event: Transport.OperationEvent)` for the intermediate stages.

```gdscript
func _connect_phases() -> void:
    api.operation_phase.connect(_observe_phase)

func _observe_phase(event: Transport.OperationEvent) -> void:
    if event.phase == Transport.OperationPhase.FAILED:
        print(event.operation, " ", event.operation_id, " ", event.error, " ", event.elapsed_ms)
```

| Phase | When emitted |
|---|---|
| `VALIDATION` | Before checking the request wrapper and parameters. |
| `SERIALIZATION` | Before preparing wire values and validating the serialized body. |
| `REQUEST` | Before handing off to the transport. |
| `JOIN` | An eligible GET joined an in-flight call in `valio_queries.gd`. Only the owner emits HTTP events. Completed GETs are never cached. |
| `HTTP_SEND` | The HTTP middleware and codec have prepared the request for dispatch. |
| `HTTP_RECEIVE` | Godot completed the request and the HTTP codec classified its result, before response middleware. |
| `DESERIALIZATION` | The generated decoder can inspect the status and select a schema, including declared error responses. |
| `FAILED` | The operation failed, immediately before completion. |

Only reached phases emit events. A missing request emits `VALIDATION` and `FAILED`. The built-in transport emits no polling events. A phase carries the static `operation`, process-local `operation_id`, enum `phase`, monotonic `elapsed_ms`, normalized HTTP `status`, fixed `error` code and separate `http_failure` and `transport_failure` categories. No address, headers, payload or arbitrary error text is included.

Correlate concurrent calls by `operation_id`, including `request.context.operation_id` and `reply.operation_id` in HTTP middleware. Each waiter gets a separate number. The final `Transport.Response` and `OperationDiagnostic` carry `elapsed_ms` and a `phase_timings` dictionary keyed by `OperationPhase`. Each value is the entry time in milliseconds since the generated call started. Subtract adjacent entries for stage durations and use `elapsed_ms` as the endpoint for the last stage. The existing `duration_ms` still measures only the transport. For a typed response, read the timing fields on `result.response`.

The generated client calls `Transport.request_operation`. Existing custom adapters keep implementing the five-argument `request` method. Custom subclasses of the built-in transports also use their own `request` path. Override `request_operation` to propagate the per-call context through a custom decorator or report its own HTTP boundaries.

`OperationEvent.attempt`, `OperationDiagnostic.attempt` and `Response.attempt` count the caller's `HTTP_SEND` events. A joined read or a call rejected before dispatch has zero. A decorator can use `http.send_operation(request, operation)` for each explicitly authorized attempt. The built-in transport never retries. Events retain each attempt number. The final timings describe only the last exchange, even when preparation failed before sending another request.

`OperationEvent.data_failure`, `OperationDiagnostic.data_failure` and `Response.data_failure()` classify the first structural issue as a `Transport.DataFailure`. Categories cover invalid outgoing JSON values, lossy UTF-8 conversion, JSON parsing, unsupported media, request or response schema checks and inconsistent transport results. For example, an unreadable JSON response with HTTP 403 can report both `INVALID_JSON` and `HttpFailure.FORBIDDEN`. The category never includes field names or rejected values.

`OperationEvent.failed_stage`, `OperationDiagnostic.failed_stage` and `Response.failed_stage` identify the first failed stage of the final attempt using `Transport.FailureStage`. Success uses `NONE`. The client distinguishes `VALIDATION`, `SERIALIZATION`, `HTTP_SEND`, `HTTP_RECEIVE`, `DESERIALIZATION`, `APPLICATION` (including middleware and custom adapters) and `JOIN` (a failed shared read). A DNS failure stays at `HTTP_SEND` when Godot reports completion. A server's 503 stays at `HTTP_RECEIVE` even if decoding its error body also fails. Malformed JSON or UTF-8 in a successful HTTP response fails at `DESERIALIZATION`. A 503 introduced by response middleware after a successful exchange belongs to `APPLICATION`.

Connect `api.operation_diagnosed` to receive one `Transport.OperationDiagnostic` per generated call after request validation or response decoding. This includes local rejections, HTTP and transport failures, timeouts and cancellations. Concurrent callers sharing one GET each receive their own completion. Direct calls to `http.request()` or `http.send()` bypass the generated client. With no subscribers the client skips creating the snapshot.

```gdscript
var failed_calls := 0

func _connect_diagnostics() -> void:
    api.operation_diagnosed.connect(_observe_operation)

func _observe_operation(sample: Transport.OperationDiagnostic) -> void:
    if not sample.ok:
        failed_calls += 1
```

The snapshot contains `operation`, `ok`, `status`, `error`, transport `duration_ms`, `issue_count` and `response_bytes` (the size of `reply.raw`). It preserves `http_failure` and `transport_failure` independently, plus the Godot `engine_result` and `start_error`. Operation IDs use the metrics rules below. An invalid ID becomes an empty string. Custom error text becomes `OTHER`. The snapshot excludes paths, headers, payloads and individual validation issues.

Subscribers share the same snapshot independently of the caller's response. Treat it as read-only. The application chooses which fields to retain, how often to sample and where to send them. Exclude the operation used to submit diagnostics if it uses this client.

## Opt-in operation metrics

Keep a reference to [valio_metrics.gd](addons/valio/valio_metrics.gd) and connect it once to the generated client. Collection stays in memory. The collector does no logging or network I/O.

```gdscript
const Metrics := preload("res://addons/valio/valio_metrics.gd")
var metrics := Metrics.new(256)

func _connect_metrics() -> void:
    api.operation_completed.connect(metrics.record)
```

The signal supplies `operation`, `status`, `error`, `duration_ms` and `issue_count`. Each series groups calls by static operation ID, HTTP status and error code. Statuses outside 100–599 map to zero. Both `reply.metric_error()` and the collector admit the fixed codes in the response table and map custom errors to `OTHER`. Use only trusted static operation IDs. Never pass a request value, URL or token to `record()`.

`metrics.snapshot()` returns an independent dictionary with the total number of calls in `total`, an array of `series` and a single unlabeled `overflow` bucket. Each series and the overflow bucket report `count`, total `duration_ms`, `max_duration_ms` and total `issue_count`. The default limit is 256 series, configurable from 0 to 4096. New combinations beyond the limit go to overflow. So do operation IDs longer than 128 characters or outside the pattern `[A-Za-z_][A-Za-z0-9_.-]*`. Existing series continue to update. Call `metrics.reset()` to clear all counters while keeping the signal connection.

## Runtime tests

Run from the repository root with Godot 4.7.2.

```sh
godot --headless --path godot --script res://tests/http_test.gd
godot --headless --path godot --script res://tests/queries_test.gd
godot --headless --path godot --script res://tests/validation_test.gd
godot --headless --path godot --script res://tests/metrics_test.gd
godot --headless --path godot --script res://tests/optional_test.gd
godot --headless --path godot --script res://tests/callbacks_test.gd
```

The first test starts a TCP server on an ephemeral IPv4 loopback port. It verifies wire bytes for JSON, binary and form requests, status handling, malformed error responses, token injection, anonymous calls, middleware timing and order, parallelism and cancellation. It exits with a nonzero status on failure or a stalled request. The second test uses a delayed transport to check sharing, independent diagnostics and payloads, and isolation between sessions. The third checks validation paths, decoding eligibility, nesting, branch isolation and form metadata. The fourth checks the diagnostic field list, snapshot isolation, metric grouping, error filtering, capacity and reset.

`optional_test.gd` exercises all five wrappers across required, optional, nullable and non-nullable inputs, including round trips and rejected values. `callbacks_test.gd` covers callable lifetimes, bound arguments, trailing defaults, predicate results, missing responses, early cancellation and cleanup while a callback is suspended.
