# ValIO.Generators.Php

The **PHP** generator plugin (`LanguageId = "php"`). Generates models and a Guzzle-based client (PSR-7).

- HTTP client: Guzzle. Options (e.g. `namespace`, `useHttpClient`, `generateComposerJson`) — see `Options/`.

### Request and model contracts

Generated clients use the declared OpenAPI names for path substitutions, query parameters, and headers. Scalar path values are encoded as URI components, and backed enum values travel in their declared string or integer form. The client supports `simple`, `label` and `matrix` for scalar paths and arrays of scalars. Array items are escaped before adding delimiters, so `['a/b', 'c,d']` becomes `a%2Fb,c%2Cd` in simple style or `;key=a%2Fb;key=c%2Cd` for an exploded matrix parameter named `key`. Generation rejects object-valued paths. Named value schemas use their underlying PHP types. DTOs with renamed properties use `JsonSerializable` to preserve the original JSON keys while keeping their public PHP property names.

JSON requests use the declared media type, including `+json` media. A nullable JSON body can carry an explicit `null`, and an optional omitted body leaves Guzzle's body options unset. Text sends scalar wire values. Binary bodies accept `SplFileInfo` and are sent as streams. Text is sent without character set conversion. Multipart bodies and custom collection serialization styles require separate handling.

Required arguments appear before omittable arguments in generated call and DTO signatures, with the original order preserved within each group. All HTTP responses remain PSR-7 responses, so callers select how to read or decode the returned media.

### Transport diagnostics

Set `transportDiagnostics: true` to generate an optional `onValioDiagnostic` constructor argument and the `Runtime/GuzzleCallDiagnostics.php` helper.

```php
$items = new \App\Generated\Api\ItemsApi(
    new \GuzzleHttp\Client(['base_uri' => 'https://api.example.com']),
    onValioDiagnostic: static function (array $diagnostic): void {
        error_log(json_encode($diagnostic, JSON_THROW_ON_ERROR));
    },
);
```

Each diagnostic includes the operation ID, HTTP method, OpenAPI path template, stage, and code. Response status, validated correlation IDs, and `retryAfterSeconds` appear when available. The `request_sent` event uses the actual PSR request from Guzzle's `on_stats` and is reported when each transfer attempt finishes. Native responses and exceptions can supply metadata when a handler omits those callbacks. Custom handlers can provide transfer statistics and response headers through Guzzle's `on_stats` and `on_headers` request options.

The generated methods keep their PSR-7 response contract and native Guzzle exceptions. Response parsing and schema validation are performed by the caller when needed. The observer receives scalar diagnostics and can fail independently of the call.

Layout: `*GeneratorPlugin.cs`, `Steps/`, `Ast/`, `Options/`.
See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md).
