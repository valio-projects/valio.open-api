# ValIO for Godot

Generate GDScript for Godot 4.5 or later from a local OpenAPI file. The examples below use the [integration test schema](../../tests/ValIO.Generators.GDScript.Tests/Runtime/loopback.yaml). The runtime and tests were exercised with Godot 4.7.2.

Copy that schema to `api.yaml` next to `valio.config.json`. Copy the whole [runtime directory](../../godot/addons/valio) to `game/addons/valio`. The folder `game` should contain your Godot project file.

```json
{
  "projects": {
    "Example": {
      "language": "gdscript",
      "schema": "./api.yaml",
      "outputPath": "./game/client",
      "generateModels": true,
      "generateClients": true,
      "options": {
        "stack": "godot",
        "transport": "httprequest",
        "transportPath": "res://addons/valio/valio_transport.gd",
        "validationPath": "res://addons/valio/valio_validation.gd",
        "generateContracts": true,
        "transportDiagnostics": false
      }
    }
  }
}
```

Run `valio generate --config valio.config.json`. Use a CLI built from this checkout until the release containing the generator is available.

## Calling an operation

```gdscript
extends Node

const Api := preload("res://client/api_client.gd")
const Http := preload("res://addons/valio/valio_http.gd")

func _ready() -> void:
    var http := Http.new()
    http.base_url = "https://api.example.com/v1"
    add_child(http)
    var api := Api.new(http)
    var request := Api.ChangeItemRequest.new()
    request.path.item_id = "a/b +?"
    request.query.search_term = "blue & green"
    request.query.notify = false
    request.headers.x_client_id = "editor-42"
    request.headers.x_retry_attempt = 0
    request.body = Api.ModelItemRequest.new()
    request.body.display_name = "Café"
    request.body.active = false
    var result: Api.ChangeItemResponse = await api.change_item_request(request)
    if result.ok and result.has_data:
        print(result.data.revision)
    else:
        print(result.status, result.error)
```

Each operation offers a direct method and an optional method ending in `_request`. Set `generateContracts` to false for direct methods only. Grouped requests expose separate path, query and header models when needed. For an optional nullable JSON body, leave `request.body` unset to omit it or assign `null` to send the JSON literal. The direct method treats `null` as omission for optional bodies. The generated response contains the decoded success type, status, headers, error and raw bytes.

