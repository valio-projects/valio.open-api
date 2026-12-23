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
| `generateContracts` | `true` | Adds per-operation request, parameter and response types alongside direct methods. |

If you relocate the runtime, set `transportPath` to the new location of `valio_transport.gd` and update the application preload of `valio_http.gd` below.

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

## Request contract

- `base_url` accepts an absolute HTTP or HTTPS URL with an optional path prefix. Supply the route as a leading slash and encoded path segments. Supply query parameters separately.
- Query and header values accept strings, `StringName`, booleans, integers, finite floats and arrays of those values. Query arrays repeat the encoded key. Header arrays join with commas. The transport skips null values.
- For a delimited query list, use `Transport.QueryList.new(items, ",")`. Separators can be a comma, `%20` or `%7C`. An array passed to `encode_path_segment` joins individually encoded items with commas.
- Set client defaults on `http.headers`. Per-request headers override matching names regardless of case. The HTTP stack owns `Host`, `Content-Length` and `Transfer-Encoding`. Keep credentials in headers and use HTTPS for authenticated traffic. The runtime does not log requests or responses.
- Use `null` to omit the body. A `PackedByteArray` sends bytes unchanged with a default type of `application/octet-stream`. Other supported values are JSON primitives, arrays and dictionaries with string keys. JSON defaults to `application/json` and uses UTF-8. To send a literal JSON null, pass `"null".to_utf8_buffer()` and an explicit JSON content type.
- Every call owns a separate Godot `HTTPRequest`. The default response size limit is 4 MiB. The 12-second real-time deadline covers middleware, token acquisition and network I/O. It continues during pause and when game time stops. Set `body_size_limit` and `timeout` before sending to change these defaults.
- `http.cancel_all()`, changing `base_url` and removing the transport from the scene tree complete pending calls with `CANCELLED`. A call outside the tree returns `CANCELLED` immediately. Reattach the node to send more requests. Cancellation skips observers and any remaining middleware. Code already running in an application callback may resume independently. Its late return cannot dispatch a cancelled request or deliver a second response.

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

`status` holds the HTTP status when available and zero otherwise. `headers` preserves repeated response headers. `raw` contains the bytes supplied by Godot. Empty responses have null `data`. The transport parses `application/json` and `+json` media types, including HTTP error responses. Other nonempty payloads stay as `PackedByteArray`.

For a non-2xx response, the generated client leaves the transport payload in `data`. When the matching error schema decodes successfully, the client stores the typed result in `error_data` and sets `has_error_data`. Use that flag to distinguish an accepted JSON null from an absent result.

`reply.has_body()` recognizes either decoded data or nonempty wire bytes. A custom transport returning an explicit JSON null must populate `raw` with `"null".to_utf8_buffer()`. For a status with distinct JSON schemas, the generated reader selects the schema using `reply.media_type()` from the response headers. A missing or unrecognized Content-Type produces `UNSUPPORTED_MEDIA_TYPE` at `response.headers.content-type`. A malformed body stays associated with its declared schema.

`reply.can_decode()` checks for status 100–599 and successful validation. A 2xx response requires `ok` and an empty error. Other statuses require `ok == false` and either an empty error or `HTTP_ERROR`. If a custom transport returns null, `Transport.Response.missing()` provides an `INVALID_RESPONSE` with a `MISSING_RESPONSE` issue at `response`.

`duration_ms` measures elapsed time from the start of the transport pipeline through request middleware, token acquisition, network I/O and response middleware. All response callbacks see the elapsed time measured before the first `after_response` callback. Status and error observers see the final duration. The measurement excludes these observers and generated model conversion. Calls rejected before the pipeline starts report zero.

`http_failure()` classifies the received status even when the response body does not match OpenAPI. For example, a malformed body can produce `INVALID_RESPONSE` while the status category remains `FORBIDDEN` or `RATE_LIMITED`. Use `header_value("Retry-After")` if the caller needs the original retry hint.

`transport_failure` and `engine_result` distinguish timeouts, DNS, TLS, incomplete bodies and other failures commonly reported as `NETWORK`. In a web build, `WEB_REJECTED` means the browser withheld the response. CORS, network faults and browser filtering can look the same from the game. A JavaScript host can set `http.web_csp_blocked` to a synchronous callable that reports an enforced `connect-src` restriction for the configured API. A report-only event must leave it false. These fields do not contain URLs, credentials or response bodies.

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
```

The first test starts a TCP server on an ephemeral IPv4 loopback port. It verifies wire bytes for JSON, binary and form requests, status handling, malformed error responses, token injection, anonymous calls, middleware timing and order, parallelism and cancellation. It exits with a nonzero status on failure or a stalled request. The second test uses a delayed transport to check sharing, independent diagnostics and payloads, and isolation between sessions. The third checks validation paths, decoding eligibility, nesting, branch isolation and form metadata. The fourth uses a local completion signal to check metric grouping, error filtering, capacity and reset.
