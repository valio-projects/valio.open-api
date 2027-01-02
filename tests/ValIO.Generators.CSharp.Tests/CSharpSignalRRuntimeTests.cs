using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.IR.Builders;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests;

/// <summary>Compiles and conducts a real exchange using the generated ASP.NET Core hub and .NET adapter.</summary>
[TestFixture]
[NonParallelizable]
public sealed partial class CSharpSignalRRuntimeTests
{
    /// <summary>The OpenAPI fixture with a generated DTO, an application-owned type and two event signatures.</summary>
    private const string Specification = """
        {
          "openapi": "3.1.0",
          "info": { "title": "SignalR runtime", "version": "1.0" },
          "paths": {},
          "components": {
            "schemas": {
              "Notice": {
                "type": "object",
                "required": ["wire_note"],
                "properties": { "wire_note": { "type": "string" } }
              },
              "Receipt": {
                "type": "object",
                "required": ["wire_status"],
                "properties": { "wire_status": { "type": "string" } }
              }
            }
          },
          "x-valio-signalr": {
            "hubs": [{
              "name": "Support",
              "path": "/hubs/support",
              "methods": [{
                "name": "Publish",
                "parameters": [
                  { "name": "when", "schema": { "type": "string", "format": "date-time" } },
                  { "name": "request", "schema": { "$ref": "#/components/schemas/Notice" } }
                ],
                "result": { "$ref": "#/components/schemas/Receipt" }
              }],
              "events": [{
                "name": "noticeChanged",
                "parameters": [
                  { "name": "payload", "schema": { "$ref": "#/components/schemas/Notice" } },
                  { "name": "forwardedAt", "schema": { "type": ["string", "null"], "format": "date-time" } }
                ]
              }, {
                "name": "receiptReady",
                "parameters": [{ "name": "receipt", "schema": { "$ref": "#/components/schemas/Receipt" } }]
              }]
            }]
          }
        }
        """;

    /// <summary>Configures the server shared by each wire exchange on an ephemeral loopback endpoint.</summary>
    private const string HostSetup = """
        using System.Text.Json.Serialization;
        using System.Threading.Channels;
        using Microsoft.AspNetCore.SignalR;
        using Microsoft.AspNetCore.SignalR.Client;
        using OwnerContracts;
        using Sdk;

        var host = WebApplication.CreateSlimBuilder();
        host.WebHost.UseUrls("http://127.0.0.1:0");
        host.Logging.ClearProviders();
        """;

    /// <summary>Resolves the generated server filter from DI only for the observed exchanges.</summary>
    private const string ServerRegistration = """
        var serverRecords = new ConcurrentQueue<ValioSignalRDiagnostic>();
        host.Services.AddSingleton(new SupportSignalRHubFilter(onValioDiagnostic: serverRecords.Enqueue));
        host.Services.AddSignalR().AddHubOptions<SupportHub>(options => options.AddFilter<SupportSignalRHubFilter>());
        """;

    /// <summary>Maps the application hub and starts the server before creating its client.</summary>
    private const string HostStart = """
        await using var application = host.Build();
        application.MapHub<SupportHub>(SupportHubBase.HubPath);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await application.StartAsync(deadline.Token);
        """;