Pass unescaped path values to either method. The client handles [`simple`, `label` and `matrix`](../../godot/forms.md#parameter-serialization) for scalars and arrays of scalars. Each repeated placeholder uses the same argument. The `readStyled` example sends `["x.y", "a/b"]` as `.x%2Ey.a%2Fb` for the exploded label and `["a,b", "x?#%"]` as `;item-keys=a%2Cb;item-keys=x%3F%23%25` for each occurrence of the exploded matrix parameter.

Both entry points validate declared HTTP bodies before returning. Install the matching runtime with the client, including `request_validator.gd` and `response_decoder.gd` from the generated directory when present. The first file shares checks for parameter types and constraints. The second shares readers for equivalent response schemas. These checks also run with `generateContracts` disabled.

The client selects an exact HTTP status, then a matching range, then the OpenAPI default. A network failure never selects an HTTP fallback. The direct method returns decoded successes in `data`. On an HTTP failure, `data` retains the original payload and `error_data` holds the validated error. Check `has_error_data` to distinguish a declared JSON null from a missing result. A schema mismatch returns `INVALID_RESPONSE` with the actual status and field paths in `validation.issues`. Unmatched statuses keep the transport result untyped. Treat raw bytes, headers and original payloads as sensitive.

With contracts enabled, use `match result.status_case` and the response's nested `Status` enum. `Status.UNDECLARED` covers missing and unmatched HTTP statuses. Check `result.status` for the actual number. Typed readers such as `result.as_http_409()`, `result.as_http_4xx()` and `result.as_http_default()` reuse the decoded value. An unmatched reader returns null for object models or the supplied fallback for value types. For heterogeneous error types use the specific reader after checking `has_error_data`. The original error remains in `result.response.data`.

Configure [bearer tokens, middleware and concurrent queries](../../godot/README.md) once per transport. See [form and file examples](../../godot/forms.md) for URL encoding and multipart uploads. A custom transport implements the abstract `request` method. Scripts use local preloads so that two generated APIs can coexist without competing global class names.

## Model rules

- The parser builds ValIO IR. Steps construct typed AST declarations, statements and expressions. Only the renderer writes GDScript syntax. Public declarations retain schema and operation descriptions as `##` comments.
- Use `Model.parse(input, path)` for a checked result. On success, cast `result.value` to the generated model. On failure, inspect `result.issues` for field paths, codes and expectations. An omitted optional field and an explicit nullable value serialize differently. Reading a schema default does not insert a missing optional field into the outgoing JSON.
- Use `model.serialize(path)` before passing wire data to another script. Check `has_payload` before using `payload`, which can be null. The compatible `from_dict` and `to_dict` methods accept an optional Validation object. A failed `from_dict` still returns null. A bare `to_dict` is a conversion without the final schema check.
- For a manually constructed request body, assign every required field without a schema default, including false, zero and explicit null. The client rejects incomplete models before sending. Nullable primitive fields provide a typed reader such as `model.get_discount_or(0)`. It preserves a valid zero or false, reads a declared default and leaves the wire representation unchanged.
- Numeric strings are converted for numeric fields. A string identifier such as `"00123"` stays a string. Send large integer identifiers as strings to keep their precision across JSON parsers.
- Named unions expose branch checks and typed accessors. See the [schema](../../tests/ValIO.Generators.GDScript.Tests/Runtime/union.yaml) and [round-trip tests](../../tests/ValIO.Generators.GDScript.Tests/Runtime/union_test.gd) for ambiguity, discriminators and shared fields.
- Nullable primitive values and open JSON use `Variant`. Godot limits nested collection type hints. The decoder still checks elements. Recursive references can use a dynamic resource load to avoid a preload cycle.
- Check generator warnings for skipped operations. The decoder implements the supported IR checks, including primitive kinds, ranges and lengths. It does not evaluate arbitrary JSON Schema regular expressions. The transport buffers payloads in memory.

## Editor and runtime

The generated models, enum constants and validation script are `@tool` resources. A plugin can validate fixtures with the same code as the running game. HTTP clients and transports run in the game. Use a project-local preload to avoid global class name collisions. The example uses the [values fixture](../../tests/Fixtures/OpenApi/GDScript/values.json).

```gdscript
@tool
extends EditorPlugin

const Cart = preload("res://values/models/cart.gd")


func _enter_tree() -> void:
	var parsed := Cart.parse({"samples": [{"sku": "A", "amount": 2}]})
	if not parsed.ok:
		for issue in parsed.issues:
			push_warning("%s %s" % [issue.path, issue.code])
		return
	var cart := parsed.value as Cart
	assert(cart.samples[0].amount == 2)
```

Connect `client.validation_failed` to a method accepting `(operation: String, error: String, status: int, issues: Array[Api.Validation.Issue])`. Each invalid request or response emits once. The signal supplies an independent copy of the issues, without the model or raw response. Valid HTTP errors skip this signal.

Each positional or typed call emits `client.operation_started(operation)` before validation and one `client.operation_completed(operation, status, error, duration_ms, issue_count)`. Connect completion to `metrics.record` from `valio_metrics.gd` for bounded local counters. Duration covers the transport and middleware. A local rejection has status zero.

Use `client.operation_phase(event: Api.Transport.OperationEvent)` to follow [execution stages](../../godot/README.md#opt-in-operation-diagnostics). The local `operation_id` distinguishes overlapping calls. Final responses and diagnostics provide `elapsed_ms` and per-stage entry times in `phase_timings`. Keep the transport contract and generated client in sync. Custom transports extending `valio_transport.gd` inherit the new types and the default `request_operation` implementation.

For detailed diagnostics, connect `client.operation_diagnosed` to a method accepting `(diagnostic: Api.Transport.OperationDiagnostic)`. Both entry points share one snapshot per call, created only for connected observers after request validation or response decoding. It includes the final error, response size and transport failure details without headers, request values or response bodies. Update the [runtime](../../godot/README.md) alongside regenerated clients. Custom transports must expose `OperationDiagnostic` through the transport contract.

Set `transportDiagnostics` to `true` and update the addon to expose an additional `client.transport_diagnostic` signal. Connect before starting either a direct or a grouped request.

```gdscript
api.transport_diagnostic.connect(func(event: Dictionary) -> void:
    print(event.operationId, " ", event.method, " ", event.path, " ", event.stage, " ", event.code)
)
```

The read-only dictionary contains the OpenAPI path template. It includes `status` when available and validated `requestId`, `responseId` and `traceId` values from recognized headers or top-level JSON fields. A valid `Retry-After` delay or IMF-fixdate adds `retryAfterSeconds` in whole seconds. A date is measured from the server's `Date` header or the system clock. Retry decisions remain with the caller.

The HTTP adapter emits `request_sent` only after Godot accepts the request and `response_received` on receipt of a complete HTTP response. Each retry starts with fresh correlation data. Joined reads and custom transports that only implement `request` produce no synthetic network events. Failed calls report validation, serialization, middleware, transport, receive, HTTP, JSON, schema or processing errors and keep the original response. An HTTP error with a malformed payload can report both failures. The addon sends no telemetry automatically.

With diagnostics enabled, a failed `Http.Response` also provides `call_failure()` without requiring a signal listener. The grouped wrapper exposes it through `result.response`. Only `failure.diagnostic` is suitable for telemetry. The typed `failure.code` identifies the final error. The local `failure.cause` points to the original response with its native result, schema issues and private payload.

```gdscript
var failure: Http.CallFailure = result.response.call_failure()
if failure != null and failure.code == Http.DiagnosticCode.INVALID_JSON:
    print(failure.diagnostic)
```

Declared required response headers are checked case-insensitively, including on empty responses. HEAD, 204, 205 and 304 skip payload decoding even when a range or default schema matches.

## Tests

Set `GODOT_BIN` to the Godot console executable and run `dotnet test tests/ValIO.Generators.GDScript.Tests` from the repository root. Native execution tests are skipped if Godot is missing. The integration fixture starts Kestrel on a loopback port and verifies the actual request path, query, headers and body. Run the separate [transport tests](../../godot/README.md#runtime-tests) to cover cancellation, middleware and concurrent reads.
