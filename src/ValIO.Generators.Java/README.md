# ValIO.Generators.Java

The **Java** generator plugin (`LanguageId = "java"`). Generates dependency-free record and enum
definitions and an OkHttp client using a caller-supplied Jackson `ObjectMapper`.

- HTTP client: OkHttp. Serialization: Jackson. Options (e.g. `package`, `useHttpClient`,
  `generateBuildFiles`) — see `Options/`.

Pass a shared `OkHttpClient` to the generated constructor. Its application/network interceptors and
`Authenticator` remain active, so the application can log, attach dynamic bearer headers and perform
bounded token refresh. Operations also have an overload accepting `Consumer<Call> callReady`; the
callback receives the actual native call before execution. Retain that call and invoke `cancel()` to
abort an active request, or pass `Call::cancel` when the operation is already canceled. A callback does
not automatically link arbitrary `CompletableFuture` cancellation to the HTTP call.

Enable `transportDiagnostics: true` to generate `ValioCallDiagnostic` and an additional constructor
accepting a final `Consumer<ValioCallDiagnostic>` argument. The original constructor remains available.
The observer receives `request_sent` before execution, `response_received` when headers arrive, and
a failure event if the operation fails. Each event includes the operation ID, verb and route template.
Available status codes, validated UUID request and response IDs, trace IDs and parsed retry delays
come from the native exchange. Payloads, resolved URLs, arbitrary headers and exception messages
stay out of events. Concurrent calls can invoke the same observer on different threads. OkHttp owns
retries and redirects within each call, so only the final response is observed.

The same flag enables typed failures, including when using the original constructor.
`ValioCallException` extends `IOException`. Invalid arguments use
`ValioCallException.InvalidRequest` (an `IllegalArgumentException`) and timeouts use
`ValioCallException.Timeout` (a `SocketTimeoutException`). Cancellation keeps the native exception.
Each wrapper exposes the observer event through `diagnostic()`. Use `diagnostic().kind()` for
`ValioCallDiagnostic.Code` or `diagnostic().code()` for the portable string. Read the original
exception locally with `getCause()`. The cause may contain private input and should stay out of logs.

Success bodies are decoded with their actual generic collection types; non-2xx responses throw
`IOException`. Optional query/header values are omitted when null and source wire names are preserved.
Each path argument stays inside the declared segment. For a simple path array, the client escapes
each value before joining them with commas. A value containing `a/b,c` becomes `a%2Fb%2Cc`.
For exploded label arrays, dots inside each value become `%2E`. For example, `["a.b", "c"]`
becomes `.a%2Eb.c` and `[1.25, -0.5]` becomes `.1%2E25.-0%2E5`.
Empty segments and dot segments produced by substitutions fail before dispatch.
Form-style query arrays repeat their name by default. Non-exploded arrays use their declared delimiter.
OkHttp forbids GET and HEAD request bodies. A required body stops generation with the operation ID.
Pass `null` for an optional body on those verbs. Supplying a value fails request validation.
For a string returned as either plain text or JSON, the client selects the decoder using the
response Content-Type and falls back to the first declared media type when the header is absent.
HEAD and bodyless successes skip decoding. A declared bodyless alternative to a typed success returns
`null`. Exact response statuses take precedence over a bodyless `2XX` range.
The application owns temporal Jackson modules and enum wire codecs; compiling model declarations does
not prove those runtime conversions. Arbitrary composition fields still use `Object` and do not enforce
exact `oneOf` matching.

Native gates in the test project use `VALIO_JAVAC`; client execution additionally requires
`VALIO_JAVA_CLASSPATH` containing real OkHttp, Okio, Kotlin standard-library and Jackson jars. No jars
are vendored. Missing opt-in variables skip the corresponding gate; invalid configured paths fail it.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).
