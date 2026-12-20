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
        "generateContracts": true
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

Each operation offers a direct method and an optional method ending in `_request`. Set `generateContracts` to false for direct methods only. Grouped requests expose separate path, query and header models when needed. The generated response contains the decoded success type, status, headers, error and raw bytes.

For JSON object responses, typed readers such as `result.as_http_409()`, `result.as_http_4xx()` and `result.as_http_default()` check the status and validate the model. An exact status takes precedence over a range, and a range takes precedence over the default. Mixed success types expose their own readers, such as `result.as_http_200()`. A mismatch returns null. A network failure never selects an HTTP fallback. The original error remains in `result.response.data`. Treat diagnostic payloads as sensitive.

Configure [bearer tokens, middleware and concurrent queries](../../godot/README.md) once per transport. See [form and file examples](../../godot/forms.md) for URL encoding and multipart uploads. A custom transport implements the abstract `request` method. Scripts use local preloads so that two generated APIs can coexist without competing global class names.

## Model rules

- The parser builds ValIO IR. Steps construct typed AST declarations, statements and expressions. Only the renderer writes GDScript syntax. Public declarations retain schema and operation descriptions as `##` comments.
- Use `from_dict` when reading JSON. Invalid required fields or incompatible values return null. An omitted optional field and an explicit nullable value serialize differently. Reading a schema default does not insert a missing optional field into the outgoing JSON.
- For a manually constructed request body, assign every required field without a schema default, including false, zero and explicit null. The client rejects incomplete models before sending. Nullable primitive fields provide a typed reader such as `model.get_discount_or(0)`. It preserves a valid zero or false, reads a declared default and leaves the wire representation unchanged.
- Numeric strings are converted for numeric fields. A string identifier such as `"00123"` stays a string. Send large integer identifiers as strings to keep their precision across JSON parsers.
- Named unions expose branch checks and typed accessors. See the [schema](../../tests/ValIO.Generators.GDScript.Tests/Runtime/union.yaml) and [round-trip tests](../../tests/ValIO.Generators.GDScript.Tests/Runtime/union_test.gd) for ambiguity, discriminators and shared fields.
- Nullable primitive values and open JSON use `Variant`. Godot limits nested collection type hints. The decoder still checks elements. Recursive references can use a dynamic resource load to avoid a preload cycle.
- Check generator warnings for skipped operations. The decoder implements the supported IR checks, including primitive kinds, ranges and lengths. It does not evaluate arbitrary JSON Schema regular expressions. The transport buffers payloads in memory.

## Tests

Set `GODOT_BIN` to the Godot console executable and run `dotnet test tests/ValIO.Generators.GDScript.Tests` from the repository root. Native execution tests are skipped if Godot is missing. The integration fixture starts Kestrel on a loopback port and verifies the actual request path, query, headers and body. Run the separate [transport tests](../../godot/README.md#runtime-tests) to cover cancellation, middleware and concurrent reads.
