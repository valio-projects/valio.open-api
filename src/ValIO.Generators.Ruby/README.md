# ValIO.Generators.Ruby

The **Ruby** generator plugin (`LanguageId = "ruby"`). Generates models and a Faraday-based client for
Ruby 3+.

Named scalar and collection schemas use native Ruby values. The model documentation expands
their underlying types. Numeric enum constants use valid names such as `State::VALUE_0`.
Optional bodies remain positional. For an optional nullable JSON body, `service.update`
omits the body and `service.update(nil)` sends JSON `null`. The client preserves declared JSON
media types (including `+json`), text content types and raw octet streams.

Pass unescaped path arguments. The client supports `simple`, `label` and `matrix` for scalar values
and arrays of scalars. Generation rejects object-valued paths. Array items are escaped before adding
delimiters, so `['a/b', 'c,d']` becomes `a%2Fb,c%2Cd` in simple style or
`;key=a%2Fb;key=c%2Cd` for an exploded matrix parameter named `key`. Query
and header keyword arguments use Ruby names while the request uses the OpenAPI wire keys.
An explicit header overrides the Faraday connection default for that request. Generated
models use their original property names when passed to `JSON.generate`. Optional fields
that were never assigned are omitted, and an explicitly assigned `nil` becomes JSON `null`.

The `moduleName` option sets the output folder. Set `transportDiagnostics` to `true` to generate an optional
observer on each Faraday service. Pass a callable with `on_valio_diagnostic:` when constructing the service.

```ruby
client = ItemsService.new(connection, on_valio_diagnostic: ->(event) { logger.info(event) })
```

Each event is a frozen hash with `operationId`, `method`, the OpenAPI `path` template, `stage` and `code`.
When available, events include the HTTP `status`, validated correlation identifiers and numeric
`retryAfterSeconds`. The existing Faraday stack controls body decoding and HTTP error handling. The
`request_sent` event records the handoff to Faraday, whose middleware and adapter may defer or retry the request.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`, `RuntimeSources/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).