    /// <summary>Exercises the generated adapter with both diagnostic options disabled.</summary>
    private const string LegacyProgram = """
        var url = new Uri(new Uri(application.Urls.Single()), SupportSignalRClient.HubPath);
        await using var connection = new HubConnectionBuilder().WithUrl(url).Build();
        var client = new SupportSignalRClient(connection);
        var notices = Channel.CreateUnbounded<(string Note, DateTimeOffset? ForwardedAt)>();
        var receipts = Channel.CreateUnbounded<Receipt>();
        var failedCalls = 0;
        using var failing = client.OnNoticeChanged((_, _) =>
        {
            Interlocked.Increment(ref failedCalls);
            return Task.FromException(new InvalidOperationException("test callback failure"));
        });
        Func<Notice, DateTimeOffset?, Task> observe = (notice, forwardedAt) =>
        {
            notices.Writer.TryWrite((notice.WireNote, forwardedAt));
            return Task.CompletedTask;
        };
        using var first = client.OnNoticeChanged(observe);
        using var second = client.OnNoticeChanged(observe);
        using var receiptHandler = client.OnReceiptReady(receipt =>
        {
            receipts.Writer.TryWrite(receipt);
            return Task.CompletedTask;
        });
        await connection.StartAsync(deadline.Token);

        var timestamp = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.FromMinutes(150));
        var accepted = await client.Publish(timestamp, new Notice { WireNote = "first" }, deadline.Token);
        var firstReceipt = await receipts.Reader.ReadAsync(deadline.Token);
        if (accepted.WireStatus != "accepted:first" || firstReceipt != accepted)
            throw new InvalidOperationException("RPC and notification must carry the application-owned receipt.");
        if (!notices.Reader.TryRead(out var firstNotice) || firstNotice.Note != "first" ||
            firstNotice.ForwardedAt is not DateTimeOffset forwardedAt || !timestamp.EqualsExact(forwardedAt) ||
            !notices.Reader.TryRead(out var repeatedNotice) || repeatedNotice != firstNotice ||
            notices.Reader.TryRead(out _) || Volatile.Read(ref failedCalls) != 1)
            throw new InvalidOperationException("Both registrations must receive the DTO and exact offset after a callback fails.");

        first.Dispose();
        first.Dispose();
        failing.Dispose();
        var next = await client.Publish(timestamp, new Notice { WireNote = "second" }, deadline.Token);
        if (await receipts.Reader.ReadAsync(deadline.Token) != next ||
            !notices.Reader.TryRead(out var secondNotice) || secondNotice != ("second", null) ||
            notices.Reader.TryRead(out _) || Volatile.Read(ref failedCalls) != 1)
            throw new InvalidOperationException("Disposal must preserve the other registration and its nullable event argument.");

        second.Dispose();
        var last = await client.Publish(timestamp, new Notice { WireNote = "third" }, deadline.Token);
        if (await receipts.Reader.ReadAsync(deadline.Token) != last || notices.Reader.TryRead(out _))
            throw new InvalidOperationException("Disposing the notice registrations must preserve the distinct receipt event.");

        try
        {
            await client.Publish(timestamp, new Notice { WireNote = "refuse" }, deadline.Token);
            throw new InvalidOperationException("Expected a failed RPC completion.");
        }
        catch (HubException error) when (error.Message.Contains("publication refused", StringComparison.Ordinal))
        {
            if (connection.State != HubConnectionState.Connected)
                throw new InvalidOperationException("A failed RPC completion must preserve the connection.");
        }
        Console.WriteLine("C# SignalR exchange passed.");
        """;

    /// <summary>Imports the listeners and thread-safe capture used only by the diagnostic exchange.</summary>
    private const string DiagnosticImports = """
        using System.Collections.Concurrent;
        using System.Diagnostics;
        using System.Diagnostics.Metrics;
        using System.Text.Json;
        using Microsoft.AspNetCore.Http.Connections;
        """;

