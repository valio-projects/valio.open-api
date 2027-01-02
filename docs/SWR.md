# React hooks with SWR 2

Install `swr@2.3.6` alongside React in the consuming application. Enable client generation
and select the wrapper in the TypeScript generator options.

```json
{
  "transports": ["fetch"],
  "queryWrapper": "swr",
  "queryTransport": "fetch",
  "transportDiagnostics": true
}
```

Each operation gets a sibling `{operation}.swr.ts` module under the configured clients directory.
The output barrel re-exports its hook, key factory, data type and options type. The wrapper uses
the selected Fetch, Axios or Ky client. If `queryTransport` is absent, it uses the first of those
transports in the list and falls back to Fetch. The generator adds a missing client with a warning.

## Read and revalidate

For a `getUserById` operation with one path parameter, the generated hook accepts the same
parameter object as the client.

```tsx
import { useSWRConfig } from "swr";
import { getGetUserByIdSwrKey, useGetUserById } from "./generated";

export function UserName({ id, scope }: { id: number; scope: string }) {
  const { mutate } = useSWRConfig();
  const params = { id };
  const { data, error, isLoading } = useGetUserById(params, {
    scope,
    enabled: id > 0,
    swr: { revalidateOnFocus: false },
  });
  if (error) return <p>Request failed</p>;
  if (isLoading) return <p>Loading</p>;
  if (!data?.isSuccessful) return null;
  return (
    <button onClick={() => void mutate(getGetUserByIdSwrKey(params, scope))}>
      {data.body.name}
    </button>
  );
}
```

Use `enabled: false` to pass a null key to SWR while still calling the hook on every render.
A parameterless read takes only the optional options object. A successful read of a client returning
`Promise<void>` stores `null`, leaving `undefined` available to represent missing cache data.
Operations returning a result union retain the client's full value, including bodyless alternatives,
HTTP failures, and any configured response headers.

Read keys include the original operation, method, route and query values. A read with a request
body also includes that body. Request headers, transport configuration, signals, injected clients
and diagnostic callbacks stay outside the key. Use a distinct **nonsecret** `scope` for each
tenant, API origin, locale or other header-dependent response variant. A cache provider per session
also isolates data. Keep credentials out of route values, queries and scopes.

## Trigger writes

POST, PUT, PATCH and DELETE operations use `useSWRMutation`. Pass the client parameter object
to `trigger`. A parameterless mutation accepts `trigger()`.

```tsx
import { useCreateNote } from "./generated";

export function CreateNote() {
  const { trigger, isMutating } = useCreateNote({ scope: "workspace-17" });
  return (
    <button disabled={isMutating} onClick={() => void trigger({ body: { title: "Draft" } })}>
      Create
    </button>
  );
}
```

The mutation key identifies the operation and scope. Mutation inputs are supplied at trigger time.
Use SWR's `mutate` with the affected read key to revalidate related data after a successful write.
The wrapper does not infer cache invalidations or turn unsuccessful HTTP result variants into exceptions.

## Transport and error handling

The generated `{Operation}SwrOptions` accepts native `request` options, an optional `client` instance,
a caller-owned `signal`, a cache `scope` and an operation-specific `swr` configuration. The generated
fetcher calls the client directly. Serialization, validation, parsing and error handling stay with
that client. `{Operation}SwrData` follows its resolved return type, subject to the void-read rule above.
Rejected calls flow through SWR as `unknown`. Narrow the error before consuming its fields.

With transport diagnostics enabled, pass `request.onValioDiagnostic` for Fetch and Axios or
`callOptions.onValioDiagnostic` for Ky. SWR can deduplicate reads, so a cache hit may make no
transport call. Observers see actual client calls, including any SWR retries.

The hook forwards the supplied abort signal and never aborts on unmount. Subscribers sharing a key
can share one request. Give independently cancellable reads distinct scopes and abort only controllers
you own. Configure SWR retry behavior in `swr` as appropriate for cancellation.

TanStack-specific result unwrapping, read-only POST overrides, cursor pagination and query error
policies are outside this adapter. In React Server Components, import the hooks from a client component.
