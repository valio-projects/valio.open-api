# SignalR round-trip probe

The same OpenAPI fixture generates an ASP.NET Core hub, a .NET client and a TypeScript client. Run these commands from this directory with .NET 10 and Node.js installed.

```console
dotnet run --project ../../src/ValIO.Cli -- generate --config valio.config.json
npm --prefix client ci
node client/node_modules/typescript/bin/tsc --project client/tsconfig.json
dotnet run --project server
```

Kestrel listens on an ephemeral loopback port. The probe generates the clients and a server filter from the
same [two-hub contract](../../tests/Fixtures/OpenApi/SignalR/support.json). The .NET process starts the
TypeScript probe and checks its exit status under the same deadline. No collector, outbound network
endpoint or application credential is required for the exchange.

- Both clients call `SubscribeTicket` twice and verify a typed reply and a multi-argument `SupportChanged`
  notification. A string preserves a sequence outside JavaScript's safe integer range. The second argument is null.
  Removing one handler leaves the other active. A `Heartbeat` call triggers a zero-argument event.
- A malformed UUID is rejected by the generated TypeScript Zod validator before dispatch. A syntactically valid
  empty UUID exercises a remote hub rejection in both SDKs. The probe checks the observed error category.
- The TypeScript client uses the native JSON protocol with an optional observer. For four invocations it
  compares the client trace ID and span ID with the server Activity's trace ID and parent span ID.
  The child process sends only the trace parents to the probe. No exporter is configured.
- The browser client deliberately stops and restarts the same connection. It sends a one-way heartbeat and
  waits for the server event before proceeding. The generated ASP.NET Core filter observes three connections,
  seven successfully completed invocations and two rejected ones.

The [SignalR guide](../../docs/SIGNALR_GENERATION.md) covers the client options and server-only generation.
