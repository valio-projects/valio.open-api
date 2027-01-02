using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Generated.Support;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

var serverCalls = new ConcurrentQueue<(string Trace, string Parent)>();
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == "Microsoft.AspNetCore.SignalR.Server",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
    ActivityStarted = activity => serverCalls.Enqueue((activity.TraceId.ToString(), activity.ParentSpanId.ToString())),
};
ActivitySource.AddActivityListener(listener);
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.ClearProviders();
var serverEvents = new ConcurrentQueue<ValioSignalRDiagnostic>();
var serverFilter = new SupportSignalRHubFilter(onValioDiagnostic: serverEvents.Enqueue);
builder.Services.AddSignalR().AddHubOptions<SupportHub>(options => serverFilter.Register(options));
await using var application = builder.Build();
application.MapHub<SupportHub>(SupportHubBase.HubPath);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await application.StartAsync(deadline.Token);

var address = application.Urls.Single();
var url = new Uri(new Uri(address), SupportSignalRClient.HubPath);
await using var connection = new HubConnectionBuilder().WithUrl(url).Build();
var events = new ConcurrentQueue<ValioSignalRDiagnostic>();
using var client = new SupportSignalRClient(connection, onValioDiagnostic: events.Enqueue);
var notices = Channel.CreateUnbounded<(string Sequence, int? Attempt)>();
var removedHandlerCalls = 0;
var removedSubscription = client.OnSupportChanged((_, _) =>
{
    Interlocked.Increment(ref removedHandlerCalls);
    return Task.CompletedTask;
});
using var subscription = client.OnSupportChanged((message, attempt) =>
{
    notices.Writer.TryWrite((message.VisibleSequence, attempt));
    return Task.CompletedTask;
});
var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var signal = client.OnWalletChanged(() =>
{
    heartbeat.TrySetResult();
    return Task.CompletedTask;
});

await client.StartAsync(deadline.Token);
var ticket = Guid.NewGuid();
var first = await client.SubscribeTicket(ticket, deadline.Token);
var firstNotice = await notices.Reader.ReadAsync(deadline.Token);
if (!first.Succeeded || firstNotice != ("9007199254740993", null) || Volatile.Read(ref removedHandlerCalls) != 1)
    throw new InvalidOperationException("The .NET client did not receive the typed result and both event arguments.");

removedSubscription.Dispose();
var second = await client.SubscribeTicket(ticket, deadline.Token);
var secondNotice = await notices.Reader.ReadAsync(deadline.Token);
if (!second.Succeeded || secondNotice != firstNotice || Volatile.Read(ref removedHandlerCalls) != 1)
    throw new InvalidOperationException("Disposing one .NET subscription changed the other handler's delivery.");

await client.Heartbeat(deadline.Token);
await heartbeat.Task.WaitAsync(deadline.Token);
try
{
    await client.SubscribeTicket(Guid.Empty, deadline.Token);
    throw new InvalidOperationException("The generated .NET client accepted a rejected invocation.");
}
catch (ValioSignalRException failure) when (failure.Diagnostic.CodeKind == ValioSignalRCode.HubError &&
                                           failure.InnerException is HubException)
{
    if (!ReferenceEquals(failure.Diagnostic, events.Last(item => item.CodeKind == ValioSignalRCode.HubError)))
        throw new InvalidOperationException("The client published a different diagnostic for the same rejection.");
}
await client.StopAsync(deadline.Token);
if (events.Count(item => item.CodeKind == ValioSignalRCode.InvocationCompleted) != 3 ||
    events.Count(item => item.CodeKind == ValioSignalRCode.Connected) != 1 || events.Count(item => item.CodeKind == ValioSignalRCode.Stopped) != 1)
    throw new InvalidOperationException("The generated .NET client emitted an unexpected lifecycle.");
Console.WriteLine("SignalR .NET exchange and observed lifecycle passed.");

var probe = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardOutput = true };
probe.ArgumentList.Add(Path.GetFullPath("../../../../client/dist/probe.js", AppContext.BaseDirectory));
probe.ArgumentList.Add(address);
using var child = Process.Start(probe) ?? throw new InvalidOperationException("Node did not start.");
var output = child.StandardOutput.ReadToEndAsync(deadline.Token);
try
{
    await child.WaitForExitAsync(deadline.Token);
}
finally
{
    if (!child.HasExited)
        child.Kill(entireProcessTree: true);
}
if (child.ExitCode != 0)
    throw new InvalidOperationException("The TypeScript exchange failed.");

var parents = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (parents.Length != 4 || parents.Distinct(StringComparer.Ordinal).Count() != 4)
    throw new InvalidOperationException("Expected a distinct W3C parent for each generated client invocation.");
foreach (var value in parents)
{
    var parent = value.Split('-');
    if (parent.Length != 4 || serverCalls.Count(pair => pair == (parent[1], parent[2])) != 1)
        throw new InvalidOperationException("A TypeScript invocation did not reach exactly one server span.");
}
await application.StopAsync(deadline.Token);
if (serverEvents.Count(item => item.CodeKind == ValioSignalRCode.Connected) != 3 ||
    serverEvents.Count(item => item.CodeKind == ValioSignalRCode.InvocationStarted) != 9 ||
    serverEvents.Count(item => item.CodeKind == ValioSignalRCode.InvocationCompleted) != 7 ||
    serverEvents.Count(item => item.CodeKind == ValioSignalRCode.HubError) != 2)
    throw new InvalidOperationException("The server filter missed or repeated a lifecycle event.");
Console.WriteLine("SignalR TypeScript exchange passed. Four W3C parents, one restart and one send confirmed.");
Console.WriteLine("Server filter confirmed seven successes and two remote errors across three connections.");

/// <summary>Implements the generated contract for the local round-trip probe.</summary>
public sealed class SupportHub : SupportHubBase
{
    /// <inheritdoc />
    /// <exception cref="HubException">The probe uses an empty identifier to exercise the rejection path.</exception>
    public override async Task<RealtimeResult> SubscribeTicket(Guid ticketId)
    {
        if (ticketId == Guid.Empty)
            throw new HubException("private-rejection-marker");
        await Clients.Caller.SupportChanged(new SupportChanged { VisibleSequence = "9007199254740993" }, null);
        return new RealtimeResult { Succeeded = true };
    }

    /// <inheritdoc />
    public override Task Heartbeat() => Clients.Caller.WalletChanged();
}
