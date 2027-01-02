#nullable enable
using global::System;
using global::System.Collections.Generic;
using global::System.Diagnostics;
using global::System.Threading;
using global::System.Threading.Tasks;
using global::Microsoft.AspNetCore.SignalR;
using global::Microsoft.AspNetCore.SignalR.Client;

/// <summary>Identifies the SignalR operation boundary at which an observation was made.</summary>
public enum ValioSignalRStage
{
    /// <summary>Starting, stopping or observing a lifecycle change on the borrowed connection.</summary>
    Connection,
    /// <summary>Invoking a declared server method through the official client.</summary>
    Invocation,
    /// <summary>Attaching a generated notification handler.</summary>
    Subscription,
    /// <summary>Running a notification handler with arguments bound by SignalR.</summary>
    Event,
    /// <summary>Removing a single notification registration.</summary>
    Unsubscription,
    /// <summary>Releasing the adapter's own registrations.</summary>
    Dispose
}

/// <summary>Identifies an operation milestone or an error without parsing native messages.</summary>
public enum ValioSignalRCode
{
    /// <summary>The application requested a connection start through the adapter.</summary>
    Connecting,
    /// <summary>The initial start completed.</summary>
    Connected,
    /// <summary>The requested connection start failed.</summary>
    ConnectFailed,
    /// <summary>The application requested a connection stop.</summary>
    Stopping,
    /// <summary>The requested stop completed.</summary>
    Stopped,
    /// <summary>The requested stop failed.</summary>
    StopFailed,
    /// <summary>The borrowed connection closed normally.</summary>
    Closed,
    /// <summary>The borrowed connection closed with a native error.</summary>
    ConnectionLost,
    /// <summary>The native client entered its automatic reconnect loop.</summary>
    Reconnecting,
    /// <summary>The native client completed its reconnect loop.</summary>
    Reconnected,
    /// <summary>The adapter began an invocation.</summary>
    InvocationStarted,
    /// <summary>The invocation returned successfully.</summary>
    InvocationCompleted,
    /// <summary>The native invocation failed outside the other known categories.</summary>
    InvocationFailed,
    /// <summary>The server rejected the invocation with a HubException.</summary>
    HubError,
    /// <summary>The native operation was canceled.</summary>
    Cancelled,
    /// <summary>The native operation reported a timeout.</summary>
    Timeout,
    /// <summary>The server rejected the request with HTTP 401.</summary>
    Unauthorized,
    /// <summary>The server rejected the request with HTTP 403.</summary>
    Forbidden,
    /// <summary>The native client registered a notification handler.</summary>
    Subscribed,
    /// <summary>Notification registration failed.</summary>
    SubscriptionFailed,
    /// <summary>The native client delivered a notification to a handler.</summary>
    EventReceived,
    /// <summary>A notification handler completed successfully.</summary>
    EventHandled,
    /// <summary>A notification handler failed.</summary>
    HandlerFailed,
    /// <summary>The handler registration was released.</summary>
    Unsubscribed,
    /// <summary>The native registration could not be released.</summary>
    UnsubscriptionFailed,
    /// <summary>The adapter released its own registrations.</summary>
    Disposed,
    /// <summary>One or more registrations could not be released.</summary>
    DisposeFailed
}

/// <summary>Classifies an observation independently of the operation being observed.</summary>
public enum ValioSignalROutcome
{
    /// <summary>The operation has begun and has no result yet.</summary>
    Started,
    /// <summary>The operation completed successfully.</summary>
    Succeeded,
    /// <summary>The operation failed or the connection closed unexpectedly.</summary>
    Failed,
    /// <summary>The operation was canceled without a timeout.</summary>
    Cancelled,
    /// <summary>The native connection reported a standalone lifecycle transition.</summary>
    Observed
}

