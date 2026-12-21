# ValIO.Generators.CSharp

The **C#** generator plugin (`LanguageId = "csharp"`). Generates POCO/record models and a typed
`HttpClient` client using `System.Text.Json`.

- HTTP client: `HttpClient`. Serialization: System.Text.Json.
- Options (e.g. `namespace`, model type, accessors, validation attributes) — see `Options/`.

Layout: `*GeneratorPlugin.cs` (entry point), `Steps/`, `Ast/` (nodes, builders, renderers), `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).

## Detailed HTTP validation

Set `"detailedValidation": true` in the C# generator options to emit structured checks. The default is `false`, which keeps the existing argument and HTTP exceptions. This switch is independent of `generateValidationAttributes` and `useRequired`.

The client checks path, query and header parameters and the request body before dispatch. It checks declared required response headers and validates typed JSON before deserialization. This catches omitted members even when the CLR property has an initializer. The checks cover nullability, arrays, dictionaries, generated model properties, enum membership, finite numbers, numeric limits, string lengths and patterns. A call reports up to 64 issues and traverses at most 64 levels.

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

Body-only methods still throw `ApiException` for non-success statuses. In detailed mode they omit the URI, reason phrase and raw error body. With `generateResponseMetadata`, the `WithResponse` methods check the bounded JSON selected by status and media type, including declared error payloads. An oversized selected body reports `BODY_TOO_LARGE`. Raw streaming responses remain unread. Nested property checks rely on the generated models' schema attributes. External CLR contracts retain their own serializer behavior.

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
