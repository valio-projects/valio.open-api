#nullable enable

/// <summary>Preserves the native cause for local inspection. Only the diagnostic is intended for telemetry.</summary>
public sealed class ValioSignalRException : global::System.Exception
{
    /// <summary>Wraps the original exception without formatting its message or data.</summary>
    /// <param name="diagnostic">The failure event delivered to the observer.</param>
    /// <param name="cause">The original failure, which may contain private data.</param>
    internal ValioSignalRException(ValioSignalRDiagnostic diagnostic, global::System.Exception cause)
        : base(diagnostic.Hub + " " + diagnostic.Stage + " failed (" + diagnostic.Code + ")", cause) => Diagnostic = diagnostic;

    /// <summary>Gets the safe metadata for the failed operation.</summary>
    /// <value>The same immutable event delivered to the observer.</value>
    public ValioSignalRDiagnostic Diagnostic { get; }

    /// <summary>Formats the failure without the potentially sensitive native cause.</summary>
    /// <returns>The safe summary of the failure.</returns>
    public override string ToString() => Message;
}

/// <summary>Preserves cancellation semantics, token and original cause while exposing only the diagnostic by default.</summary>
public sealed class ValioSignalRCanceledException : global::System.OperationCanceledException
{
    /// <summary>Preserves the native cancellation token and exception for application code.</summary>
    /// <param name="diagnostic">The metadata for the canceled operation.</param>
    /// <param name="cause">The original cancellation, which may contain private data.</param>
    internal ValioSignalRCanceledException(ValioSignalRDiagnostic diagnostic, global::System.OperationCanceledException cause)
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
internal sealed partial class ValioSignalRDiagnostics : global::System.IDisposable
{
    /// <summary>The application-owned connection, which remains usable after adapter disposal.</summary>
    private readonly global::Microsoft.AspNetCore.SignalR.Client.HubConnection _connection;
    /// <summary>The hub identifier from the source contract.</summary>
    private readonly string _hub;
    /// <summary>The optional application observer, which can run on SignalR callback threads.</summary>
    private readonly global::System.Action<ValioSignalRDiagnostic>? _observer;
    /// <summary>Tracks independent subscription handles and protects registration against concurrent disposal.</summary>
    private readonly global::System.Collections.Generic.HashSet<Subscription> _subscriptions = new();
    /// <summary>Suppresses notifications from callbacks already dispatched during disposal.</summary>
    private volatile bool _disposed;
    /// <summary>Counts only application starts and native reconnect cycles visible to this adapter.</summary>
    private int _attempt;

    /// <summary>Attaches one set of lifecycle callbacks without starting the connection.</summary>
    /// <param name="connection">The caller-owned connection.</param>
    /// <param name="hub">The name of the hub in the contract.</param>
    /// <param name="observer">Optional observer of immutable, payload-free metadata.</param>
    /// <exception cref="global::System.ArgumentNullException">The caller omitted the connection.</exception>
    internal ValioSignalRDiagnostics(global::Microsoft.AspNetCore.SignalR.Client.HubConnection connection,
        string hub, global::System.Action<ValioSignalRDiagnostic>? observer)
    {
        _connection = connection ?? throw new global::System.ArgumentNullException(nameof(connection));
        _hub = hub;
        _observer = observer;
        _attempt = connection.State == global::Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Disconnected ? 0 : 1;
        connection.Reconnecting += Reconnecting;
        connection.Reconnected += Reconnected;
        connection.Closed += Closed;
    }

    /// <summary>Observes the explicit initial start, which has no native Connected event.</summary>
    /// <param name="token">The token passed to the native start.</param>
    /// <returns>The observed start operation.</returns>
    /// <exception cref="ValioSignalRCanceledException">The start was canceled.</exception>
    /// <exception cref="ValioSignalRException">The start failed.</exception>
    internal global::System.Threading.Tasks.Task StartAsync(global::System.Threading.CancellationToken token) =>
        RunAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Connecting, ValioSignalRCode.Connected,
            ValioSignalRCode.ConnectFailed, _connection.StartAsync, token, global::System.Threading.Interlocked.Increment(ref _attempt));