/// <summary>Provides immutable, payload-free SignalR metadata to the application and instrumentation.</summary>
/// <remarks>The string properties carry stable wire names. The enum properties support exhaustive application logic.</remarks>
public sealed class ValioSignalRDiagnostic
{
    /// <summary>Captures the operation boundary, outcome and elapsed time at the point of observation.</summary>
    /// <param name="hub">The hub name declared in the contract.</param>
    /// <param name="member">The declared method or notification name, when applicable.</param>
    /// <param name="stage">The boundary at which the observation was made.</param>
    /// <param name="code">The observed milestone or failure category.</param>
    /// <param name="attempt">The one-based visible attempt number.</param>
    /// <param name="duration">The elapsed operation time.</param>
    /// <param name="status">The HTTP status available from the native failure, if any.</param>
    internal ValioSignalRDiagnostic(string hub, string? member, ValioSignalRStage stage, ValioSignalRCode code,
        int attempt, TimeSpan duration, global::System.Net.HttpStatusCode? status = null)
    {
        Hub = hub;
        Member = member;
        StageKind = stage;
        CodeKind = code;
        Stage = ToWireValue(stage);
        var description = Describe(code);
        Code = description.Name;
        OutcomeKind = description.Outcome;
        Attempt = attempt;
        Duration = duration;
        Status = status;
    }

    /// <summary>Gets the hub name declared by the source contract.</summary>
    /// <value>The stable hub name without the configured endpoint or connection identifier.</value>
    public string Hub { get; }

    /// <summary>Gets the method or notification involved in the operation.</summary>
    /// <value>The declared wire name, or null for a connection-wide event.</value>
    public string? Member { get; }

    /// <summary>Gets the operation boundary for use in application code.</summary>
    /// <value>The typed equivalent of <see cref="Stage"/>.</value>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public ValioSignalRStage StageKind { get; }

    /// <summary>Gets the operation boundary for logs, metrics and traces.</summary>
    /// <value>The stable wire name of <see cref="StageKind"/>.</value>
    public string Stage { get; }

    /// <summary>Gets the milestone or failure category for use in application code.</summary>
    /// <value>The typed equivalent of <see cref="Code"/>.</value>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public ValioSignalRCode CodeKind { get; }

    /// <summary>Gets the milestone or failure category for logs, metrics and traces.</summary>
    /// <value>The stable wire name of <see cref="CodeKind"/>.</value>
    public string Code { get; }

    /// <summary>Gets the outcome shared by operations with different stages and codes.</summary>
    /// <value>The typed equivalent of <see cref="Outcome"/>.</value>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public ValioSignalROutcome OutcomeKind { get; }

    /// <summary>Gets the outcome for comparison across generated clients.</summary>
    /// <value>The stable wire name of <see cref="OutcomeKind"/>.</value>
    public string Outcome => ToWireValue(OutcomeKind);

    /// <summary>Gets the HTTP status exposed by the native transport.</summary>
    /// <value>A status from 100 through 599, or null when no valid status was reported.</value>
    public global::System.Net.HttpStatusCode? Status { get; }

    /// <summary>Gets the number of the visible start or reconnect attempt.</summary>
    /// <value>A one-based connection attempt, or one for a member operation.</value>
    public int Attempt { get; }

    /// <summary>Gets the elapsed operation time.</summary>
    /// <value>The measured interval, or zero for a start or standalone notification.</value>
    public TimeSpan Duration { get; }

    /// <summary>Gets elapsed time in the unit used by diagnostic callbacks across languages.</summary>
    /// <value>Elapsed milliseconds including fractional milliseconds.</value>
    public double DurationMs => Duration.TotalMilliseconds;