    /// <summary>Observes the generated adapter while exercising real invocation, callback, and lifecycle paths.</summary>
    private const string DiagnosticProgram = """
        const string source = "ValIO.SignalR";
        const string payloadSecret = "private-dto-value";
        const string cookieSecret = "private-session-cookie";
        const string querySecret = "private-query-value";
        const string handlerSecret = "private-handler-exception";
        const string observerSecret = "private-observer-exception";
        const string hubSecret = "publication refused";
        var records = new ConcurrentQueue<ValioSignalRDiagnostic>();
        var spans = new ConcurrentQueue<SignalRSpan>();
        var points = new ConcurrentQueue<SignalRMeasurement>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = activitySource => activitySource.Name == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Enqueue(new SignalRSpan(activity.DisplayName, activity.StatusDescription,
                activity.TagObjects.ToArray(), JsonSerializer.Serialize(activity.Events.Select(item => new
                {
                    item.Name,
                    Tags = item.Tags.ToArray(),
                })))),
        };
        ActivitySource.AddActivityListener(activityListener);
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == source)
                    listener.EnableMeasurementEvents(instrument);
            },
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            points.Enqueue(new SignalRMeasurement(instrument.Name, instrument.Unit, value, tags.ToArray())));
        meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            points.Enqueue(new SignalRMeasurement(instrument.Name, instrument.Unit, value, tags.ToArray())));
        meterListener.Start();

        var url = new Uri(new Uri(application.Urls.Single()), SupportSignalRClient.HubPath + "?session=" + querySecret);
        await using var connection = new HubConnectionBuilder().WithUrl(url, options =>
        {
            options.Headers["Cookie"] = "session=" + cookieSecret;
            options.Transports = HttpTransportType.WebSockets;
        }).WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(250)]).Build();
        using var client = new SupportSignalRClient(connection, onValioDiagnostic: item =>
        {
            records.Enqueue(item);
            throw new InvalidOperationException(observerSecret);
        });
        var notices = new ConcurrentQueue<(string Note, DateTimeOffset? When)>();
        var receipts = Channel.CreateUnbounded<Receipt>();
        var failedHandlers = 0;
        using var failed = client.OnNoticeChanged((_, _) =>
        {
            Interlocked.Increment(ref failedHandlers);
            return Task.FromException(new InvalidOperationException(handlerSecret));
        });
        Func<Notice, DateTimeOffset?, Task> observe = (notice, when) =>
        {
            notices.Enqueue((notice.WireNote, when));
            return Task.CompletedTask;
        };
        using var first = client.OnNoticeChanged(observe);
        using var second = client.OnNoticeChanged(observe);
        using var receiptHandler = client.OnReceiptReady(receipt =>
        {
            receipts.Writer.TryWrite(receipt);
            return Task.CompletedTask;
        });
        SignalRChecks.Require(records.Count(item => item.StageKind == ValioSignalRStage.Subscription &&
            item.CodeKind == ValioSignalRCode.Subscribed && item.OutcomeKind == ValioSignalROutcome.Succeeded &&
            item.Member == "noticeChanged") == 3, "Each registration must report one subscription.");

        await client.StartAsync(deadline.Token);
        var firstConnectionId = connection.ConnectionId;
        var timestamp = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.FromMinutes(150));
        var accepted = await client.Publish(timestamp, new Notice { WireNote = "first" }, deadline.Token);
        SignalRChecks.Require(accepted.WireStatus == "accepted:first" && await receipts.Reader.ReadAsync(deadline.Token) == accepted,
            "The observer must preserve the invocation result and the independent receipt notification.");
        await SignalRChecks.WaitAsync(() => records.Count(item => item.Code == "event_handled" && item.Member == "noticeChanged") >= 2 &&
            records.Any(item => item.Code == "handler_failed" && item.Member == "noticeChanged"), deadline.Token);
        SignalRChecks.Require(notices.Count == 2 && notices.All(item => item.Note == "first" &&
            item.When is DateTimeOffset sent && timestamp.EqualsExact(sent)) && Volatile.Read(ref failedHandlers) == 1,
            "A failed callback must leave both successful callbacks and their wire values intact.");

        first.Dispose();
        first.Dispose();
        SignalRChecks.Require(records.Count(item => item.Code == "unsubscribed" && item.Member == "noticeChanged") == 1,
            "Disposing a registration twice must emit one unsubscription.");
        failed.Dispose();
        await connection.SendCoreAsync("Publish", [timestamp, new Notice { WireNote = "interrupt-transport" }], deadline.Token);
        await SignalRChecks.WaitAsync(() => records.Any(item => item.Code == "reconnected"), deadline.Token);
        var reconnectedId = connection.ConnectionId;
        var next = await client.Publish(timestamp, new Notice { WireNote = payloadSecret }, deadline.Token);
        SignalRChecks.Require(next.WireStatus == "accepted:" + payloadSecret && await receipts.Reader.ReadAsync(deadline.Token) == next,
            "The remaining registrations must receive events after reconnecting.");
        await SignalRChecks.WaitAsync(() => records.Count(item => item.Code == "event_handled" && item.Member == "noticeChanged") >= 3,
            deadline.Token);
        await SignalRChecks.WaitAsync(() => records.Count(item => item.Code == "event_handled" && item.Member == "receiptReady") >= 2,
            deadline.Token);
        SignalRChecks.Require(notices.Count == 3 && notices.Count(item => item == (payloadSecret, null)) == 1 &&
            Volatile.Read(ref failedHandlers) == 1, "Only the surviving notice handler may receive the second call.");

        try
        {
            await client.Publish(timestamp, new Notice { WireNote = "refuse" }, deadline.Token);
            throw new InvalidOperationException("The hub must refuse this invocation.");
        }
        catch (ValioSignalRException error)
        {
            SignalRChecks.Require(error.InnerException is HubException native && native.Message.Contains(hubSecret, StringComparison.Ordinal),
                "The hub rejection must retain the native HubException.");
            SignalRChecks.Require(error.Diagnostic is { Stage: "invocation", Code: "hub_error", Member: "Publish",
                StageKind: ValioSignalRStage.Invocation, CodeKind: ValioSignalRCode.HubError, Status: null,
                OutcomeKind: ValioSignalROutcome.Failed, Outcome: "failed" } &&
                records.Any(item => ReferenceEquals(item, error.Diagnostic)) &&
                !error.ToString().Contains(hubSecret, StringComparison.Ordinal), "The diagnostic exception must be safe to print.");
        }

        try
        {
            await client.Publish(timestamp, new Notice { WireNote = "refuse" }, new CancellationToken(canceled: true));
            throw new InvalidOperationException("The cancelled invocation must preserve cancellation.");
        }
        catch (OperationCanceledException error)
        {
            SignalRChecks.Require(error is ValioSignalRCanceledException
                { Diagnostic: { CodeKind: ValioSignalRCode.Cancelled, OutcomeKind: ValioSignalROutcome.Cancelled, Outcome: "cancelled" } }
                && error.InnerException is OperationCanceledException,
                "The original cancellation must remain the inner exception.");
        }
        SignalRChecks.Require(connection.State == HubConnectionState.Connected, "Failed invocations must leave the connection open.");
        await client.StopAsync(deadline.Token);
        await SignalRChecks.WaitAsync(() => records.Any(item => item.Code == "closed"), deadline.Token);
        await client.StartAsync(deadline.Token);

        // A second native subscription provides a barrier for the post-disposal notification.
        var rawReceipt = new TaskCompletionSource<Receipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rawReceiptHandler = connection.On<Receipt>("receiptReady", receipt => { rawReceipt.TrySetResult(receipt); });
        var nativeClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ => { nativeClosed.TrySetResult(); return Task.CompletedTask; };
        client.Dispose();
        client.Dispose();
        var recordsAfterDisposal = records.Count;
        SignalRChecks.Require(connection.State == HubConnectionState.Connected, "Disposal must preserve the borrowed connection.");
        var raw = await connection.InvokeCoreAsync<Receipt>("Publish", [timestamp, new Notice { WireNote = "after-disposal" }], deadline.Token);
        SignalRChecks.Require(await rawReceipt.Task.WaitAsync(deadline.Token) == raw && notices.Count == 3 &&
            !receipts.Reader.TryRead(out _), "The borrowed connection must work after the generated subscriptions are removed.");
        await connection.StopAsync(deadline.Token);
        await nativeClosed.Task.WaitAsync(deadline.Token);
        SignalRChecks.Require(records.Count == recordsAfterDisposal, "Disposal must remove diagnostic listeners from the borrowed connection.");
        second.Dispose();
        receiptHandler.Dispose();
        SignalRChecks.Require(records.Count == recordsAfterDisposal, "Disposal must invalidate the registered subscription handles.");

        var all = records.ToArray();
        SignalRChecks.Require(typeof(ValioSignalRDiagnostic).GetProperties().All(property => property.SetMethod is null),
            "The public diagnostic must remain immutable.");
        SignalRChecks.Require(all.All(item => item.Stage == ValioSignalRDiagnostic.ToWireValue(item.StageKind) &&
            item.Code == ValioSignalRDiagnostic.ToWireValue(item.CodeKind) && item.Outcome == ValioSignalRDiagnostic.ToWireValue(item.OutcomeKind)),
            "Typed and wire metadata must describe the same observation.");
        SignalRChecks.Require(Enum.GetValues<ValioSignalRCode>().Select(code => ValioSignalRDiagnostic.ToWireValue(code))
            .Distinct(StringComparer.Ordinal).Count() == Enum.GetValues<ValioSignalRCode>().Length,
            "Each SignalR code must have a distinct, explicit wire representation.");
        var wireFailure = JsonSerializer.SerializeToElement(all.Single(item => item.CodeKind == ValioSignalRCode.HubError));
        SignalRChecks.Require(wireFailure.GetProperty("Stage").GetString() == "invocation" &&
            wireFailure.GetProperty("Code").GetString() == "hub_error" && wireFailure.GetProperty("Outcome").GetString() == "failed" &&
            !wireFailure.TryGetProperty("StageKind", out _) && !wireFailure.TryGetProperty("CodeKind", out _) &&
            !wireFailure.TryGetProperty("OutcomeKind", out _), "Serialized metadata must not expose CLR enum ordinals.");
        SignalRChecks.Require(all.All(item => item.Hub == "Support" && item.Attempt >= 1 && item.Duration >= TimeSpan.Zero &&
            Math.Abs(item.Duration.TotalMilliseconds - item.DurationMs) < 0.01), "All observed metadata must identify the hub and report a valid duration.");
        SignalRChecks.Count(all, "connection", "connecting", null, 2);
        SignalRChecks.Count(all, "connection", "connected", null, 2);
        SignalRChecks.Count(all, "connection", "stopped", null, 1);
        SignalRChecks.Count(all, "connection", "closed", null, 1);
        SignalRChecks.Count(all, "connection", "reconnecting", null, 1);
        SignalRChecks.Count(all, "connection", "reconnected", null, 1);
        SignalRChecks.Count(all, "invocation", "invocation_started", "Publish", 4);
        SignalRChecks.Count(all, "invocation", "invocation_completed", "Publish", 2);
        SignalRChecks.Count(all, "invocation", "hub_error", "Publish", 1);
        SignalRChecks.Count(all, "invocation", "cancelled", "Publish", 1);
        SignalRChecks.Count(all, "event", "handler_failed", "noticeChanged", 1);
        SignalRChecks.Count(all, "event", "event_handled", "noticeChanged", 3);
        SignalRChecks.Count(all, "event", "event_handled", "receiptReady", 2);
        SignalRChecks.Count(all, "dispose", "disposed", null, 1);
        await SignalRChecks.WaitAsync(() => serverRecords.Any(item => item.CodeKind == ValioSignalRCode.Disconnecting), deadline.Token);
        var server = serverRecords.ToArray();
        SignalRChecks.Require(server.All(item => item.Hub == "Support" && item.Status is null && item.Attempt == 1) &&
            server.Any(item => item.CodeKind == ValioSignalRCode.Connected) &&
            server.Any(item => item.CodeKind == ValioSignalRCode.InvocationCompleted && item.Member == "Publish"),
            "The registered hub filter must observe the live server lifecycle and invocations.");
        SignalRChecks.Count(server, "invocation", "hub_error", "Publish", 1);
        SignalRChecks.Count(server, "invocation", "invocation_started", "Publish", 5);

        if (expectTelemetry)
        {
            SignalRChecks.CheckDurationUnits(all, points.ToArray());
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "invocation", "invocation_completed", "Publish", 2);
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "invocation", "hub_error", "Publish", 1);
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "invocation", "cancelled", "Publish", 1);
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "invocation", "invocation_started", "Publish", 0);
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "event", "handler_failed", "noticeChanged", 1);
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "connection", "connected", null, 2);
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "connection", "closed", null, 1);
            SignalRChecks.Telemetry(spans.ToArray(), points.ToArray(), "connection", "reconnected", null, 1);
        }
        else
        {
            SignalRChecks.Require(spans.IsEmpty && points.IsEmpty, "Diagnostic callbacks alone must not emit telemetry.");
        }

        await SignalRChecks.CheckHttpFailures(connection, deadline.Token);
        var exposed = JsonSerializer.Serialize(new { Records = all, Server = server, Spans = spans.ToArray(), Measurements = points.ToArray() });
        foreach (var secret in new[] { payloadSecret, querySecret, cookieSecret, handlerSecret, observerSecret, hubSecret, "private-http-error",
            firstConnectionId, reconnectedId, url.Host })
            SignalRChecks.Require(string.IsNullOrEmpty(secret) || !exposed.Contains(secret, StringComparison.Ordinal),
                "Exported diagnostic metadata contains private data.");
        Console.WriteLine("C# SignalR exchange passed.");

        /// <summary>Contains the observable, exported properties of a stopped activity.</summary>
        /// <param name="Name">The activity name.</param>
        /// <param name="StatusDescription">The optional activity status description.</param>
        /// <param name="Tags">The exported activity tags.</param>
        /// <param name="Events">The serialized activity events and tags.</param>
        public sealed record SignalRSpan(string Name, string? StatusDescription, KeyValuePair<string, object?>[] Tags, string Events);

        /// <summary>Holds a counter or duration value observed by the listener.</summary>
        /// <param name="Name">The published instrument name.</param>
        /// <param name="Unit">The published instrument unit.</param>
        /// <param name="Value">The emitted measurement.</param>
        /// <param name="Tags">The exported instrument tags.</param>
        public sealed record SignalRMeasurement(string Name, string? Unit, double Value, KeyValuePair<string, object?>[] Tags);

        /// <summary>Validates observed values in the standalone loopback process.</summary>
        public static class SignalRChecks
        {
            /// <summary>Fails the exchange if one of its invariants does not hold.</summary>
            /// <param name="condition">The invariant to check.</param>
            /// <param name="message">The reason reported on failure.</param>
            /// <exception cref="InvalidOperationException">The invariant failed.</exception>
            public static void Require(bool condition, string message)
            {
                if (!condition) throw new InvalidOperationException(message);
            }

            /// <summary>Waits for an asynchronous SignalR notification within the probe deadline.</summary>
            /// <param name="ready">Whether the notification has been observed.</param>
            /// <param name="token">The probe deadline.</param>
            /// <returns>The completion of the wait.</returns>
            /// <exception cref="OperationCanceledException">The deadline expired.</exception>
            public static async Task WaitAsync(Func<bool> ready, CancellationToken token)
            {
                while (!ready()) await Task.Delay(10, token);
            }

            /// <summary>Checks the number of callback events for a named operation or lifecycle stage.</summary>
            /// <param name="records">The observed callback events.</param>
            /// <param name="stage">The stage being checked.</param>
            /// <param name="code">The event code being checked.</param>
            /// <param name="member">The hub member, when applicable.</param>
            /// <param name="count">The number of expected events.</param>
            public static void Count(ValioSignalRDiagnostic[] records, string stage, string code, string? member, int count) =>
                Require(records.Count(item => item.Stage == stage && item.Code == code && item.Member == member) == count,
                    $"Expected {count} SignalR diagnostic records for {stage}/{code}/{member}.");

            /// <summary>Compares the real histogram samples in seconds with the corresponding callback measurements.</summary>
            /// <param name="records">The application observations for the completed exchange.</param>
            /// <param name="points">The measurements captured by the independent listener.</param>
            public static void CheckDurationUnits(ValioSignalRDiagnostic[] records, SignalRMeasurement[] points)
            {
                var elapsed = records.Where(item => item.CodeKind == ValioSignalRCode.InvocationCompleted)
                    .Select(item => item.Duration.TotalSeconds).Order().ToArray();
                var measured = points.Where(item => item.Name == "valio.signalr.operation.duration" &&
                    item.Unit == "s" && Matches(item.Tags, "invocation", "invocation_completed"))
                    .Select(item => item.Value).Order().ToArray();
                Require(elapsed.Length == 2 && elapsed.Any(value => value > 0) && measured.SequenceEqual(elapsed),
                    "The duration histogram and callback must represent exactly the same elapsed interval in different units.");
            }

            /// <summary>Injects native HTTP failures directly into the adapter to exercise status and category handling.</summary>
            /// <param name="connection">The borrowed connection, which remains owned by the probe.</param>
            /// <param name="token">The operation cancellation token.</param>
            /// <returns>The completion of the independent error classifications.</returns>
            /// <exception cref="InvalidOperationException">A native HTTP failure was swallowed.</exception>
            public static async Task CheckHttpFailures(HubConnection connection, CancellationToken token)
            {
                ValioSignalRDiagnostic? observed = null;
                using var probe = new ValioSignalRDiagnostics(connection, "Probe", item => observed = item);
                foreach (var (status, kind, wire) in new[]
                {
                    (401, ValioSignalRCode.Unauthorized, "unauthorized"),
                    (403, ValioSignalRCode.Forbidden, "forbidden"),
                    (503, ValioSignalRCode.InvocationFailed, "invocation_failed"),
                    (900, ValioSignalRCode.InvocationFailed, "invocation_failed")
                })
                {
                    var native = new System.Net.Http.HttpRequestException("private-http-error", null, (System.Net.HttpStatusCode)status);
                    try
                    {
                        await probe.InvokeAsync("Publish", _ => Task.FromException(native), token);
                        throw new InvalidOperationException("The adapter lost an HTTP failure.");
                    }
                    catch (ValioSignalRException error)
                    {
                        var diagnostic = error.Diagnostic;
                        Require(ReferenceEquals(observed, diagnostic) && ReferenceEquals(native, error.InnerException) &&
                            diagnostic.StageKind == ValioSignalRStage.Invocation && diagnostic.OutcomeKind == ValioSignalROutcome.Failed &&
                            diagnostic.CodeKind == kind && diagnostic.Code == wire &&
                            diagnostic.Status == (status == 900 ? null : (System.Net.HttpStatusCode?)status) &&
                            !error.ToString().Contains("private-http-error", StringComparison.Ordinal),
                            "An HTTP failure lost its category, bounded status or safe wrapper.");
                    }
                }
            }

            /// <summary>Checks terminal span and instrument cardinality and the names of their dimensions.</summary>
            /// <param name="spans">The recorded spans.</param>
            /// <param name="points">The recorded measurements.</param>
            /// <param name="stage">The operation stage.</param>
            /// <param name="code">The terminal status code.</param>
            /// <param name="member">The hub method or event, when applicable.</param>
            /// <param name="count">The expected number of spans, counter points, and duration points.</param>
            public static void Telemetry(SignalRSpan[] spans, SignalRMeasurement[] points, string stage, string code, string? member, int count)
            {
                var matchingSpans = spans.Where(item => item.Name == "valio.signalr." + stage && Matches(item.Tags, stage, code)).ToArray();
                Require(matchingSpans.Length == count && matchingSpans.All(item =>
                    Equals(Tag(item.Tags, "member"), member) && Tag(item.Tags, "attempt") is int attempt && attempt >= 1),
                    $"Expected {count} SignalR spans for {stage}/{code}/{member}.");
                var matchingPoints = points.Where(item => Matches(item.Tags, stage, code)).ToArray();
                Require(matchingPoints.Length == count * 2 && matchingPoints.All(item => item.Tags.Length == 3) &&
                    matchingPoints.Count(item => item is { Name: "valio.signalr.operations", Unit: "{operation}", Value: 1 }) == count &&
                    matchingPoints.Count(item => item is { Name: "valio.signalr.operation.duration", Unit: "s", Value: >= 0 }) == count,
                    $"Expected one counter and one duration point per {stage}/{code}/{member} operation.");
            }

            /// <summary>Identifies the tags shared by SignalR spans and measurements.</summary>
            /// <param name="tags">The span or measurement dimensions.</param>
            /// <param name="stage">The expected stage.</param>
            /// <param name="code">The expected event code.</param>
            /// <returns>Whether the dimensions describe the expected operation.</returns>
            private static bool Matches(KeyValuePair<string, object?>[] tags, string stage, string code) =>
                Equals(Tag(tags, "hub"), "Support") && Equals(Tag(tags, "stage"), stage) && Equals(Tag(tags, "code"), code);

            /// <summary>Gets the specified dimension under the shared SignalR telemetry prefix.</summary>
            /// <param name="tags">The exported dimensions.</param>
            /// <param name="name">The dimension, without its prefix.</param>
            /// <returns>The dimension value, or null when absent.</returns>
            private static object? Tag(KeyValuePair<string, object?>[] tags, string name) =>
                tags.SingleOrDefault(item => item.Key == "valio.signalr." + name).Value;
        }
        """;

