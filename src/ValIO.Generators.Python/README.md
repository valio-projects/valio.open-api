# ValIO.Generators.Python

The **Python** generator plugin (`LanguageId = "python"`). Generates Pydantic models and an `httpx`
client (async or sync).

- HTTP client: httpx (`AsyncClient` / `Client`). Validation/models: Pydantic v2.
- Options (e.g. `pythonVersion`, `httpxMode`, `validator`, `rootModule`) — see `Options/`.

Set `transportDiagnostics` to `true` to generate an optional synchronous observer for both client modes.
The option defaults to `false`. Each call still uses the supplied client's native HTTPX method.
HTTPX owns authentication, redirects, hooks and internal retries.

```python
from generated.api.transport_diagnostics import valio_failure

events = []
api = RecordsApi(client, on_valio_diagnostic=events.append)
try:
    record = api.get_record(record_id, x_request_id=request_id)
except Exception as error:
    failure = valio_failure(error)
    if failure is not None:
        print(failure.operationId, failure.stage, failure.code, failure.status)
    raise
```

The observer receives an immutable mapping containing the operation ID, HTTP method, route template,
stage, code and available status, validated correlation IDs and retry delay in seconds.
`request_sent` marks the handoff to HTTPX. The final `response_received` and failure events
use the actual HTTPX request when available, so changes by request hooks take effect.
`valio_failure(error)` returns a typed `ValioCallFailure` when the original exception supports
attached metadata. Forward only the diagnostic to telemetry. Native exceptions retain request
and response details that may contain sensitive data.

The client encodes path parameters as segments, with separate escaping for each simple array item.
Optional query and header parameters are omitted when absent. Declared text and octet-stream
responses use HTTPX text and bytes respectively. HEAD, 204, 205 and declared bodyless
success responses return `None` after required header checks. An exact status takes
precedence over a `2XX` range. A method that returns `int | None` for a 200 count and
a 204 acknowledgement still rejects JSON `null` when the 200 schema requires an integer.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).