    /// <summary>Stops the borrowed connection independently of the native Closed notification.</summary>
    /// <param name="token">The token passed to the native stop.</param>
    /// <returns>The observed stop operation.</returns>
    /// <exception cref="ValioSignalRCanceledException">The stop was canceled.</exception>
    /// <exception cref="ValioSignalRException">The stop failed.</exception>
    internal global::System.Threading.Tasks.Task StopAsync(global::System.Threading.CancellationToken token) =>
        RunAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Stopping, ValioSignalRCode.Stopped,
            ValioSignalRCode.StopFailed, _connection.StopAsync, token, global::System.Math.Max(1, global::System.Threading.Volatile.Read(ref _attempt)));

    /// <summary>Observes a resultless RPC without changing wire argument ordering.</summary>
    /// <param name="member">The declared method name.</param>
    /// <param name="invoke">The generated native invocation.</param>
    /// <param name="token">Cancellation of the invocation wait.</param>
    /// <returns>The observed operation.</returns>
    /// <exception cref="ValioSignalRCanceledException">The local invocation wait was canceled.</exception>
    /// <exception cref="ValioSignalRException">The RPC failed.</exception>
    internal global::System.Threading.Tasks.Task InvokeAsync(string member,
        global::System.Func<global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task> invoke,
        global::System.Threading.CancellationToken token) =>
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
    internal global::System.Threading.Tasks.Task<T> InvokeAsync<T>(string member,
        global::System.Func<global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<T>> invoke,
        global::System.Threading.CancellationToken token) =>
        RunAsync<T>(ValioSignalRStage.Invocation, member, ValioSignalRCode.InvocationStarted, ValioSignalRCode.InvocationCompleted,
            ValioSignalRCode.InvocationFailed, invoke, token);

    /// <summary>Registers a typed event binder and retains the native subscription until either owner releases it.</summary>
    /// <param name="member">The exact event name from the contract.</param>
    /// <param name="register">The generated native registration with its parameter type array.</param>
    /// <param name="handler">The generated binder and application handler.</param>
    /// <returns>An independently disposable handle for this registration.</returns>
    /// <exception cref="ValioSignalRException">The registration failed or the adapter was disposed.</exception>
    internal global::System.IDisposable Subscribe(string member,
        global::System.Func<global::System.Func<object?[], global::System.Threading.Tasks.Task>, global::System.IDisposable> register,
        global::System.Func<object?[], global::System.Threading.Tasks.Task> handler)
    {
        var scope = Begin(ValioSignalRStage.Subscription, member);
        Subscription subscription;
        try
        {
            lock (_subscriptions)
            {
                ThrowIfDisposed();
                var native = register(arguments => RunAsync(ValioSignalRStage.Event, member, ValioSignalRCode.EventReceived,
                    ValioSignalRCode.EventHandled, ValioSignalRCode.HandlerFailed, _ => handler(arguments), global::System.Threading.CancellationToken.None));
                subscription = new Subscription(this, member, native);
                _subscriptions.Add(subscription);
            }
        }
        catch (global::System.Exception error)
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
        global::System.Collections.Generic.List<global::System.Exception>? failures = null;
        foreach (var registration in subscriptions)
        {
            try { registration.Dispose(); }
            catch (global::System.Exception error) { (failures ??= new()).Add(error); }
        }
        if (failures is not null)
            throw Failure(scope, ValioSignalRCode.DisposeFailed, new global::System.AggregateException(failures));
        Complete(scope, ValioSignalRCode.Disposed);
    }

    /// <summary>Tracks a single, independently disposable registration on a shared connection.</summary>
    /// <param name="owner">The adapter that registered the handler.</param>
    /// <param name="member">The declared notification name.</param>
    /// <param name="native">The native registration handle.</param>
    private sealed class Subscription(ValioSignalRDiagnostics owner, string member, global::System.IDisposable native) : global::System.IDisposable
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
            catch (global::System.Exception error) { throw owner.Failure(scope, ValioSignalRCode.UnsubscriptionFailed, error); }
            owner.Complete(scope, ValioSignalRCode.Unsubscribed);
        }
    }

    /// <summary>Refuses new requests after the handler lifetime has ended.</summary>
    /// <exception cref="global::System.ObjectDisposedException">The adapter has already been disposed.</exception>
    private void ThrowIfDisposed()
    {
        if (_disposed) throw new global::System.ObjectDisposedException(_hub);
    }

    /// <summary>Records the beginning of a native automatic reconnect cycle, without projecting internal retries.</summary>
    /// <param name="error">The original connection failure, excluded from telemetry.</param>
    /// <returns>A completed notification task.</returns>
    private global::System.Threading.Tasks.Task Reconnecting(global::System.Exception? error)
    {
        global::System.Threading.Interlocked.CompareExchange(ref _attempt, 1, 0);
        global::System.Threading.Interlocked.Increment(ref _attempt);
        return Lifecycle(ValioSignalRCode.Reconnecting, error);
    }

    /// <summary>Records successful native reconnection without exposing the new connection identifier.</summary>
    /// <param name="connectionId">The identifier supplied by SignalR, excluded from telemetry.</param>
    /// <returns>A completed notification task.</returns>
    private global::System.Threading.Tasks.Task Reconnected(string? connectionId) => Lifecycle(ValioSignalRCode.Reconnected);

    /// <summary>Distinguishes a normal connection closure from an unexpected disconnection.</summary>
    /// <param name="error">The optional native closure error, excluded from telemetry.</param>
    /// <returns>A completed notification task.</returns>
    private global::System.Threading.Tasks.Task Closed(global::System.Exception? error) =>
        Lifecycle(error is null ? ValioSignalRCode.Closed : ValioSignalRCode.ConnectionLost, error);

    /// <summary>Reports a standalone lifecycle transition without attaching another set of native callbacks.</summary>
    /// <param name="code">The stable transition code.</param>
    /// <param name="error">The optional native exception from which only an HTTP status may be retained.</param>
    /// <returns>A completed notification task.</returns>
    private global::System.Threading.Tasks.Task Lifecycle(ValioSignalRCode code, global::System.Exception? error = null)
    {
        if (!_disposed)
        {
            var diagnostic = new ValioSignalRDiagnostic(_hub, null, ValioSignalRStage.Connection, code,
                global::System.Math.Max(1, global::System.Threading.Volatile.Read(ref _attempt)), global::System.TimeSpan.Zero, ReadStatus(error));
            if (diagnostic.OutcomeKind == ValioSignalROutcome.Started)
                Notify(diagnostic);
            else
                Report(diagnostic, null);
        }
        return global::System.Threading.Tasks.Task.CompletedTask;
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
    private global::System.Threading.Tasks.Task RunAsync(ValioSignalRStage stage, string? member,
        ValioSignalRCode started, ValioSignalRCode completed, ValioSignalRCode failed,
        global::System.Func<global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task> action,
        global::System.Threading.CancellationToken token, int attempt = 1) =>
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
    private async global::System.Threading.Tasks.Task<T> RunAsync<T>(ValioSignalRStage stage, string? member,
        ValioSignalRCode started, ValioSignalRCode completed, ValioSignalRCode failed,
        global::System.Func<global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<T>> action,
        global::System.Threading.CancellationToken token, int attempt = 1)
    {
        var scope = Begin(stage, member, attempt);
        try
        {
            ThrowIfDisposed();
            Notify(new ValioSignalRDiagnostic(_hub, member, stage, started, attempt, global::System.TimeSpan.Zero));
            var result = await action(token).ConfigureAwait(false);
            Complete(scope, completed);
            return result;
        }
        catch (global::System.Exception error)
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
        var timestamp = global::System.Diagnostics.Stopwatch.GetTimestamp();
        object? state = null;
        BeginTelemetry(_hub, member, stage, ref state);
        return new Scope(stage, member, attempt, timestamp, state);
    }

    /// <summary>Extracts a bounded HTTP status without inspecting or formatting the native error text.</summary>
    /// <param name="cause">The immediate native exception, when available.</param>
    /// <returns>The reported status, or null if absent or outside the valid HTTP range.</returns>
    private static global::System.Net.HttpStatusCode? ReadStatus(global::System.Exception? cause) =>
        cause is global::System.Net.Http.HttpRequestException { StatusCode: { } status } && (int)status is >= 100 and <= 599
            ? status : null;

    /// <summary>Preserves the native exception while publishing only its stable category and safe operation context.</summary>
    /// <param name="scope">The failed operation.</param>
    /// <param name="fallback">The failure code specific to this boundary.</param>
    /// <param name="cause">The native exception, used locally only.</param>
    /// <returns>A cause-preserving exception with a safe summary and the reported diagnostic.</returns>
    private global::System.Exception Failure(Scope scope, ValioSignalRCode fallback, global::System.Exception cause)
    {
        var status = ReadStatus(cause);
        var code = cause switch
        {
            global::System.TimeoutException or
                global::System.OperationCanceledException { InnerException: global::System.TimeoutException } => ValioSignalRCode.Timeout,
            global::System.OperationCanceledException => ValioSignalRCode.Cancelled,
            global::Microsoft.AspNetCore.SignalR.HubException when scope.Stage == ValioSignalRStage.Invocation => ValioSignalRCode.HubError,
            _ when status == global::System.Net.HttpStatusCode.Unauthorized => ValioSignalRCode.Unauthorized,
            _ when status == global::System.Net.HttpStatusCode.Forbidden => ValioSignalRCode.Forbidden,
            _ => fallback
        };
        var diagnostic = Complete(scope, code, status);
        return cause is global::System.OperationCanceledException cancelled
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
        var elapsed = global::System.Diagnostics.Stopwatch.GetElapsedTime(scope.Start);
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
        catch (global::System.Exception) { /* Observers cannot replace native results or failures. */ }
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