    /// <summary>Implements the hub and application-owned contract shared by both wire exchanges.</summary>
    private const string HostTypes = """
        /// <summary>Implements the generated hub with two notifications and a deliberately refused invocation.</summary>
        public sealed class SupportHub : SupportHubBase
        {
            /// <inheritdoc />
            public override async Task<Receipt> Publish(DateTimeOffset when, Notice request)
            {
                if (request.WireNote == "refuse")
                    throw new HubException("publication refused");
                if (request.WireNote == "interrupt-transport")
                {
                    Context.GetHttpContext()!.Abort();
                    return new Receipt("transport interrupted");
                }
                var receipt = new Receipt("accepted:" + request.WireNote);
                await Clients.Caller.noticeChanged(request, request.WireNote == "first" ? when : null);
                await Clients.Caller.receiptReady(receipt);
                return receipt;
            }
        }

        namespace OwnerContracts
        {
            /// <summary>An application-owned receipt implementing the declared JSON shape.</summary>
            /// <param name="WireStatus">The application result carried by the receipt.</param>
            public sealed record Receipt([property: JsonPropertyName("wire_status")] string WireStatus);
        }
        """;

    /// <summary>Exercises DTO and nullable offset binding, independent subscriptions, and server failure propagation.</summary>
    /// <returns>The isolated runtime verification.</returns>
    [Test]
    public Task GeneratedHubAndClientPreservePayloadsSubscriptionLifetimeAndFailures() =>
        VerifyExchangeAsync(LegacyProgram, diagnostics: false, openTelemetry: false);

