# ValIO.Generators.TypeScript

The **TypeScript** generator plugin (`LanguageId = "typescript"`, aliases `ts`) — the most
feature-complete generator. Turns the IR into TypeScript: models/interfaces, string-literal-union
enums (with values array + type guard), per-operation `params` and discriminated-union `results`,
HTTP clients, validation schemas, query-wrapper hooks, and MSW mocks. Every file is JSDoc-annotated.

## Features

- **Transports:** Fetch, Axios, Ky, Got, OFetch, Undici, Angular HttpClient, SolidStart.
- **Validation:** Zod 3/4, Valibot, TypeBox.
- **Query wrappers:** TanStack Query (React / Vue / Angular / Solid / Svelte), SWR.
- **Mocks:** Mock Service Worker handlers.
- **SignalR:** Typed hub invocations and subscriptions on an existing Microsoft SignalR connection.
  The client factory accepts an optional subscriber that validates event arguments and returns a cleanup function.
- **Options:** `transports`, `validation`, `queryWrapper`, `mocks`, `enumFormat`, `resultTypeSuffix`,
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

With request validation enabled, the client checks each declared header before
serializing the request. A missing required header or invalid value raises a
`TypeError` with an `issues` array. Each issue records the original header name
in `path` and either `REQUIRED` or `INVALID_HEADER` in `code`. The error omits
header values and the validator's underlying exception. This check covers the
generated parameter object. Headers added through native transport options
remain under the caller's control.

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
