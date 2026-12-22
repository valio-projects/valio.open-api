# ValIO.Generators.CSharp

The **C#** generator plugin (`LanguageId = "csharp"`). Generates POCO/record models and a typed
`HttpClient` client using `System.Text.Json`.

- HTTP client: `HttpClient`. Serialization: System.Text.Json.
- Options (e.g. `namespace`, model type, accessors, validation attributes) — see `Options/`.

Layout: `*GeneratorPlugin.cs` (entry point), `Steps/`, `Ast/` (nodes, builders, renderers), `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).

## Detailed HTTP validation

Set `"detailedValidation": true` in the C# generator options to emit structured checks. The default is `false`, which keeps the existing argument and HTTP exceptions. This switch is independent of `generateValidationAttributes` and `useRequired`.

The client checks path, query and header parameters and the request body before dispatch. It checks required and typed response headers and validates typed JSON before deserialization. This catches omitted members before CLR initializers can hide them. A call reports up to 64 issues and traverses at most 64 levels.

Each generated client publishes an operation's rules in a nested class. For example, a method named `Submit` with a query argument named `page` exposes `SubmitRules.query_page`. The ordinary and response-aware methods use the same read-only lists. Index zero describes the outer value. Each following index describes one level of array items or dictionary values.

```csharp
var page = OrdersClient.SubmitRules.query_page[0];
var minimum = page.Min;
int? declaredDefault = page.HasDefault ? page.GetDefault<int?>() : null;
var responseRules = OrdersClient.SubmitRules.SuccessBody;
```

The other parameter prefixes are `path_` and `headers_`. `RequestBody` and `SuccessBody` exist for declared body types. Separate status and media schemas have names such as `Response409_1`. Typed response headers use `ResponseHeader0`, `ResponseHeader1` and subsequent declaration indices. The first rule exposes the original `WireName`, `MediaType` and `StatusCode` where applicable. Generated properties carry public `ApiValidationRuleAttribute` instances, ordered by `Level`.

- `DefaultJson` is null for an absent keyword and contains the JSON text `"null"` for a declared null. Zero, false and empty strings remain distinct. `GetDefault<T>()` deserializes a fresh copy. The detailed client does not apply schema defaults to method arguments or initialize model fields from them. For optional non-nullable model fields with defaults, leave the CLR value null to omit the field. Explicit nullable fields retain their null semantics. Outside detailed validation, the existing typed model initializers remain enabled.
- `generateValidationConstants` exports model fields such as `Order.QuantityConstants.ExclusiveMin`, `MultipleOf`, `Format`, `DefaultJson` and a typed `DefaultValue` when a valid initializer exists. `generateValidationAttributes` includes `OpenApiStringAttribute` for Unicode-aware DataAnnotations and a typed `Range` for numeric bounds.
- Numeric rules compare inclusive and exclusive bounds and `multipleOf` against invariant round-trip request scalars or original JSON numeric tokens. Decimal responses that would round to fit the CLR type report `PRECISION`. Constrained floating-point tokens are limited to 1024 characters and exponents from −2048 to 2048. String lengths count Unicode scalar values. Patterns search using culture-invariant .NET regular expressions with a 100 ms timeout. An invalid expression or timeout fails validation.
- Arrays preserve `minItems`, `maxItems` and `uniqueItems`. Uniqueness compares JSON values structurally. Dictionaries and generated objects honor `minProperties` and `maxProperties`. Unrecognized string formats remain available through `Format` without enforcing extra checks.
- HTTP scalars use invariant formatting. JSON byte strings and HTTP byte-string parameters use base64. Arrays of unsigned 8-bit integers use `List<byte>` to preserve numeric array semantics. URL-encoded and multipart forms repeat scalar array fields and omit null entries. URL-encoded forms support flat scalar values and scalar arrays. Response headers support typed scalars, simple comma-separated or repeated array values and JSON content declarations. Header validation chooses the exact status before a status family and the default declaration.
- Named scalar, array and dictionary components expand to their underlying CLR types at each use site. Configured `externalTypes` take precedence. Recursive DTOs can refer back to a named model. A cycle made solely of aliases cannot be expanded to a finite CLR type.

## Text and binary bodies

These media types work with either validation profile.

- `text/plain` transmits unquoted strings and invariant scalar values. The client uses UTF-8 by default and honors a declared charset. A zero-byte text response is an empty string. Whitespace, embedded quotes and line breaks in string bodies are preserved.
- `application/octet-stream` transmits `byte[]` directly. The ordinary download method returns an unread `HttpResponseMessage` for the caller to dispose. Its `WithResponse` companion reads up to `responseMetadataMaxBodyBytes` plus one byte to detect overflow. Use `TryGetBody<byte[]>` to retrieve a confirmed, bounded payload. An oversized payload reports `BODY_TOO_LARGE` with detailed validation enabled. Otherwise the response still exposes headers and status without a confirmed body.
- If an operation declares compatible JSON and text schemas for one success status, the ordinary method prefers JSON in its Accept header. Different result types still require an explicit union.

## Validation diagnostics

```csharp
try
{
    await client.Submit(order);
}
catch (ApiValidationException error)
{
    foreach (var issue in error.Issues)
    {
        logger.LogWarning(
            "{Operation} {Stage} {StatusCode} {Path} {Code} expected {Expected} received {Actual}",
            issue.Operation, issue.Stage, issue.StatusCode, issue.Path, issue.Code, issue.Expected, issue.Actual);
    }
}
```

`error.Code` is `INVALID_REQUEST` or `INVALID_RESPONSE`. The stage is `request` or `response`, and the numeric status is zero before dispatch. Each issue has a rule code such as `REQUIRED`, `TYPE_MISMATCH`, `MIN_LENGTH`, `ENUM` or `INVALID_JSON`. Paths use declared wire names, for example `request.query.page`, `request.headers["X-Trace"]`, `response.body.items[2].quantity` and `response.body.map[*]`. Dictionary keys are hidden. The optional `Limit` and `Length` fields report a violated bound and a nonsensitive string length.

The exception contains no request URI, header values, raw bodies or parser exceptions. By default `issue.GetValue()` returns null. To inspect a known nonsensitive number or boolean locally, configure exact paths when constructing the client.

```csharp
var client = new OrdersClient(httpClient)
{
    ValidationOptions = new ApiValidationOptions("request.query.page", "response.body.items[2].quantity")
};
```

Only the selected scalar is available through the method. It stays out of the issue's public properties and string representation. Strings, objects, header values, dictionary entries and credential-like paths remain excluded. Keep the selection restricted to fields known to be safe.

Body-only methods throw `ApiException` for non-success statuses after header validation. In detailed mode they omit the URI, reason phrase and raw error body. With `generateResponseMetadata`, the `WithResponse` methods check the bounded representation selected by status and media type, including declared error payloads. An oversized selected body reports `BODY_TOO_LARGE`. Raw streaming responses remain unread. Nested property checks rely on the generated models' schema attributes. External CLR contracts retain their own serializer behavior.

If a schema named `JsonElement` represents arbitrary JSON, map it to the framework type to preserve undeclared fields and arrays across reads and writes.

```json
{
  "detailedValidation": true,
  "externalTypes": {
    "JsonElement": "global::System.Text.Json.JsonElement"
  }
}
```

The client treats this value as opaque and reports only the containing field path. Use `JsonElement.Clone()` to keep a value beyond its source document's lifetime. An uninitialized or disposed element is rejected before dispatch.
