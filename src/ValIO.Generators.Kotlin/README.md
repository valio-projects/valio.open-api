# ValIO.Generators.Kotlin

The **Kotlin** generator plugin (`LanguageId = "kotlin"`). Generates data classes
(kotlinx.serialization) and an OkHttp client.

- HTTP client: OkHttp. Serialization: kotlinx.serialization. Options (e.g. `package`, `serialization`,
  `generateBuildFiles`) — see `Options/`.

Set `transportDiagnostics` to `true` to generate an optional `onValioDiagnostic`
constructor parameter. The observer receives immutable `ValioCallDiagnostic`
values with the operation, HTTP method, OpenAPI path template, phase, code,
and available response status. It also receives validated correlation IDs
and a normalized `Retry-After` delay when those headers are present. Use
`event.kind` for `ValioCallCode` or `event.code` for the portable string.

The flag enables typed failures even when the observer is omitted. `ValioCallException`
extends `IOException`. Invalid arguments use `ValioCallException.InvalidRequest`
(an `IllegalArgumentException`) and socket timeouts use `ValioCallException.Timeout`
(a `SocketTimeoutException`). Coroutine cancellation and coroutine deadlines keep
their native exceptions. The wrapper's `diagnostic` property carries the same event
as the observer. The original `cause` can contain private values and should stay out
of logs.

Path substitutions stay inside the declared segment. For a simple path array, the client
escapes each value before joining them with commas. A value containing `a/b,c` becomes
`a%2Fb%2Cc`. For exploded label arrays, dots inside each value become `%2E`. For example,
`["a.b", "c"]` becomes `.a%2Eb.c` and `[1.25, -0.5]` becomes `.1%2E25.-0%2E5`.
Empty segments and dot segments produced by substitutions fail before dispatch.
OkHttp forbids GET and HEAD request bodies. A required body stops generation with the operation ID.
Omit an optional body on those verbs. Supplying a non-null value fails request validation.
For a string returned as either plain text or JSON, the client selects the decoder using the
response Content-Type and falls back to the first declared media type when the header is absent.
Optional query and header
parameters are omitted when null. Form-style query arrays repeat their name by
default. Non-exploded arrays use their declared delimiter. HEAD and bodyless
successes skip decoding. A declared bodyless alternative to a typed success
returns `null`. Exact response statuses take precedence over a bodyless `2XX` range.

The optional `NativeIntegration` test uses `VALIO_KOTLIN_JAVA` for the JDK executable,
`VALIO_KOTLIN_COMPILER_CLASSPATH` for the Kotlin compiler dependencies,
`VALIO_KOTLIN_SERIALIZATION_PLUGIN` for the compiler plugin jar and
`VALIO_KOTLIN_CLASSPATH` for the runtime dependencies. Use absolute paths and
the platform classpath separator. The test only sends requests to a loopback server.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).