    /// <summary>Returns the stable stage used by the observer, spans and metric dimensions.</summary>
    /// <param name="stage">The typed SignalR boundary.</param>
    /// <returns>The language-independent stage name.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The stage has no declared wire name.</exception>
    public static string ToWireValue(ValioSignalRStage stage) => stage switch
    {
        ValioSignalRStage.Connection => "connection",
        ValioSignalRStage.Invocation => "invocation",
        ValioSignalRStage.Subscription => "subscription",
        ValioSignalRStage.Event => "event",
        ValioSignalRStage.Unsubscription => "unsubscription",
        ValioSignalRStage.Dispose => "dispose",
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    /// <summary>Returns the stable name of a milestone or failure category.</summary>
    /// <param name="code">The typed SignalR milestone or failure.</param>
    /// <returns>The language-independent code.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The code has no declared wire name.</exception>
    public static string ToWireValue(ValioSignalRCode code) => Describe(code).Name;

    /// <summary>Returns the stable outcome name shared by all SignalR stages.</summary>
    /// <param name="outcome">The typed operation outcome.</param>
    /// <returns>The language-independent outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The outcome has no declared wire name.</exception>
    public static string ToWireValue(ValioSignalROutcome outcome) => outcome switch
    {
        ValioSignalROutcome.Started => "started",
        ValioSignalROutcome.Succeeded => "succeeded",
        ValioSignalROutcome.Failed => "failed",
        ValioSignalROutcome.Cancelled => "cancelled",
        ValioSignalROutcome.Observed => "observed",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    /// <summary>Assigns each code its wire name and outcome together so telemetry and callbacks cannot disagree.</summary>
    /// <param name="code">The milestone or failure identified by the adapter.</param>
    /// <returns>The stable name and associated outcome.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The code is outside the declared set.</exception>
    private static (string Name, ValioSignalROutcome Outcome) Describe(ValioSignalRCode code) => code switch
    {
        ValioSignalRCode.Connecting => ("connecting", ValioSignalROutcome.Started),
        ValioSignalRCode.Connected => ("connected", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.ConnectFailed => ("connect_failed", ValioSignalROutcome.Failed),
        ValioSignalRCode.Stopping => ("stopping", ValioSignalROutcome.Started),
        ValioSignalRCode.Stopped => ("stopped", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.StopFailed => ("stop_failed", ValioSignalROutcome.Failed),
        ValioSignalRCode.Closed => ("closed", ValioSignalROutcome.Observed),
        ValioSignalRCode.ConnectionLost => ("connection_lost", ValioSignalROutcome.Failed),
        ValioSignalRCode.Reconnecting => ("reconnecting", ValioSignalROutcome.Started),
        ValioSignalRCode.Reconnected => ("reconnected", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.InvocationStarted => ("invocation_started", ValioSignalROutcome.Started),
        ValioSignalRCode.InvocationCompleted => ("invocation_completed", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.InvocationFailed => ("invocation_failed", ValioSignalROutcome.Failed),
        ValioSignalRCode.HubError => ("hub_error", ValioSignalROutcome.Failed),
        ValioSignalRCode.Cancelled => ("cancelled", ValioSignalROutcome.Cancelled),
        ValioSignalRCode.Timeout => ("timeout", ValioSignalROutcome.Failed),
        ValioSignalRCode.Unauthorized => ("unauthorized", ValioSignalROutcome.Failed),
        ValioSignalRCode.Forbidden => ("forbidden", ValioSignalROutcome.Failed),
        ValioSignalRCode.Subscribed => ("subscribed", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.SubscriptionFailed => ("subscription_failed", ValioSignalROutcome.Failed),
        ValioSignalRCode.EventReceived => ("event_received", ValioSignalROutcome.Started),
        ValioSignalRCode.EventHandled => ("event_handled", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.HandlerFailed => ("handler_failed", ValioSignalROutcome.Failed),
        ValioSignalRCode.Unsubscribed => ("unsubscribed", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.UnsubscriptionFailed => ("unsubscription_failed", ValioSignalROutcome.Failed),
        ValioSignalRCode.Disposed => ("disposed", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.DisposeFailed => ("dispose_failed", ValioSignalROutcome.Failed),
        _ => throw new ArgumentOutOfRangeException(nameof(code))
    };
}

/// <summary>Preserves the native cause for local inspection. Only the diagnostic is intended for telemetry.</summary>
public sealed class ValioSignalRException : Exception
{
    /// <summary>Wraps the original exception without formatting its message or data.</summary>
    /// <param name="diagnostic">The failure event delivered to the observer.</param>
    /// <param name="cause">The original failure, which may contain private data.</param>
    internal ValioSignalRException(ValioSignalRDiagnostic diagnostic, Exception cause)
        : base(diagnostic.Hub + " " + diagnostic.Stage + " failed (" + diagnostic.Code + ")", cause) => Diagnostic = diagnostic;

    /// <summary>Gets the safe metadata for the failed operation.</summary>
    /// <value>The same immutable event delivered to the observer.</value>
    public ValioSignalRDiagnostic Diagnostic { get; }

    /// <summary>Formats the failure without the potentially sensitive native cause.</summary>
    /// <returns>The safe summary of the failure.</returns>
    public override string ToString() => Message;
}

/// <summary>Preserves cancellation semantics, token and original cause while exposing only the diagnostic by default.</summary>
public sealed class ValioSignalRCanceledException : OperationCanceledException
{
    /// <summary>Preserves the native cancellation token and exception for application code.</summary>
    /// <param name="diagnostic">The metadata for the canceled operation.</param>
    /// <param name="cause">The original cancellation, which may contain private data.</param>
    internal ValioSignalRCanceledException(ValioSignalRDiagnostic diagnostic, OperationCanceledException cause)
        : base(diagnostic.Hub + " " + diagnostic.Stage + " canceled (" + diagnostic.Code + ")", cause, cause.CancellationToken) =>
        Diagnostic = diagnostic;

    /// <summary>Gets the safe metadata for the canceled operation.</summary>
    /// <value>The cancellation or timeout event.</value>
    public ValioSignalRDiagnostic Diagnostic { get; }

    /// <summary>Formats cancellation without the potentially sensitive native cause.</summary>
    /// <returns>The safe summary of the cancellation.</returns>
    public override string ToString() => Message;
}

/// <summary>Owns the adapter's subscriptions and forwards safe observations for a borrowed connection.</summary>
internal sealed partial class ValioSignalRDiagnostics : IDisposable
{
    /// <summary>The application-owned connection, which remains usable after adapter disposal.</summary>
    private readonly HubConnection _connection;
    /// <summary>The hub identifier from the source contract.</summary>
    private readonly string _hub;
    /// <summary>The optional application observer, which can run on SignalR callback threads.</summary>
    private readonly Action<ValioSignalRDiagnostic>? _observer;
    /// <summary>Tracks independent subscription handles and protects registration against concurrent disposal.</summary>
    private readonly HashSet<Subscription> _subscriptions = new();
    /// <summary>Suppresses notifications from callbacks already dispatched during disposal.</summary>
    private volatile bool _disposed;
    /// <summary>Counts only application starts and native reconnect cycles visible to this adapter.</summary>
    private int _attempt;

    /// <summary>Attaches one set of lifecycle callbacks without starting the connection.</summary>
    /// <param name="connection">The caller-owned connection.</param>
    /// <param name="hub">The name of the hub in the contract.</param>
    /// <param name="observer">Optional observer of immutable, payload-free metadata.</param>
    /// <exception cref="ArgumentNullException">The caller omitted the connection.</exception>
    internal ValioSignalRDiagnostics(HubConnection connection, string hub, Action<ValioSignalRDiagnostic>? observer)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _hub = hub;
        _observer = observer;
        _attempt = connection.State == HubConnectionState.Disconnected ? 0 : 1;
        connection.Reconnecting += Reconnecting;
        connection.Reconnected += Reconnected;
        connection.Closed += Closed;
    }

    /// <summary>Observes the explicit initial start, which has no native Connected event.</summary>
    /// <param name="token">The token passed to the native start.</param>
    /// <returns>The observed start operation.</returns>
    /// <exception cref="ValioSignalRCanceledException">The start was canceled.</exception>
    /// <exception cref="ValioSignalRException">The start failed.</exception>
    internal Task StartAsync(CancellationToken token) =>
        RunAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Connecting, ValioSignalRCode.Connected,
            ValioSignalRCode.ConnectFailed, _connection.StartAsync, token, Interlocked.Increment(ref _attempt));

    /// <summary>Stops the borrowed connection independently of the native Closed notification.</summary>
    /// <param name="token">The token passed to the native stop.</param>
    /// <returns>The observed stop operation.</returns>
    /// <exception cref="ValioSignalRCanceledException">The stop was canceled.</exception>
    /// <exception cref="ValioSignalRException">The stop failed.</exception>
    internal Task StopAsync(CancellationToken token) =>
        RunAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Stopping, ValioSignalRCode.Stopped,
            ValioSignalRCode.StopFailed, _connection.StopAsync, token, Math.Max(1, Volatile.Read(ref _attempt)));

    /// <summary>Observes a resultless RPC without changing wire argument ordering.</summary>
    /// <param name="member">The declared method name.</param>
    /// <param name="invoke">The generated native invocation.</param>
    /// <param name="token">Cancellation of the invocation wait.</param>
    /// <returns>The observed operation.</returns>
    /// <exception cref="ValioSignalRCanceledException">The local invocation wait was canceled.</exception>
    /// <exception cref="ValioSignalRException">The RPC failed.</exception>
    internal Task InvokeAsync(string member, Func<CancellationToken, Task> invoke, CancellationToken token) =>
        RunAsync(ValioSignalRStage.Invocation, member, ValioSignalRCode.InvocationStarted, ValioSignalRCode.InvocationCompleted,
            ValioSignalRCode.InvocationFailed, invoke, token);

    /// <summary>Observes a typed RPC without inspecting its arguments or result.</summary>
    /// <typeparam name="T">The response type from the contract.</typeparam>
    /// <param name="member">The declared method name.</param>
    /// <param name="invoke">The generated native invocation.</param>
    /// <param name="token">Cancellation of the invocation wait.</param>
    /// <returns>The native RPC result.</returns>
    /// <exception cref="ValioSignalRCanceledException">The local invocation wait was canceled.</exception>
    /// <exception cref="ValioSignalRException">The RPC failed.</exception>
    internal Task<T> InvokeAsync<T>(string member, Func<CancellationToken, Task<T>> invoke, CancellationToken token) =>
        RunAsync<T>(ValioSignalRStage.Invocation, member, ValioSignalRCode.InvocationStarted, ValioSignalRCode.InvocationCompleted,
            ValioSignalRCode.InvocationFailed, invoke, token);

    /// <summary>Registers a typed event binder and retains the native subscription until either owner releases it.</summary>
    /// <param name="member">The exact event name from the contract.</param>
    /// <param name="register">The generated native registration with its parameter type array.</param>
    /// <param name="handler">The generated binder and application handler.</param>
    /// <returns>An independently disposable handle for this registration.</returns>
    /// <exception cref="ValioSignalRException">The registration failed or the adapter was disposed.</exception>
    internal IDisposable Subscribe(string member, Func<Func<object?[], Task>, IDisposable> register, Func<object?[], Task> handler)
    {
        var scope = Begin(ValioSignalRStage.Subscription, member);
        Subscription subscription;
        try
        {
            lock (_subscriptions)
            {
                ThrowIfDisposed();
                var native = register(arguments => RunAsync(ValioSignalRStage.Event, member, ValioSignalRCode.EventReceived,
                    ValioSignalRCode.EventHandled, ValioSignalRCode.HandlerFailed, _ => handler(arguments), CancellationToken.None));
                subscription = new Subscription(this, member, native);
                _subscriptions.Add(subscription);
            }
        }
        catch (Exception error)
        {
            throw Failure(scope, ValioSignalRCode.SubscriptionFailed, error);
        }
        Complete(scope, ValioSignalRCode.Subscribed);
        return subscription;
    }

    /// <summary>Removes the adapter's handlers exactly once while leaving the underlying connection alive.</summary>
    /// <exception cref="ValioSignalRException">One or more native registrations failed to detach.</exception>
    public void Dispose()
    {
        Subscription[] subscriptions;
        lock (_subscriptions)
        {
            if (_disposed) return;
            _disposed = true;
            subscriptions = new Subscription[_subscriptions.Count];
            _subscriptions.CopyTo(subscriptions);
        }
        var scope = Begin(ValioSignalRStage.Dispose, null);
        _connection.Reconnecting -= Reconnecting;
        _connection.Reconnected -= Reconnected;
        _connection.Closed -= Closed;
        List<Exception>? failures = null;
        foreach (var registration in subscriptions)
        {
            try { registration.Dispose(); }
            catch (Exception error) { (failures ??= new()).Add(error); }
        }
        if (failures is not null)
            throw Failure(scope, ValioSignalRCode.DisposeFailed, new AggregateException(failures));
        Complete(scope, ValioSignalRCode.Disposed);
    }

    /// <summary>Tracks a single, independently disposable registration on a shared connection.</summary>
    /// <param name="owner">The adapter that registered the handler.</param>
    /// <param name="member">The declared notification name.</param>
    /// <param name="native">The native registration handle.</param>
    private sealed class Subscription(ValioSignalRDiagnostics owner, string member, IDisposable native) : IDisposable
    {
        /// <summary>Releases only this registration, including when disposal races adapter cleanup.</summary>
        /// <exception cref="ValioSignalRException">The native handler could not be removed.</exception>
        public void Dispose()
        {
            lock (owner._subscriptions)
            {
                if (!owner._subscriptions.Remove(this)) return;
            }
            var scope = owner.Begin(ValioSignalRStage.Unsubscription, member);
            try { native.Dispose(); }
            catch (Exception error) { throw owner.Failure(scope, ValioSignalRCode.UnsubscriptionFailed, error); }
            owner.Complete(scope, ValioSignalRCode.Unsubscribed);
        }
    }

    /// <summary>Refuses new requests after the handler lifetime has ended.</summary>
    /// <exception cref="ObjectDisposedException">The adapter has already been disposed.</exception>
    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(_hub);
    }

    /// <summary>Records the beginning of a native automatic reconnect cycle, without projecting internal retries.</summary>
    /// <param name="error">The original connection failure, excluded from telemetry.</param>
    /// <returns>A completed notification task.</returns>
    private Task Reconnecting(Exception? error)
    {
        Interlocked.CompareExchange(ref _attempt, 1, 0);
        Interlocked.Increment(ref _attempt);
        return Lifecycle(ValioSignalRCode.Reconnecting, error);
    }

    /// <summary>Records successful native reconnection without exposing the new connection identifier.</summary>
    /// <param name="connectionId">The identifier supplied by SignalR, excluded from telemetry.</param>
    /// <returns>A completed notification task.</returns>
    private Task Reconnected(string? connectionId) => Lifecycle(ValioSignalRCode.Reconnected);

    /// <summary>Distinguishes a normal connection closure from an unexpected disconnection.</summary>
    /// <param name="error">The optional native closure error, excluded from telemetry.</param>
    /// <returns>A completed notification task.</returns>
    private Task Closed(Exception? error) =>
        Lifecycle(error is null ? ValioSignalRCode.Closed : ValioSignalRCode.ConnectionLost, error);

    /// <summary>Reports a standalone lifecycle transition without attaching another set of native callbacks.</summary>
    /// <param name="code">The stable transition code.</param>
    /// <param name="error">The optional native exception from which only an HTTP status may be retained.</param>
    /// <returns>A completed notification task.</returns>
    private Task Lifecycle(ValioSignalRCode code, Exception? error = null)
    {
        if (!_disposed)
        {
            var diagnostic = new ValioSignalRDiagnostic(_hub, null, ValioSignalRStage.Connection, code,
                Math.Max(1, Volatile.Read(ref _attempt)), TimeSpan.Zero, ReadStatus(error));
            if (diagnostic.OutcomeKind == ValioSignalROutcome.Started)
                Notify(diagnostic);
            else
                Report(diagnostic, null);
        }
        return Task.CompletedTask;
    }

    /// <summary>Adapts resultless methods and event handlers to the common asynchronous observation path.</summary>
    /// <param name="stage">The observed operation boundary.</param>
    /// <param name="member">The declared wire member, if applicable.</param>
    /// <param name="started">The initial milestone.</param>
    /// <param name="completed">The successful outcome.</param>
    /// <param name="failed">The default failure category.</param>
    /// <param name="action">The native asynchronous action.</param>
    /// <param name="token">The operation cancellation token.</param>
    /// <param name="attempt">The externally observable attempt number.</param>
    /// <returns>The completion of the native action.</returns>
    /// <exception cref="ValioSignalRCanceledException">The forwarded action was canceled.</exception>
    /// <exception cref="ValioSignalRException">The forwarded action failed.</exception>
    private Task RunAsync(ValioSignalRStage stage, string? member, ValioSignalRCode started, ValioSignalRCode completed, ValioSignalRCode failed,
        Func<CancellationToken, Task> action, CancellationToken token, int attempt = 1) =>
        RunAsync<object?>(stage, member, started, completed, failed, async cancellation =>
        {
            await action(cancellation).ConfigureAwait(false);
            return null;
        }, token, attempt);

    /// <summary>Observes the full invocation lifetime, including synchronous failures from native call preparation.</summary>
    /// <typeparam name="T">The untouched operation result.</typeparam>
    /// <param name="stage">The observed operation boundary.</param>
    /// <param name="member">The declared wire member, if applicable.</param>
    /// <param name="started">The initial milestone.</param>
    /// <param name="completed">The successful outcome.</param>
    /// <param name="failed">The default failure category.</param>
    /// <param name="action">The native asynchronous action.</param>
    /// <param name="token">The operation cancellation token.</param>
    /// <param name="attempt">The externally observable attempt number.</param>
    /// <returns>The original operation result.</returns>
    /// <exception cref="ValioSignalRCanceledException">The native operation was canceled.</exception>
    /// <exception cref="ValioSignalRException">The native operation failed.</exception>
    private async Task<T> RunAsync<T>(ValioSignalRStage stage, string? member, ValioSignalRCode started, ValioSignalRCode completed, ValioSignalRCode failed,
        Func<CancellationToken, Task<T>> action, CancellationToken token, int attempt = 1)
    {
        var scope = Begin(stage, member, attempt);
        try
        {
            ThrowIfDisposed();
            Notify(new ValioSignalRDiagnostic(_hub, member, stage, started, attempt, TimeSpan.Zero));
            var result = await action(token).ConfigureAwait(false);
            Complete(scope, completed);
            return result;
        }
        catch (Exception error)
        {
            throw Failure(scope, failed, error);
        }
    }

    /// <summary>Captures call-local timing and tracing state, never invocation data or native exceptions.</summary>
    /// <param name="stage">The stable operation stage.</param>
    /// <param name="member">The declared wire name, if applicable.</param>
    /// <param name="attempt">The one-based visible attempt.</param>
    /// <param name="start">The monotonic start timestamp.</param>
    /// <param name="telemetry">The optional instrumentation state.</param>
    private readonly struct Scope(ValioSignalRStage stage, string? member, int attempt, long start, object? telemetry)
    {
        /// <summary>Gets the boundary being timed.</summary>
        /// <value>The stage shared by the start and terminal events.</value>
        internal ValioSignalRStage Stage { get; } = stage;

        /// <summary>Gets the relevant hub member.</summary>
        /// <value>The declared member name, or null for connection-wide operations.</value>
        internal string? Member { get; } = member;

        /// <summary>Gets the visible attempt number when timing started.</summary>
        /// <value>The one-based attempt number.</value>
        internal int Attempt { get; } = attempt;

        /// <summary>Gets the monotonic start time.</summary>
        /// <value>The timestamp used to measure elapsed time.</value>
        internal long Start { get; } = start;

        /// <summary>Gets the instrumentation context created for this operation.</summary>
        /// <value>The operation-local tracing state, or null when instrumentation is disabled.</value>
        internal object? Telemetry { get; } = telemetry;
    }

    /// <summary>Creates independent timing and sampling state for a single operation.</summary>
    /// <param name="stage">The observed boundary.</param>
    /// <param name="member">The declared wire name, if applicable.</param>
    /// <param name="attempt">The visible attempt number.</param>
    /// <returns>The state passed only to this operation's completion.</returns>
    private Scope Begin(ValioSignalRStage stage, string? member, int attempt = 1)
    {
        var timestamp = Stopwatch.GetTimestamp();
        object? state = null;
        BeginTelemetry(_hub, member, stage, ref state);
        return new Scope(stage, member, attempt, timestamp, state);
    }

    /// <summary>Extracts a bounded HTTP status without inspecting or formatting the native error text.</summary>
    /// <param name="cause">The immediate native exception, when available.</param>
    /// <returns>The reported status, or null if absent or outside the valid HTTP range.</returns>
    private static global::System.Net.HttpStatusCode? ReadStatus(Exception? cause) =>
        cause is global::System.Net.Http.HttpRequestException { StatusCode: { } status } && (int)status is >= 100 and <= 599
            ? status : null;

    /// <summary>Preserves the native exception while publishing only its stable category and safe operation context.</summary>
    /// <param name="scope">The failed operation.</param>
    /// <param name="fallback">The failure code specific to this boundary.</param>
    /// <param name="cause">The native exception, used locally only.</param>
    /// <returns>A cause-preserving exception with a safe summary and the reported diagnostic.</returns>
    private Exception Failure(Scope scope, ValioSignalRCode fallback, Exception cause)
    {
        var status = ReadStatus(cause);
        var code = cause switch
        {
            TimeoutException or OperationCanceledException { InnerException: TimeoutException } => ValioSignalRCode.Timeout,
            OperationCanceledException => ValioSignalRCode.Cancelled,
            HubException when scope.Stage == ValioSignalRStage.Invocation => ValioSignalRCode.HubError,
            _ when status == global::System.Net.HttpStatusCode.Unauthorized => ValioSignalRCode.Unauthorized,
            _ when status == global::System.Net.HttpStatusCode.Forbidden => ValioSignalRCode.Forbidden,
            _ => fallback
        };
        var diagnostic = Complete(scope, code, status);
        return cause is OperationCanceledException cancelled
            ? new ValioSignalRCanceledException(diagnostic, cancelled)
            : new ValioSignalRException(diagnostic, cause);
    }

    /// <summary>Finalizes an operation once using the monotonic elapsed duration.</summary>
    /// <param name="scope">The operation being completed.</param>
    /// <param name="code">The final outcome code.</param>
    /// <param name="status">The HTTP status reported by the native transport, when available.</param>
    /// <returns>The exact observation used by the observer and any exception.</returns>
    private ValioSignalRDiagnostic Complete(Scope scope, ValioSignalRCode code, global::System.Net.HttpStatusCode? status = null)
    {
        var elapsed = Stopwatch.GetElapsedTime(scope.Start);
        var diagnostic = new ValioSignalRDiagnostic(_hub, scope.Member, scope.Stage, code, scope.Attempt, elapsed, status);
        Report(diagnostic, scope.Telemetry);
        return diagnostic;
    }

    /// <summary>Records only terminal outcomes and discrete lifecycle notifications as measurements.</summary>
    /// <param name="diagnostic">The safe observation.</param>
    /// <param name="state">The optional tracing state.</param>
    private void Report(ValioSignalRDiagnostic diagnostic, object? state)
    {
        EndTelemetry(diagnostic, state);
        Notify(diagnostic);
    }

    /// <summary>Isolates observer exceptions from connection, RPC and notification behavior.</summary>
    /// <param name="diagnostic">The immutable metadata delivered to the observer.</param>
    private void Notify(ValioSignalRDiagnostic diagnostic)
    {
        try { _observer?.Invoke(diagnostic); }
        catch (Exception) { /* Observers cannot replace native results or failures. */ }
    }

    /// <summary>Optionally starts an Activity when the OpenTelemetry source was generated.</summary>
    /// <param name="hub">The declared hub identifier.</param>
    /// <param name="member">The optional member name.</param>
    /// <param name="stage">The current stable operation boundary.</param>
    /// <param name="state">Receives the optional tracing state.</param>
    static partial void BeginTelemetry(string hub, string? member, ValioSignalRStage stage, ref object? state);

    /// <summary>Optionally completes an Activity and records metrics for one outcome.</summary>
    /// <param name="diagnostic">The metadata for the final outcome.</param>
    /// <param name="state">The optional tracing state.</param>
    static partial void EndTelemetry(ValioSignalRDiagnostic diagnostic, object? state);
}
