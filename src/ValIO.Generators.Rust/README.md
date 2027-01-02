# ValIO.Generators.Rust

The **Rust** generator plugin (`LanguageId = "rust"`). Generates Serde models and a Reqwest client
(tokio async).

- HTTP client: Reqwest. Serialization: Serde. Options (e.g. `crateName`, `anyMapping`) — see `Options/`.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).

## Reqwest path parameters

Pass raw path arguments. The generated client percent-encodes each UTF-8 value once and reuses it for repeated placeholders. For example, an argument of `a/b?c%2F` reaches the server as `a%2Fb%3Fc%252F`. Arrays use the separators declared by simple, label or matrix style.

Keep the generated `src/valio_path.rs` alongside the `src/api` directory. Clients with path parameters load this private module automatically. A complete segment of `.` or `..` causes a Reqwest URL error before dispatch because URL parsing would change the selected resource.
This check includes percent-encoded dot segments. Dots inside exploded label values are escaped, so
`["a.b", "c"]` and `["a", "b", "c"]` produce `.a%2Eb.c` and `.a.b.c` respectively.

## Successful responses

The client checks the HTTP status with Reqwest before reading the body. HEAD and exclusively bodyless operations return `Result<(), reqwest::Error>`. A declared schema on status 204 or 205 has no effect on the payload type.

Operations with both typed and empty successes return `Result<Option<T>, reqwest::Error>`. A `200` with a declared JSON body returns `Some(value)` after decoding. An empty `2XX` range covering other successes returns `None`. Conversely, a typed `2XX` range skips exact empty statuses as well as 204 and 205. A present JSON null stays distinct from a missing body when the schema is nullable.

The generated function selects one success payload type. It uses a `default` schema only when no explicit success code or range is declared.

## Reqwest transport diagnostics

Set the Rust plugin option `"transportDiagnostics": true` to generate an observer entry point for each operation. The option defaults to `false`.

Register the generated runtime with `pub mod valio_transport_diagnostics;` in the crate root alongside the generated API and model modules. The runtime uses `reqwest` and `serde_json`. An existing `get_user_by_id` operation also exposes `get_user_by_id_with_diagnostics` with a final observer argument.

```rust
let observer = |event: valio_transport_diagnostics::ValioCallDiagnostic| {
    eprintln!("{event:?}");
};
let user = api::users::get_user_by_id_with_diagnostics(&client, &base_url, id, Some(&observer)).await?;
```

Events carry the operation identifier, HTTP method, OpenAPI route template, response status when available, and validated correlation IDs from `X-Request-Id`, `X-Response-Id`, `X-Trace-Id`, or `traceparent`. Reqwest applies the configured client's default headers internally. A server can echo an ID in a response header to make it available to the observer.

The observer receives events for dispatch, received response headers, and failures at native request construction, serialization, transport, HTTP status checking, or body handling. Reqwest selects which statuses return native errors. Serde distinguishes invalid JSON syntax from deserialization failures for the declared Rust type. Dropping an in-flight future reports `cancelled` once that future has entered transport or body reception.
