# ValIO.Generators.Swift

The **Swift** generator plugin (`LanguageId = "swift"`). Generates `Codable` models and a `URLSession`
client for iOS/macOS.

- HTTP client: URLSession. Serialization: Codable. Options (e.g. `moduleName`, `anyMapping`,
  `generateBuildFiles`) — see `Options/`.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).

Path parameters support `simple`, `label` and `matrix` styles. Arrays of strings, UUIDs, numbers or
booleans are encoded item by item before joining them with the style's delimiters. Generation rejects
nested arrays and nullable items without a defined path representation.
Dots inside exploded label values are percent-encoded. The arrays `["a.b", "c"]` and
`["a", "b", "c"]` produce `.a%2Eb.c` and `.a.b.c` respectively.

The client preserves the base URL prefix and
declared header names, and omits optional query parameters, headers and bodies when nil.
It sends and receives binary payloads as raw bytes and plain strings as UTF-8 text.
JSON byte strings use the configured Codable data strategy, including nullable responses. When a
typed success has a declared bodyless alternative, that status returns nil while the typed
status still uses the original payload schema. Exact status declarations take precedence over a `2XX` range.

## URLSession diagnostics

Set `transportDiagnostics` to `true` to generate `ValioTransportDiagnostics.swift` and the optional
`onValioDiagnostic` initializer argument. The default is `false`.

```swift
let api = EntriesApi(baseURL: baseURL, onValioDiagnostic: { event in
    print(event.operationId, event.stage, event.code)
})
```

Observers can run concurrently across calls. They receive the operation, method, path template,
stage, code and available HTTP status, validated correlation IDs and retry delay. A configured
observer also checks the top-level JSON envelope for missing IDs on typed JSON operations.
The client preserves URLSession and Codable results and errors. Keep native errors out of telemetry
because they may contain the URL or payload.

Set `VALIO_SWIFTC` to the Swift compiler path to run the optional in-process URLProtocol integration test.
