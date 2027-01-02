# ValIO.Generators.Dart

The **Dart** generator plugin (`LanguageId = "dart"`) generates null-safe models and a Dio client.

Octet-stream responses use `Uint8List`. Octet-stream and plain-text requests use the declared media type.
Operations that declare both a payload and a bodyless success status return a nullable result. Exact
status declarations take precedence over a `2XX` range. Optional query parameters and headers are
omitted when null.

Path parameters support `simple`, `label` and `matrix` styles. Arrays of strings, UUIDs, numbers or
booleans are encoded item by item before joining them with the style's delimiters. Generation rejects
nested arrays and nullable items without a defined path representation.
Dart's `Uri` normalizes `%2E` to a dot. To prevent ambiguous exploded label arrays, the client
throws `ArgumentError` before sending an item containing a dot with `style: label` and `explode: true`.
Simple arrays, non-exploded labels and matrix values can still contain dots.

Set `transportDiagnostics` to `true` in the Dart generator options to enable `onValioDiagnostic` on
service constructors. For example, `EntriesService(dio, onValioDiagnostic: (event) => record(event))`
reports request attempts, responses, and failures with the operation ID, HTTP method, path template,
and available status. Events include validated request, response, and trace identifiers from known
headers or the decoded response envelope, plus numeric `Retry-After` seconds when available.
The original Dio instance controls interceptors, responses, and exceptions. Observer exceptions are ignored.
The first observed call installs delegating adapter and transformer wrappers on that instance. Configure
custom components before the first observed call. Stream bodies returned to the caller retain their native
lifecycle and can continue after the call observer has finished.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).
