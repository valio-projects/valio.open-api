# SignalR client and server diagnostics

Choose the generator options according to the point you need to observe. All three default to `false`.

| C# generator option | Generated surface |
|---|---|
| `signalRDiagnostics` | A client observer, structured failures, `StartAsync`, `StopAsync` and `IDisposable` on each generated adapter. |
| `signalROpenTelemetry` | Enables `signalRDiagnostics` and adds client activities and measurements through `ValIO.SignalR`. The observer remains optional. |
| `generateSignalRHubs` | Typed ASP.NET Core hub bases and event interfaces for application-owned servers. |

Client output requires client generation and a declared hub. Enabling the server option alone can generate hub contracts in a server-only project. The [HTTP options](../README.md#http-transport-diagnostics) control a separate pipeline.

The [loopback example](../../../tests/ValIO.Generators.CSharp.Tests/CSharpSignalRRuntimeTests.cs) uses a `Support` hub at `/hubs/support`. Its `Publish` method accepts a timestamp and a generated `Notice` and returns an application-owned `Receipt`. It sends `noticeChanged` and `receiptReady` notifications. The examples below use its contracts. The application supplies `OwnerContracts.Receipt`, including its JSON mapping and string constructor.

## Observe the client without OpenTelemetry

Use this C# options object to generate the example client and hub together.

```json
{
  "namespace": "Sdk",
  "useDateTimeOffset": true,
  "externalTypes": {
    "Receipt": "global::OwnerContracts.Receipt"
  },
  "generateSignalRHubs": true,
  "signalRDiagnostics": true,
  "signalROpenTelemetry": false
}
```

Reference `Microsoft.AspNetCore.SignalR.Client` in the consuming client. The application owns the endpoint, authentication, reconnect policy and connection lifetime. This example uses a service origin in `baseAddress`, an existing `Notice` named `notice` and a cancellation token covering the whole exchange.

```csharp
using Microsoft.AspNetCore.SignalR.Client;
using OwnerContracts;
using Sdk;

var endpoint = new Uri(baseAddress, SupportSignalRClient.HubPath);
await using var connection = new HubConnectionBuilder()
    .WithUrl(endpoint)
    .WithAutomaticReconnect()
    .Build();

using var client = new SupportSignalRClient(connection, onValioDiagnostic: d =>
{
    Console.WriteLine($"{d.Hub} {d.Member} {d.Stage} {d.Code} {d.Outcome} {d.DurationMs:F2} ms");
});

var notification = new TaskCompletionSource<Receipt>(TaskCreationOptions.RunContinuationsAsynchronously);
using var receiptHandler = client.OnReceiptReady(receipt =>
{
    notification.TrySetResult(receipt);
    return Task.CompletedTask;
});

var notices = 0;
using var first = client.OnNoticeChanged((_, _) =>
{
    Interlocked.Increment(ref notices);
    return Task.CompletedTask;
});
using var second = client.OnNoticeChanged((_, _) =>
{
    Interlocked.Increment(ref notices);
    return Task.CompletedTask;
});

await client.StartAsync(cancellationToken);
try
{
    var reply = await client.Publish(DateTimeOffset.UtcNow, notice, cancellationToken);
    var delivered = await notification.Task.WaitAsync(cancellationToken);
    first.Dispose();
    // The second notice handler and the receipt handler remain registered.
}
catch (ValioSignalRException error) when (
    error.Diagnostic.StageKind == ValioSignalRStage.Invocation &&
    error.Diagnostic.CodeKind == ValioSignalRCode.HubError)
{
    // Apply the application's policy for a refused RPC.
    throw;
}
catch (ValioSignalRCanceledException error) when (
    error.Diagnostic.OutcomeKind == ValioSignalROutcome.Cancelled)
{
    throw;
}
await client.StopAsync(cancellationToken);
```

The example waits for one receipt on a dedicated connection. For concurrent publishes use the application's correlation protocol to associate an event with an RPC. A successful RPC and the completion of every handler are independent observations. A token passed to `Publish` cancels the local wait. The server may already have processed the call.

- Register handlers before starting the connection. Each registration returns its own disposable handle. Disposing that handle twice is safe. The adapter detaches its remaining subscriptions and lifecycle callbacks on disposal. The caller still owns the connection and can use it afterward.
- Use the adapter's `StartAsync` and `StopAsync` to observe explicit starts and stops. A connection started directly by the owner has no initial connected callback for the adapter to intercept. Native reconnection and closure callbacks are observed while the adapter is attached.
- The observer runs synchronously and may be called on multiple threads. Keep it short and thread-safe. Observer failures are isolated. A failure in a notification handler is reported for that handler. Handle application recovery there, since a separate RPC can still complete successfully.
- With both client options disabled, construct `new SupportSignalRClient(connection)`, call `connection.StartAsync` and `connection.StopAsync` directly and dispose each subscription. The adapter then relies on native SignalR exceptions and has no observer or adapter-wide disposal method.

## Interpret the diagnostic

`ValioSignalRDiagnostic` is immutable. Use `StageKind`, `CodeKind` and `OutcomeKind` for C# comparisons. `Stage`, `Code` and `Outcome` carry the stable string values for logs and cross-language consumers. For example, `ValioSignalRDiagnostic.ToWireValue(ValioSignalRCode.HubError)` returns `"hub_error"`. System.Text.Json skips the three enum properties to avoid serializing numeric ordinals.

| `ValioSignalRStage` | `Stage` | Typical `Code` values |
|---|---|---|
| `Connection` | `connection` | `connecting`, `connected`, `connect_failed`, `stopping`, `stopped`, `stop_failed`, `reconnecting`, `reconnected`, `closed`, `connection_lost` |
| `Invocation` | `invocation` | `invocation_started`, `invocation_completed`, `invocation_failed`, `hub_error` |
| `Subscription` | `subscription` | `subscribed`, `subscription_failed` |
| `Event` | `event` | `event_received`, `event_handled`, `handler_failed` |
| `Unsubscription` | `unsubscription` | `unsubscribed`, `unsubscription_failed` |
| `Dispose` | `dispose` | `disposed`, `dispose_failed` |

`Outcome` is one of `started`, `succeeded`, `failed`, `cancelled` or `observed`. `closed` means a normal closure. `connection_lost` means the native closure callback supplied an error. For a failed operation, a native `HttpRequestException` can supply `Status` as a nullable `System.Net.HttpStatusCode`. Only values from 100 through 599 are retained. The codes `unauthorized` and `forbidden` identify 401 and 403. A hub rejection normally has no HTTP status.

`ValioSignalRException` and `ValioSignalRCanceledException` expose the same `Diagnostic` instance sent to the observer. The latter preserves cancellation and the native token. `timeout` reports a timeout even when the underlying exception is an operation cancellation wrapping a timeout. For local troubleshooting, inspect `InnerException`. Export only the diagnostic. Exception messages, DTOs, credentials, actual URLs, connection IDs and callback arguments have no place in telemetry.

`Attempt` counts explicit starts and visible reconnect cycles. Member operations use one. The adapter cannot count network retries inside a cycle. Event observations start after native SignalR argument binding. Protocol errors that prevent binding, individual frames and handler work after the returned task completes fall outside that observation.

## Enable client OpenTelemetry

Set `"signalROpenTelemetry": true` in the same options object. The client API above remains available. The application can omit the callback and use `new SupportSignalRClient(connection)`. The generated runtime uses `System.Diagnostics.ActivitySource` and `System.Diagnostics.Metrics.Meter`. The application owns providers, sampling and exporters.

In a .NET host using `OpenTelemetry.Extensions.Hosting`, subscribe to the exact source and meter name before starting the client. Add the application's exporters to these pipelines.

```csharp
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource("ValIO.SignalR"))
    .WithMetrics(metrics => metrics.AddMeter("ValIO.SignalR"));
```

| Signal | Name | Unit or meaning |
|---|---|---|
| Client activity | `valio.signalr.<stage>` | One sampled activity per operation or standalone lifecycle notification. |
| Counter | `valio.signalr.operations` | `{operation}`, one increment per terminal observation or discrete lifecycle notification. |
| Histogram | `valio.signalr.operation.duration` | `s`, measured as `Duration.TotalSeconds`. |
| Client callback | `DurationMs` | Milliseconds, including fractional milliseconds. |

Metric dimensions are `valio.signalr.hub`, `valio.signalr.stage` and `valio.signalr.code`. Filter on `stage=invocation` when counting RPCs. The same instruments also cover subscriptions, event handlers and disposal. A standalone `closed` or `reconnected` notification has a zero duration. It gives no measurement of the underlying reconnect interval. Start notifications reach the callback without incrementing the completion instruments.

Activities can additionally include `valio.signalr.member`, `valio.signalr.attempt`, `valio.signalr.outcome` and `http.response.status_code`. Failed activities use the wire code for `error.type`. Keep IDs and exception messages out of metric labels. The generated instruments do not install exporters or inject new arguments into the hub protocol.

## Observe server invocations with an application filter

The application implements the generated `SupportHubBase`. Its `Clients` property exposes `ISupportClientEvents` with the contract's original event names. Register an ASP.NET Core `IHubFilter` for this hub to observe the server independently of client options.

```csharp
using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using OwnerContracts;
using Sdk;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSignalR()
    .AddHubOptions<SupportHub>(options => options.AddFilter<SupportInvocationFilter>());

var app = builder.Build();
app.MapHub<SupportHub>(SupportHubBase.HubPath);
await app.RunAsync();

/// <summary>Implements the example hub and sends both declared notifications.</summary>
public sealed class SupportHub : SupportHubBase
{
    /// <inheritdoc />
    public override async Task<Receipt> Publish(DateTimeOffset when, Notice request)
    {
        var receipt = new Receipt("accepted");
        await Clients.Caller.noticeChanged(request, when);
        await Clients.Caller.receiptReady(receipt);
        return receipt;
    }
}

/// <summary>Measures the bound server method without reading the caller or arguments.</summary>
public sealed class SupportInvocationFilter : IHubFilter
{
    /// <summary>Identifies the application's server activities.</summary>
    private static readonly ActivitySource Source = new("Support.SignalR.Server");

    /// <inheritdoc />
    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocation,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        using var activity = Source.StartActivity("Support.Invoke", ActivityKind.Server);
        activity?.SetTag("valio.signalr.hub", "Support");
        activity?.SetTag("valio.signalr.member", invocation.HubMethodName);
        try
        {
            var result = await next(invocation);
            activity?.SetTag("valio.signalr.outcome", "succeeded");
            return result;
        }
        catch (OperationCanceledException)
        {
            activity?.SetTag("valio.signalr.outcome", "cancelled");
            throw;
        }
        catch (Exception)
        {
            activity?.SetTag("valio.signalr.outcome", "failed");
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }
}
```

Register `tracing.AddSource("Support.SignalR.Server")` in the server's tracing pipeline. This name belongs to the example filter. The filter measures `next(invocation)`, including downstream filters and awaited hub work. Connection negotiation, failures before method dispatch and delivery to the remote handler require separate observations. A server span alone cannot confirm receipt by a client. Correlate client and server traces only when the application or its chosen transport provides a propagation mechanism.
