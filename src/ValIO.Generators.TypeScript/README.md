# ValIO.Generators.TypeScript

The **TypeScript** generator plugin (`LanguageId = "typescript"`, aliases `ts`) — the most
feature-complete generator. Turns the IR into TypeScript: models/interfaces, string-literal-union
enums (with values array + type guard), per-operation `params` and discriminated-union `results`,
HTTP clients, validation schemas, query-wrapper hooks, and MSW mocks. Every file is JSDoc-annotated.

## Features

- **Transports:** Fetch, Axios, Ky, Got, OFetch, Undici, Angular HttpClient, Next.js, SolidStart.
- **Validation:** Zod 3/4, Valibot, TypeBox.
- **Query wrappers:** TanStack Query (React / Vue / Angular / Solid / Svelte), SWR.
- **Mocks:** Mock Service Worker handlers.
- **SignalR:** Typed hub invocations and subscriptions on an existing Microsoft SignalR connection.
  Enable [hub validation and state adapters](../../docs/SIGNALR_GENERATION.md) with `signalRValidation`,
  `signalRFrameworks` and `signalROpenTelemetry`. Each subscription owns one cleanup function.
- [HTTP diagnostics](../../docs/TRANSPORT_DIAGNOSTICS.md) expose typed local errors and safe observation
  metadata. Set `transportDiagnostics` for all selected clients or `axiosDiagnostics` for Axios only.
  `transportOpenTelemetry` adds the HTTP instrumentation bridge.
- [SWR 2 bindings](../../docs/SWR.md) generate React read and mutation hooks for Fetch, Axios or Ky.
- Set `enumFormat` to `union` for the default literal type, `enum` for a native enum or `constObject`
  for named constants with a same-named literal type. Every mode exports the original values and a type guard.
- **Options:** `transports`, `validation`, `detailedValidation`, `queryWrapper`, `mocks`, `enumFormat`, `resultTypeSuffix`,
  `uuidFormat`, custom axios instance, TanStack Query result unwrap (`tanstack.resultUnwrapPath`/`resultUnwrapName`)
  — see `Options/` and `docs-site/.../configuration/options-reference.md`.

Zod model-to-model references use `z.lazy` so mutually recursive schema modules
can be imported in any order. This applies through arrays, dictionaries and
composition as well as direct self references. The lazy wrapper delays schema
lookup; it does not weaken the referenced validator or permit invalid values.

