---
title: Options reference
description: Every per-plugin option, with defaults and choices.
sidebar:
  order: 5
---

The `options` block on a project is an object keyed by option name.
Each plugin declares its own option set in an `OptionsDescriptor.cs`
class — that file is the source of truth for the tables below. This
page collates every option for every registered language plugin, with
defaults, choices, and short descriptions.

Two conventions apply across all plugins:

- **Option keys are camelCase**, e.g. `transports`, `useTanStackQuery`.
  Keys are case-sensitive at parse time.
- Each plugin validates its own keys. Check the descriptor before adding
  options. A plugin can reject an unknown key during generation.

The "Kind" column matches the `OptionKind` enum in
`ValIO.Core/Plugins/OptionDescription.cs`:

- `String` — free-form text.
- `Bool` — `true` / `false`.
- `EnumSingle` — exactly one of the listed `Choices`.
- `EnumMulti` — an array of values from `Choices` (a single string
  is auto-promoted to a one-element array).

## HTTP transport diagnostics

The boolean option `transportDiagnostics` defaults to `false`. C#, F#, TypeScript, Java, Kotlin,
Swift, Dart, Python, Ruby, PHP, Rust, GDScript and C++ support this common option. Each SDK exposes an
observer, signal or companion appropriate to the native client. Check the [transport matrix](https://github.com/valio-projects/valio.open-api/blob/main/docs/TRANSPORT_DIAGNOSTICS.md)
for callback names, typed errors, retry metadata and boundaries. Supply a long-lived application
observer and export approved metadata only. The option never retries a write.

## TypeScript

Source: `src/ValIO.Generators.TypeScript/Options/TypeScriptOptionsDescriptor.cs`

| Name           | Kind        | Default | Choices                                                                                              | Description                                                                |
|----------------|-------------|---------|------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------|
| `transports`   | EnumMulti   | `fetch` | `fetch`, `axios`, `ky`, `undici`, `ofetch`, `got`, `angular-rxjs`, `angular-promise`, `solid`, `nextjs`        | HTTP client library/libraries to generate. At least one required.          |
| `enumFormat`   | EnumSingle  | `union` | `union`, `enum`, `constObject`                                                                       | How OpenAPI enums are represented in TS.                                   |
| `validation` | EnumSingle | _none_ | `zod3`, `zod4`, `valibot`, `typebox` | Validator for generated runtime schemas. |
| `detailedValidation` | Bool | `false` | `true`, `false` | Report structured request and response issues. Defaults to Zod 4 if enabled without an explicit validator. |
| `dateTimeAdapter` | EnumSingle | `none` | `none`, `date`, `dayjs`, `luxon`, `temporal` | Add a companion model and Zod 4.1+ codec for offset date-times. |
| `calendarAdapter` | EnumSingle | `none` | `none`, `temporal` | Project date and time to Temporal.PlainDate and Temporal.PlainTime. |
| `durationAdapter` | EnumSingle | `none` | `none`, `temporal` | Convert whole unsigned RFC 3339 duration units to Temporal.Duration. |
| `transportDiagnostics` | Bool | `false` | `true`, `false` | Enable typed diagnostic events on the selected HTTP clients. |
| `axiosDiagnostics` | Bool | `false` | `true`, `false` | Enable diagnostics for Axios only. |
| `transportOpenTelemetry` | Bool | `false` | `true`, `false` | Include HTTP observations and a configurable OpenTelemetry bridge. |
| `signalRDiagnostics` | Bool | `false` | `true`, `false` | Emit hub lifecycle, protocol and invocation observations. |
| `signalRValidation` | Bool | `false` | `true`, `false` | Validate positional arguments, results and notifications with Zod 3 or 4. Enables hub diagnostics. |
| `signalROpenTelemetry` | Bool | `false` | `true`, `false` | Emit hub observations, metrics and invocation trace propagation. |
| `signalRFrameworks` | EnumMulti | _none_ | `react`, `vue`, `angular`, `solid`, `svelte` | Emit selected reactive snapshot bindings. Enables hub diagnostics. |
| `queryWrapper` | EnumSingle  | _none_  | `tanstack-react`, `tanstack-vue`, `tanstack-angular`, `tanstack-solid`, `tanstack-svelte`, `swr`     | Client wrapper integration. Depends on `transports`.                       |
| `mocks`        | EnumSingle  | _none_  | `msw`                                                                                                | Generate mock handlers alongside clients. Aliased as `mockLibrary`.        |
| `resultTypeSuffix` | EnumSingle | `Results` | `Result`, `Results`, `Response`, `Responses`                                                      | Suffix for the per-operation result-union type name (`{Operation}Results`). Custom strings also accepted. Aliased as `resultSuffix`. |
| `uuidFormat`   | EnumSingle  | `guid`  | `guid`, `string`, `regex`                                                                            | How `Guid`/`Uuid` fields are validated: `guid` = built-in uuid validator (`z.string().uuid()`); `string` = no refinement; `regex` = a shared format-regex constant emitted to `{schemasPath}/formats.ts`. |

Aliases accepted on input: `zod` → `zod3`; `tanstack` or `react-query` →
`tanstack-react`; `angular` → `angular-rxjs`; `angular-async` →
`angular-promise`; `solidstart` / `solid-start` → `solid`;
`@sinclair/typebox` → `typebox`.

`resultTypeSuffix` controls only the **union alias** name —
e.g. `LookupDictionaryItemsByIdResults`. The per-status variant interfaces it
unions keep their fixed `Result` base (`...Result200`, `...ResultOther`). The
four presets are matched case-insensitively and normalised to PascalCase; any
other non-empty value is accepted verbatim (first letter capitalised) so you can
resolve clashes with a generated model that already owns the `...Result` name.

`uuidFormat` picks how `Guid`/`Uuid`-typed fields validate. With `regex`, a single
constant file is emitted to `{schemasPath}/formats.ts` (`UUID_PATTERN` +
`UUID_REGEX`) and imported wherever a uuid field appears — Zod/Valibot use
`UUID_REGEX`, TypeBox uses `UUID_PATTERN` — so the pattern is defined once:

```ts
// schemas/formats.ts
export const UUID_PATTERN = "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$";
export const UUID_REGEX = new RegExp(UUID_PATTERN);
// → z.string().regex(UUID_REGEX) / v.pipe(v.string(), v.regex(UUID_REGEX)) / Type.String({ pattern: UUID_PATTERN })
```

Validation schemas are written to a root **`schemas/`** folder (sibling of
`models/`, `endpoints/`, `index.ts`). Override the location with
`fileOrganization.schemasPath` (default `"schemas"`).

```json
{
  "language": "typescript",
  "schema":   "./openapi.json",
  "outputPath": "./src/api",
  "options": {
    "transports":      ["axios", "fetch"],
    "validation":      "zod4",
    "queryWrapper":    "tanstack-react",
    "enumFormat":      "enum",
    "mocks":           "msw",
    "resultTypeSuffix": "Results",
    "uuidFormat":      "regex"
  }
}
```

#### Custom axios instance

When `axios` is among the `transports`, an optional `axios` object lets you swap
the global `axios` import for your own pre-configured instance (interceptors,
`baseURL`, auth, …):

```json
{
  "options": {
    "transports": ["axios"],
    "axios": {
      "customInstancePath": "@shared/api/api-mutator.ts",
      "customInstanceName": "apiMutator"
    }
  }
}
```

Each generated `*.axios.ts` then imports the instance as a **named** export and
assigns it to the local `axiosInstance` variable used for every request:

```ts
import { apiMutator } from "@shared/api/api-mutator"; // .ts/.tsx extension is stripped
import type { AxiosRequestConfig, AxiosInstance } from "axios";
// ...
const axiosInstance: AxiosInstance = apiMutator;
```

Both `customInstancePath` and `customInstanceName` are required together —
supplying only one is a configuration error. When the `axios` object is omitted,
clients fall back to `import axios from "axios"`.

#### Unwrapping results in TanStack Query hooks

For operations with a response union, generated clients return
`{Operation}Results` (`{ status, body, isSuccessful, isFailed }`) for HTTP
responses, including HTTP errors. By default, `tanstack-react` hooks pass that
object through and TanStack Query caches it as successful data. Use the optional
`tanstack` object to name a function that returns the success body or throws.

```json
{
  "options": {
    "transports": ["axios"],
    "queryWrapper": "tanstack-react",
    "tanstack": {
      "resultUnwrapPath": "@shared/api/valio.ts",
      "resultUnwrapName": "unwrapValioResult"
    }
  }
}
```

Each hook module with a result union imports the function as a **named** export
and strips the `.ts` or `.tsx` extension from its path. Ordinary and infinite
`queryFn` callbacks and `mutationFn` callbacks apply the function.
`get…QueryOptions` and the prefetch helpers use the same callbacks.

```ts
import { unwrapValioResult } from "@shared/api/valio";
// ...
queryFn: (context) => GetUser(params, options?.request, context.signal).then(unwrapValioResult),
// ...
export type GetUserQueryResult = Extract<GetUserResults, { isSuccessful: true }>["body"];
```

The hook data (`TData`) is the union of successful response bodies. The unwrap
function must return the success body or throw. Its signature can be
`<T extends { isSuccessful: boolean; body: unknown }>(result: T) => Extract<T, { isSuccessful: true }>["body"]`.
The error type stays `Error`.

TanStack Query reserves `undefined` for missing data. After unwrapping, ordinary
and infinite queries cache a successful empty response as `null`. This includes
HEAD, documented `204` and `205` responses even with a schema, and empty
successes covered by a `2XX` range. For example, a string on `200` with an
empty `2XX` fallback gives `{Hook}QueryResult` the type `string | null`.
Mutations preserve `undefined` for the same empty success.

- Both keys are required together; supplying only one is a configuration error
  and leaves the output unchanged.
- Only `tanstack-react` implements it; configuring it with another (or no)
  `queryWrapper` is a configuration error.
- A client returning `Promise<void>` has no union to unwrap. Its queries
  resolve to `null` and its mutations retain `void` with either setting.
- Without the `tanstack` object the hook files are byte-for-byte unchanged.

### Detailed validation for HTTP and query hooks

Set `detailedValidation` in the project’s flat `options` object. With this flag
enabled, the generator defaults to Zod 4. Install the selected library alongside
your transports. A single query wrapper uses one transport.

```json
{
  "language": "typescript",
  "schema": "./openapi.json",
  "outputPath": "./client",
  "generateModels": true,
  "generateClients": true,
  "options": {
    "detailedValidation": true,
    "validation": "zod4",
    "transports": ["axios", "fetch"],
    "queryWrapper": "tanstack-react",
    "queryTransport": "fetch"
  }
}
```

A `ValioValidationError` carries a bounded list of issues. Each issue records
the operation ID, stage, status, absolute path, normalized code, expected and
actual type. Recognized native codes are available as `validatorCode`. Use the
path for form mapping and the code for localization. For example, an invalid
element can produce `TYPE_MISMATCH` at `response.body.items[1].quantity`.
A query or mutation can catch this error without parsing the message.
For local checks, import `validate<Operation>Request` from the generated
index and call it with the same parameters before triggering a query or mutation.
It returns without sending traffic or throws the same structured error.
Detailed prefetch helpers also surface validation failures. The validator
stops at the first failing parameter group. Individual validators can report
different numbers of issues.

## C#

Source: `src/ValIO.Generators.CSharp/Options/CSharpOptionsDescriptor.cs`

Pass these options directly in the project's `options` object.

| Name | Kind | Default | Description |
| --- | --- | --- | --- |
| `namespace` | String | `Generated` | Overrides the shared namespace. |
| `nullableReferenceTypes` | Bool | `true` | Emit nullable annotations. |
| `propertyAccessor` | EnumSingle | `Set` | Choose `Set` or `Init`. |
| `useRequired` | Bool | `false` | Require properties at initialization. |
| `useSealed` | Bool | `false` | Seal generated model classes. |
| `modelType` | EnumSingle | `Class` | Only classes are currently supported. |
| `generateEqualityMembers` | Bool | `true` | Generate value comparisons. |
| `generateValidationAttributes` | Bool | `false` | Add validation attributes. |
| `transportDiagnostics` | Bool | `false` | Observe generated HTTP call boundaries and retain the original exceptions. |
| `generateSignalRHubs` | Bool | `false` | Generate typed ASP.NET Core hub bases and server-to-client contracts. |
| `signalRDiagnostics` | Bool | `false` | Generate client callbacks and server filters for the selected SignalR surfaces. |
| `signalROpenTelemetry` | Bool | `false` | Add optional Activity and Meter instrumentation to SignalR diagnostics. |
| `detailedValidation` | Bool | `false` | Check arguments before dispatch and declared headers and typed JSON responses before conversion. |

```json
{
  "language": "csharp",
  "schema": "./openapi.json",
  "outputPath": "./MyOrg.Api.Client/Generated",
  "generateModels": true,
  "generateClients": true,
  "options": {
    "namespace": "MyOrg.Api.Client",
    "detailedValidation": true,
    "nullableReferenceTypes": true
  }
}
```

Catch `ApiValidationException` and log the individual properties of each
entry in `Issues`. Use `Operation`, `Stage`, `StatusCode`, `Path`, `Code`,
`Expected` and `Actual`. The stage is `request` or `response`. Zero status
means no HTTP response was received. `ValidationOptions` can allow exact
paths for local inspection of numbers and booleans through `GetValue()`.
External DTOs keep their own serialization contracts. Streaming bodies are
left for the caller to consume.

For both languages, keep raw input out of logs. Prefer a small set of labels
such as operation, stage and code for metrics. Reserve field paths and
correlation IDs for individual log or trace records.

## Java

Source: `src/ValIO.Generators.Java/Options/JavaOptionsDescriptor.cs`

| Name                 | Kind        | Default                 | Choices  | Description                                                    |
|----------------------|-------------|-------------------------|----------|----------------------------------------------------------------|
| `package`            | String      | `com.example.generated` | —        | **Required.** Root Java package (e.g. `com.example.api`).      |
| `useHttpClient`      | EnumSingle  | `okhttp`                | `okhttp` | HTTP client implementation. Only `okhttp` is currently wired.  |
| `generateBuildFiles` | Bool        | `false`                 | —        | Also emit `build.gradle.kts` + `gradle.properties`.            |

Aliases accepted: `okhttp3`, `ok-http` → `okhttp`.

```json
{
  "language":   "java",
  "schema":     "./openapi.json",
  "outputPath": "./generated-java",
  "options": {
    "package":            "com.example.api",
    "useHttpClient":      "okhttp",
    "generateBuildFiles": true
  }
}
```

## Kotlin

Source: `src/ValIO.Generators.Kotlin/Options/KotlinOptionsDescriptor.cs`

| Name                 | Kind        | Default                 | Choices                       | Description                                                |
|----------------------|-------------|-------------------------|-------------------------------|------------------------------------------------------------|
| `package`            | String      | `com.example.generated` | —                             | **Required.** Root package name.                           |
| `serialization`      | EnumSingle  | `kotlinx`               | `kotlinx`, `moshi`, `gson`    | Serialization library. Only `kotlinx` is fully supported.  |
| `generateBuildFiles` | Bool        | `false`                 | —                             | Emit `build.gradle.kts` alongside sources.                 |

Aliases accepted: `kotlinx-serialization`, `kotlinx.serialization` →
`kotlinx`.

```json
{
  "language":   "kotlin",
  "schema":     "./openapi.json",
  "outputPath": "./mobile/src/main/kotlin/generated",
  "options": {
    "package":            "com.example.api",
    "serialization":      "kotlinx",
    "generateBuildFiles": true
  }
}
```

## Python

Source: `src/ValIO.Generators.Python/Options/PythonOptionsDescriptor.cs`

| Name            | Kind        | Default     | Choices                                | Description                                                              |
|-----------------|-------------|-------------|----------------------------------------|--------------------------------------------------------------------------|
| `pythonVersion` | EnumSingle  | `3.11`      | `3.10`, `3.11`, `3.12`, `3.13`         | **Required.** Target Python version. Generated syntax assumes 3.10+.     |
| `httpxMode`     | EnumSingle  | `async`     | `async`, `sync`                        | **Required.** Generate `httpx.AsyncClient` or `httpx.Client` clients.    |
| `validator`     | EnumSingle  | `pydantic`  | `pydantic`, `msgspec`                  | **Required.** Model validator library. Only Pydantic v2 is wired today.  |
| `rootModule`    | String      | `generated` | —                                      | **Required.** Top-level Python module/package name.                      |

Aliases accepted: `pydantic2`, `pydantic-v2` → `pydantic`.

```json
{
  "language":   "python",
  "schema":     "./openapi.json",
  "outputPath": "./python_sdk",
  "options": {
    "pythonVersion": "3.12",
    "httpxMode":     "async",
    "validator":     "pydantic",
    "rootModule":    "my_api_client"
  }
}
```

## PHP

Source: `src/ValIO.Generators.Php/Options/PhpOptionsDescriptor.cs`

| Name                   | Kind        | Default        | Choices              | Description                                              |
|------------------------|-------------|----------------|----------------------|----------------------------------------------------------|
| `namespace`            | String      | `App\Generated`| —                    | **Required.** Root PHP namespace.                        |
| `useHttpClient`        | EnumSingle  | `guzzle`       | `guzzle`, `laravel`  | **Required.** HTTP client to wrap. (`laravel` reserved.) |
| `generateComposerJson` | Bool        | `false`        | —                    | Also emit `composer.json` with required dependencies.    |

Aliases accepted: `guzzlehttp` → `guzzle`; `illuminate` → `laravel`.

```json
{
  "language":   "php",
  "schema":     "./openapi.json",
  "outputPath": "./php-client",
  "options": {
    "namespace":            "Acme\\Api\\Client",
    "useHttpClient":        "guzzle",
    "generateComposerJson": true
  }
}
```

## Swift

Source: `src/ValIO.Generators.Swift/Options/SwiftOptionsDescriptor.cs`

| Name                 | Kind        | Default      | Choices                  | Description                                                |
|----------------------|-------------|--------------|--------------------------|------------------------------------------------------------|
| `moduleName`         | String      | `Generated`  | —                        | **Required.** Output module/folder name.                   |
| `anyMapping`         | EnumSingle  | `anycodable` | `anycodable`, `string`   | **Required.** How IR `Any` maps onto Swift.                |
| `generateBuildFiles` | Bool        | `false`      | —                        | Emit `Package.swift` alongside sources.                    |

Aliases accepted: `any-codable` → `anycodable`.

```json
{
  "language":   "swift",
  "schema":     "./openapi.json",
  "outputPath": "./Sources/MyApiClient",
  "options": {
    "moduleName":         "MyApiClient",
    "anyMapping":         "anycodable",
    "generateBuildFiles": true
  }
}
```

## Dart

Source: `src/ValIO.Generators.Dart/Options/DartOptionsDescriptor.cs`

| Name          | Kind        | Default     | Choices                       | Description                                                |
|---------------|-------------|-------------|-------------------------------|------------------------------------------------------------|
| `packageName` | String      | `generated` | —                             | Top-level Dart package name.                               |
| `anyMapping`  | EnumSingle  | `dynamic`   | `dynamic`, `object`, `string` | How to map IR `Any`.                                       |

```json
{
  "language":   "dart",
  "schema":     "./openapi.json",
  "outputPath": "./dart_client",
  "options": {
    "packageName": "my_api_client",
    "anyMapping":  "dynamic"
  }
}
```

## GDScript

Select `gdscript` for Godot 4.5 or newer. Copy the full `godot/addons/valio` directory into your project alongside the generated files. The generated API accepts a transport instance in its constructor.

| Key | Kind | Default | Description |
| --- | --- | --- | --- |
| `stack` | EnumSingle | `godot` | Use the Godot scripting API. |
| `transport` | EnumSingle | `httprequest` | Use the supplied HTTP adapter. |
| `transportPath` | String | `res://addons/valio/valio_transport.gd` | Preload a project-local transport contract. |
| `validationPath` | String | `res://addons/valio/valio_validation.gd` | Load the validation result shared by generated models and the HTTP runtime. |
| `generateContracts` | Bool | `true` | Generate separate request, response and parameter types alongside direct methods. |

Use `Model.parse(input)` and `model.serialize()` to inspect issues in the
editor or in the game. Pure data models are marked `@tool`. Each generated call
emits `operation_started(operation)` before validation and one
`operation_completed(operation, status, error, duration_ms, issue_count)`.
`operation_phase(event)` reports typed execution stages, including local failures
and shared GETs. Use `event.operation_id` to correlate concurrent phases with
`operation_diagnosed(diagnostic)` and its `phase_timings` in milliseconds.
Contract violations emit `validation_failed(operation, error, status, issues)`.
Direct and grouped methods decode declared HTTP errors
into `error_data` before returning. Grouped responses also expose `status_case`
and typed readers for the matching status, range or default.
The HTTP transport is a runtime dependency only.

## F#

Source: `src/ValIO.Generators.FSharp/Options/FSharpOptionsDescriptor.cs`

| Name        | Kind   | Default       | Description                                            |
|-------------|--------|---------------|--------------------------------------------------------|
| `namespace` | String | `Generated`   | Top-level F# namespace/module prefix.                  |

```json
{
  "language":   "fsharp",
  "schema":     "./openapi.json",
  "outputPath": "./MyOrg.Api.Client.FSharp",
  "options": {
    "namespace": "MyOrg.Api.Client"
  }
}
```

## Ruby

Source: `src/ValIO.Generators.Ruby/Options/RubyOptionsDescriptor.cs`

Ruby has no domain-specific options because it is dynamically typed.
Only the output module is configurable.

| Name         | Kind   | Default     | Description                                       |
|--------------|--------|-------------|---------------------------------------------------|
| `moduleName` | String | `generated` | Output module/folder name for generated files.    |

```json
{
  "language":   "ruby",
  "schema":     "./openapi.json",
  "outputPath": "./ruby_client",
  "options": {
    "moduleName": "my_api_client"
  }
}
```

## Rust

Source: `src/ValIO.Generators.Rust/Options/RustOptionsDescriptor.cs`

| Name         | Kind        | Default      | Choices                  | Description                                              |
|--------------|-------------|--------------|--------------------------|----------------------------------------------------------|
| `crateName`  | String      | `generated`  | —                        | Output crate/folder name.                                |
| `anyMapping` | EnumSingle  | `json-value` | `json-value`, `string`   | How to map IR `Any`. Default uses `serde_json::Value`.   |

Aliases accepted: `jsonvalue`, `serde-json-value` → `json-value`.

```json
{
  "language":   "rust",
  "schema":     "./openapi.json",
  "outputPath": "./rust_client",
  "options": {
    "crateName":  "my_api_client",
    "anyMapping": "json-value"
  }
}
```

## Tips

- **Unknown options are ignored** with a warning. This lets configs
  outlive plugin upgrades — keys that newer versions add can sit in
  older configs harmlessly, and keys that newer versions remove won't
  break anything.
- **Option keys are case-sensitive.** `transports` works,
  `Transports` does not.
- **EnumMulti accepts a single string.** `"transports": "axios"` is
  equivalent to `"transports": ["axios"]`. Use the array form when you
  want multiple values: `["axios", "fetch"]`.
- **Aliases ease migration.** Many enum values accept multiple input
  spellings (`zod` ↔ `zod3`, `tanstack` ↔ `tanstack-react`, etc.) but
  the canonical form shown in the tables is what gets stored.
- **Required options without defaults fail validation.** For example,
  TypeScript's `transports` is required — an empty list aborts the run
  with `"At least one transport must be specified"`.
- **Plugin-specific shape inside `options`.** Some configs put options
  directly on `options` (`options.transports`), others nest under a
  per-language key (`options.typescript.httpTransports`). Both styles
  are supported; see [Projects: options](/configuration/projects/#options).