    /// <summary>Checks diagnostic events and their opt-in telemetry over the real SignalR transport.</summary>
    /// <param name="openTelemetry">Whether to generate the activity and meter instrumentation.</param>
    /// <returns>The isolated runtime verification.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public Task GeneratedHubAndClientObserveSignalRWithoutChangingTheExchange(bool openTelemetry)
    {
        var telemetryMode = openTelemetry ? "true" : "false";
        return VerifyExchangeAsync($"var expectTelemetry = {telemetryMode};\n{DiagnosticProgram}",
            diagnostics: !openTelemetry, openTelemetry: openTelemetry, imports: DiagnosticImports);
    }

    /// <summary>Generates the SDK, compiles the chosen probe and runs it against its temporary server.</summary>
    /// <param name="program">The probe executed by the top-level program.</param>
    /// <param name="diagnostics">Whether to emit the diagnostic callback independently of telemetry.</param>
    /// <param name="openTelemetry">Whether to emit diagnostic activities and measurements.</param>
    /// <param name="imports">Additional using directives required by the probe.</param>
    /// <returns>The completion of the compilation and loopback exchange.</returns>
    private static async Task VerifyExchangeAsync(string program, bool diagnostics, bool openTelemetry, string imports = "")
    {
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(Specification));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        var document = new IrBuilder(new SchemaResolver(parsed.Document!), new NamingConverter()).BuildFromOpenApi(parsed.Document!);
        var context = new GenerationContext
        {
            IrDocument = document,
            Configuration = new GenerationConfiguration
            {
                Namespace = "Sdk",
                GenerateClients = true,
                NamingConvention = new NamingConventions { Properties = NamingConvention.PascalCase },
            },
            PluginOptions = new CSharpGenerationOptions
            {
                GenerateSignalRHubs = true,
                SignalRDiagnostics = diagnostics,
                SignalROpenTelemetry = openTelemetry,
                UseDateTimeOffset = true,
                ExternalTypes = new Dictionary<string, string> { ["Receipt"] = "global::OwnerContracts.Receipt" },
            },
        };
        var naming = new CSharpNamingConverter();
        var renderer = new CSharpAstRenderer();
        await new CSharpModelsStep(naming, renderer).ExecuteAsync(context);
        await new CSharpSignalRStep(naming, renderer).ExecuteAsync(context);