Route placeholder values use `encodeURIComponent(String(value))` in the shared
request-path builder, including the legacy Axios configuration path. Pass raw
parameter values: a literal `%2F` is data and becomes `%252F`, while `/`, `?`, `#`,
spaces and `%` cannot escape the substituted path component. Literal path
separators and independently serialized query parameters are left intact.
For scalar paths and arrays, `simple`, `label` and `matrix` use the
[declared style and explode flag](../../docs/TRANSPORT_DIAGNOSTICS.md#paths-and-parameter-identity).
The client checks the complete interpolated path for dot segments before dispatch.
An exploded label encodes dots inside each item. For example, `["a.b","c"]`
becomes `.a%2Eb.c`, preserving the boundary after `b`.

With request validation enabled, the client checks each declared header before
serializing the request. A missing required header or invalid value raises a
`TypeError` with an `issues` array. Each issue records the original header name
in `path` and either `REQUIRED` or `INVALID_HEADER` in `code`. The error omits
header values and the validator's underlying exception. This check covers the
generated parameter object. Headers added through native transport options
remain under the caller's control.

## HTTP diagnostics

With diagnostics enabled, Fetch, Next.js, SolidStart and Axios report `invalid_json` when a
declared successful JSON response has zero bytes, even without a schema validator. A JSON
string encoded as `""` and an empty `text/plain` string remain valid. Exact responses take
precedence over `2XX`. HEAD, 204, 205 and explicitly bodyless responses skip JSON decoding.
An HTTP failure can still return a typed result. Check `isSuccessful` before using its body.

Use `ValioCallError.diagnostic` to distinguish a failed interceptor from a cancelled request.
Aborting a signal after receiving the response cannot by itself turn an interceptor failure
into cancellation. Keep `cause` local because it can contain request or response data.

## Date-time models

Choose each provider independently. All three options default to `"none"`. An enabled provider selects
`"zod4"` when validation is unspecified. Install Zod 4.1 or later and the packages for your providers.
The HTTP client and original schemas continue to use strings. Each affected model gets a companion
type and a bidirectional codec, including models that reach time fields through collections or cycles.
Provider conversion failures appear as Zod issues on the affected field in `safeParse`
and `z.safeEncode`. The generated issues omit the provider's exception text.

| Option | Value | Decoded type | Package |
|---|---|---|---|
| `dateTimeAdapter` | `"date"` | `Date` | Built in |
| `dateTimeAdapter` | `"dayjs"` | `Dayjs` | `dayjs` |
| `dateTimeAdapter` | `"luxon"` | `DateTime` | `luxon` and `@types/luxon` |
| `dateTimeAdapter` | `"temporal"` | `Temporal.Instant` | `@js-temporal/polyfill` |
| `calendarAdapter` | `"temporal"` | `Temporal.PlainDate` and `Temporal.PlainTime` | `@js-temporal/polyfill` |
| `durationAdapter` | `"temporal"` | `Temporal.Duration` | `@js-temporal/polyfill` |

```ts
import { z } from "zod/v4";
import type { Event } from "./sdk/models/event/event";
import { EventTimeCodec, type EventWithTime } from "./sdk/models/event/event.time";

function readEvent(wire: Event): EventWithTime {
  return EventTimeCodec.parse(wire);
}

function writeEvent(view: EventWithTime): Event {
  return z.encode(EventTimeCodec, view);
}
```

Zod, Valibot and TypeBox refer to one private `runtime/wire-time.ts` module for calendar dates,
clock readings and timestamps. Its patterns are compiled once per module. Keep this file when copying
generated sources. It requires no date library, numeric constraint runtime or time zone configuration.
The wire validator accepts a possible leap second only at the end of a UTC month for a timestamp.
A minute-only boundary can be checked for a time without a date. Provider conversions reject an extra
second because normalizing it to an ordinary second would change the value.

`dateTimeAdapter` requires a `date-time` with an explicit UTC offset. Unchanged instants retain the original
offset and fractional digits on encode. New instants are written in UTC. Temporal works with nanoseconds.
Date, Day.js and Luxon work with milliseconds. For a single instant, `parseValioDateTime` from
`runtime/date-time-adapter` works without importing Zod.

`calendarAdapter` keeps `date` and `time` fields independent of the host time zone. It accepts a time with
seconds, an optional fractional part and an optional offset. An unchanged time retains its original offset
and digits on encode. A new `Temporal.PlainTime` has no offset and supports up to nine fractional digits.

`durationAdapter` converts only strings with `format: duration`. Use `valioDurationCodec` for one value
or `ValioDuration` for its decoded type. The existing wire profile accepts unsigned whole units such as
`P1Y2M3DT4H5M6S` or weeks on their own (`P2W`). Signed durations, fractions and mixed weeks such as
`P1W2D` are outside this profile. Strings with `format: time-span` or `format: timespan` stay strings.
Unchanged durations retain their original spelling, including leading zeros. New durations use
`Temporal.Duration.toString()` and must satisfy the same wire rules. For values outside Temporal's range
or the wire profile, `safeParse` and `z.safeEncode` report an issue at the affected field without rounding.

## Detailed validation

Set `detailedValidation` in the TypeScript generator options to enable structured
diagnostics. The default is `false`. Enabling it selects Zod 4 when `validation`
is omitted. Install the selected validator in the consuming project. Explicit
`zod3`, `zod4`, `valibot` and `typebox` selections take precedence.

```json
{
  "transports": ["axios", "fetch"],
  "validation": "zod4",
  "detailedValidation": true,
  "queryWrapper": "tanstack-react",
  "queryTransport": "fetch"
}
```

Generated operations throw `ValioValidationError` on invalid request parameters,
headers, bodies or schema-checked response data. The error carries `operationId`,
`stage` (`request` or `response`), `status` (zero before dispatch) and up to 64
`issues`. Each issue repeats this context and adds a stable `code`, an absolute
`path`, `expected` and `actual` types, and a recognized `validatorCode` when
available. Examples include `REQUIRED` at `request.path.id`, `MIN_LENGTH` at
`request.query.search`, and `TYPE_MISMATCH` at `response.body.items[1].count`.
Parameter paths use the original wire name. Header paths such as
`request.headers["X-Request-ID"]` identify the field without exposing its value.
Validation stops at the first failing group. TypeBox reports its first decode
issue. Direct use of generated schemas retains the native validator's API.

With detailed Zod 3 or 4 validation, a named empty schema (`{}`) becomes a
`ValioJsonValue` alias. It preserves nested objects, arrays, finite numbers,
strings, booleans and explicit `null`. With Zod 4 and `exactJsonNumbers` enabled,
free-form fields also accept and preserve `LosslessNumber` tokens, including
numbers in arrays and additional properties. Required untyped fields reject absence
and `undefined`. Functions, cyclic values and non-finite numbers fail the
free-form JSON check. Object models that allow additional properties retain
their extra JSON fields on both requests and responses. The generated
interfaces expose dynamic fields as `unknown`. Declaring
`additionalProperties: false` keeps Zod's filtering of undeclared fields.

For an operation with request checks, import `validate<Operation>Request` from
the operation's `.params.schema.ts` module or the generated root index. It
accepts the same params object as the client, returns `void` on success and
throws `ValioValidationError` on failure. It runs synchronously without HTTP,
serialization, cache writes or mutation of the input. Clients still validate at
dispatch. A form can use this before starting a query or mutation.

```ts
import { validateLookupItemsRequest } from "./api/lookupItems/lookupItems.params.schema";
import { validateQueueItemsRequest } from "./api/queueItems/queueItems.params.schema";

validateLookupItemsRequest({ term: "paper" });
validateQueueItemsRequest({ body: { items: [{ count: 2 }] } });
```

```ts
import { ValioValidationError, getValioValidationValue } from "./runtime/validation";

function describeFailure(error: unknown) {
    if (!(error instanceof ValioValidationError)) throw error;
    return error.issues.map(issue => ({
        path: issue.path,
        code: issue.code,
        // Only a field explicitly approved for local display.
        page: getValioValidationValue(issue, "request.query.page")
    }));
}
```

Error objects omit raw values, parser messages, causes, request configuration
and response bodies. A non-sensitive string or array can report its `size`.
The optional scalar accessor requires the original issue and an exact allowed
path. It returns `undefined` for headers, credential-like names, unknown keys,
objects and oversized strings. Keep the allowed path application-owned. Avoid
logging the accessor output, native transport errors and parse-hook contexts.

Axios, Fetch, SolidStart and Next.js also report malformed JSON as
`INVALID_JSON`. With detailed validation enabled, malformed typed HTTP failure
bodies reject even when `throwOnResponseParseError` is omitted. An explicit
`onResponseParseError` decision of `"return-undefined"` still returns the
unconfirmed result when `emitResponseParseErrorHook` is enabled. Other clients
apply diagnostics at their schema boundaries after native JSON decoding.

TanStack React queries, infinite queries and mutations propagate these errors.
Configured `queryErrorMessages` replace the message while retaining trusted
structural issues. Generated prefetch helpers reject on validation failures and
keep their existing return value and ordinary transport-error handling.
The option does not change application-owned cache keys or mutation variables.

## Explicit TanStack React query policies

Configure operation IDs from the OpenAPI document when HTTP verbs alone do not
describe cache semantics. These policies currently require `tanstack-react`:

```json
{
  "queryWrapper": "tanstack-react",
  "queryTransport": "axios",
  "readOnlyOperations": ["queryGraph"],
  "cursorPagination": {
    "listCredentials": {
      "cursorParameter": "afterId",
      "nextCursorPath": "nextAfterId"
    },
    "listProjects": {
      "cursorParameter": "afterId",
      "nextCursorPath": "paging.nextCursor",
      "hasMorePath": "paging.hasMore"
    }
  },
  "queryErrorMessages": {
    "listCredentials": "Credential metadata could not be loaded."
  }
}
```

`readOnlyOperations` changes an explicitly named POST into a generated query,
including query keys, polling and cache/refetch helpers. Its JSON body becomes
part of the key alongside route and query parameters. Omitted and explicit-null
bodies remain distinct. Form, binary and non-JSON bodies are rejected because
their content does not have the same stable JSON cache identity. Unlisted POSTs
remain mutations. Headers are not cache-key material; applications must clear
or partition their query cache when the authenticated principal changes.

`cursorPagination` requires an optional string query parameter and schema-backed
response field paths. Flat and grouped parameter layouts are supported. Initial
cursor comes from the parameters, and each page copies filters and scope while
replacing only that cursor. Tokens remain opaque strings; absent, null or empty
next cursors end pagination. Optional `hasMorePath` additionally requires `true`.
Repeated cursors, including earlier pages in a cycle, are rejected inside the
query function before caching the page. Observer next-page callbacks safely
terminate on malformed/repeated tokens instead of throwing during rendering.
Caller-provided `initialPageParam` and `getNextPageParam` overrides are honored.
Without a configured cursor policy, the existing numeric pagination default is
retained.

`queryErrorMessages` makes configured query/infinite-query functions reject
unsuccessful HTTP responses and transport/validation failures with only a fixed
message and numeric `status` (HTTP status or `0`). Response bodies, request
configuration and upstream exception details are not retained in that error.
Observed cancellation preserves the caller's signal reason. Successful response
unions are unchanged. Unconfigured operations keep the existing response-union
behavior. Messages must be nonempty and at most 512 UTF-8 bytes. Unknown IDs,
unsupported operations, invalid response paths and policies on unsupported
wrappers fail generation before output is produced.

## Layout

- `TypeScriptGeneratorPlugin.cs` — plugin entry point; builds the pipeline and node-renderer chain.
- `Steps/` — pipeline steps (`ICodeGenerationStep`), one per artifact kind.
- `Ast/` — TS AST nodes, builders (IR→AST), renderers (AST→source), and the JSDoc helper.
- `Zod/`, `Valibot/`, `TypeBox/`, `TanStackQuery/`, `Axios/`, `Ky/`, `Got/`, `OFetch/`, `Undici/`,
  `Angular/`, `Solid/`, `Msw/` — per-library/transport builders & renderers.
- `Options/` — option ids, typed options and the options descriptor.

See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md) — §10b–10d explain how to add a transport,
validation library or query wrapper here.
