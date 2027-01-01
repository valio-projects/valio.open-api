# Generate ASP.NET Core SignalR contracts

Put the hub surface in an OpenAPI 3.1 document under the `x-valio-signalr` extension. Reference its
`components.schemas` for DTOs and enums. A SignalR-only document can use `"paths": {}`. An existing
OpenAPI document can describe its HTTP operations and hubs together.

```json
{
  "openapi": "3.1.0",
  "info": { "title": "Support", "version": "1.0.0" },
  "paths": {},
  "components": {
    "schemas": {
      "RealtimeResult": {
        "type": "object",
        "required": ["succeeded"],
        "properties": { "succeeded": { "type": "boolean" } }
      },
      "SupportChanged": {
        "type": "object",
        "required": ["visibleSequence"],
        "properties": { "visibleSequence": { "type": "string" } }
      }
    }
  },
  "x-valio-signalr": {
    "hubs": [
      {
        "name": "Support",
        "path": "/hubs/support",
        "methods": [
          {
            "name": "SubscribeTicket",
            "parameters": [{ "name": "ticketId", "schema": { "type": "string", "format": "uuid" } }],
            "result": { "$ref": "#/components/schemas/RealtimeResult" }
          }
        ],
        "events": [
          {
            "name": "SupportChanged",
            "parameters": [{ "name": "message", "schema": { "$ref": "#/components/schemas/SupportChanged" } }]
          },
          { "name": "WalletChanged" }
        ]
      }
    ]
  }
}
```

Use unique PascalCase alphanumeric hub and method names. Event names start with an ASCII letter and
keep their declared casing in generated subscriptions and server proxies. Names within each direction
are checked for duplicates without regard to case. Use a literal rooted endpoint path and preserve
argument order. Omitting `result` declares a method that can be awaited without a
return value. Omitting `parameters` declares a zero-argument method or signal. Nullable arguments
are still positional and receive an explicit JSON null.

The TypeScript generator uses the same model and enum file settings as the HTTP generator. To preserve
values such as sequence numbers beyond JavaScript's safe integer range, declare them as JSON strings.
The JavaScript SignalR JSON protocol decodes numbers before a generated handler sees them. ValIO
rejects declared exact decimals and unrestricted 64-bit integers in hub signatures, including values
inside referenced models. With the default JavaScript number mapping, an integer counter can use
`format: int64` or `uint64` when its schema proves both bounds fit the safe range. For example,
`{"type":["integer","null"],"format":"int64","minimum":0,"maximum":9007199254740991}`
can represent an optional revision value. A required nullable field must still be sent as `null`
when there is no revision. The `exactJsonNumbers` profile keeps rejecting these numeric hub fields
because the SignalR JSON protocol cannot construct a `LosslessNumber` for them.

## Generate

Example `valio.config.json` with one profile for the server, one for the .NET client and one for the browser.

```json
{
  "projects": {
    "supportServer": {
      "language": "CSharp",
      "schema": "support.json",
      "namespace": "Generated.Support",
      "outputPath": "Server/Generated",
      "generateClients": false,
      "options": { "generateSignalRHubs": true },
      "namingConvention": { "properties": "PascalCase" }
    },
    "supportDotNetClient": {
      "language": "CSharp",
      "schema": "support.json",
      "namespace": "Generated.Support",
      "outputPath": "Client/Generated",
      "namingConvention": { "properties": "PascalCase" }
    },
    "supportBrowser": {
      "language": "TypeScript",
      "schema": "support.json",
      "outputPath": "web/generated"
    }
  }
}
```

```console
valio generate --config valio.config.json --projects supportServer supportDotNetClient supportBrowser
```

A models-only profile sets `generateClients: false` and leaves `generateSignalRHubs` at its default
`false`. The .NET client needs `Microsoft.AspNetCore.SignalR.Client`. The browser SDK uses the
types from `@microsoft/signalr` and accepts the application's existing connection.

## Use the generated hub and clients

The C# server profile generates `SupportHubBase : Hub<ISupportClientEvents>`. Implement the hub
methods on a concrete class and apply the service's access policy when mapping it.

```csharp
app.MapHub<SupportHub>(SupportHubBase.HubPath).RequireAuthorization("SupportRead");
```

In the application-owned implementation, `Clients.Caller.SupportChanged(message)` is a typed send.
The .NET SDK's `SupportSignalRClient` accepts a `HubConnection` and exposes the typed
`SubscribeTicket` call and the disposable `OnSupportChanged` registration.

```typescript
import { createSupportSignalRClient } from "./generated";

const support = createSupportSignalRClient(connection);
const unsubscribe = support.events.SupportChanged(message => refresh(message));
await support.methods.SubscribeTicket(ticketId);
unsubscribe();
```

Each event registration has its own listener. Registering the same callback twice produces two
notifications, and calling either unsubscribe function repeatedly leaves the other listener active.
An optional second argument to the factory accepts `(eventName, listener) => unsubscribe`.
A custom subscriber can validate the raw argument count and run generated model schemas before
dispatch. Register the handlers before starting the connection and restore any server-side groups
after reconnecting.

The service owns connection setup, URL selection (including BFF routes), authorization, reconnect,
and application behavior. The extension describes unary calls and server notifications using the
standard SignalR JSON protocol. Streaming, client return values, and reflection-based export from
existing hub classes are outside this profile.

See the [two-hub contract fixture](../tests/Fixtures/OpenApi/SignalR/support.json) for a typed RPC,
a multi-argument event and independent Inbox, Wallets, and Payments signals. The [round-trip probe](../samples/signalr-pipeline/README.md) generates both SDKs and exercises them against a local ASP.NET Core hub.