        var registration = diagnostics || openTelemetry ? ServerRegistration : "host.Services.AddSignalR();";
        var source = string.Join('\n', imports, HostSetup, registration, HostStart, program, HostTypes);
        var output = await CompileAndRunAsync(context, source);
        output.Should().Contain("C# SignalR exchange passed.");
    }

    /// <summary>Compiles the generated SDK and runs a consumer with only the dependencies enabled by its profile.</summary>
    /// <param name="context">The shared model and SignalR generation result.</param>
    /// <param name="source">The standalone program exercising the generated declarations.</param>
    /// <returns>The output of the successfully compiled consumer.</returns>
    private static async Task<string> CompileAndRunAsync(GenerationContext context, string source)
    {
        var directory = Directory.CreateTempSubdirectory("valio-csharp-signalr-");
        try
        {
            foreach (var file in context.GeneratedFiles)
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, Path.GetFileName(file.RelativePath)), file.Content);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Program.cs"), source);
            var clients = context.Configuration.GenerateClients;
            var clientPackage = clients
                ? """<ItemGroup><PackageReference Include="Microsoft.AspNetCore.SignalR.Client" Version="10.0.0" /></ItemGroup>"""
                : string.Empty;
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Smoke.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                    <NuGetAudit>false</NuGetAudit>
                  </PropertyGroup>
                  {clientPackage}
                </Project>
                """);
            var packageSource = clients ? """<add key="nuget.org" value="https://api.nuget.org/v3/index.json" />""" : string.Empty;
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "NuGet.Config"), $"""
                <configuration>
                  <packageSources>
                    <clear />
                    {packageSource}
                  </packageSources>
                </configuration>
                """);

            var (exitCode, output) = await RunAsync(directory.FullName);
            exitCode.Should().Be(0, "the generated SignalR SDK must compile and run its consumer: {0}", output);
            return output;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Starts the temporary SDK project and captures compilation and runtime diagnostics.</summary>
    /// <param name="directory">The isolated directory owned by the test.</param>
    /// <returns>The exit code and combined output.</returns>
    /// <exception cref="TimeoutException">The restore, build or exchange did not finish in two minutes.</exception>
    private static async Task<(int ExitCode, string Output)> RunAsync(string directory)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("--project");
        start.ArgumentList.Add("Smoke.csproj");
        start.ArgumentList.Add("--verbosity");
        start.ArgumentList.Add("quiet");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("Generated C# SignalR runtime probe exceeded two minutes.");
        }
        return (process.ExitCode, await output + await error);
    }
}
