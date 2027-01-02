#nullable enable
using global::Microsoft.AspNetCore.SignalR;

/// <summary>Observes the server pipeline for exactly one generated SignalR contract.</summary>
/// <typeparam name="THub">The generated base shared by the hub implementations for this contract.</typeparam>
/// <remarks>Instances own only contract metadata and the observer. They may be shared by concurrent calls.</remarks>
public abstract class ValioSignalRHubFilter<THub> : global::Microsoft.AspNetCore.SignalR.IHubFilter
    where THub : global::Microsoft.AspNetCore.SignalR.Hub
{
    /// <summary>Holds the canonical contract spelling of each known method.</summary>
    private readonly global::System.Collections.Generic.HashSet<string> _methods;

    /// <summary>Publishes observations and times each operation independently.</summary>
    private readonly ValioSignalRServerDiagnostics _diagnostics;

    /// <summary>Initializes the filter with metadata supplied by the generated declaration.</summary>
    /// <param name="hub">The hub name from the contract.</param>
    /// <param name="methods">The declared method names, excluding client notifications.</param>
    /// <param name="observer">Optional thread-safe observer of immutable metadata.</param>
    private protected ValioSignalRHubFilter(string hub, string[] methods, global::System.Action<ValioSignalRDiagnostic>? observer)
    {
        _methods = new global::System.Collections.Generic.HashSet<string>(methods, global::System.StringComparer.OrdinalIgnoreCase);
        _diagnostics = new ValioSignalRServerDiagnostics(hub, observer);
    }

    /// <summary>Registers the supplied instance with a concrete implementation of this hub contract.</summary>
    /// <typeparam name="TImplementation">An application hub derived from the generated hub base.</typeparam>
    /// <param name="options">The per-hub options configured by the server's SignalR builder.</param>
    public void Register<TImplementation>(global::Microsoft.AspNetCore.SignalR.HubOptions<TImplementation> options) where TImplementation : THub =>
        options.AddFilter(this);

    /// <summary>Observes a bound hub invocation without inspecting its arguments, result or caller.</summary>
    /// <param name="invocationContext">The original context passed to the next filter.</param>
    /// <param name="next">The remaining pipeline, called exactly once.</param>
    /// <returns>The original invocation result, including null.</returns>
    /// <remarks>Unknown member names are omitted. Failures and cancellation propagate unchanged.</remarks>
    public global::System.Threading.Tasks.ValueTask<object?> InvokeMethodAsync(
        global::Microsoft.AspNetCore.SignalR.HubInvocationContext invocationContext,
        global::System.Func<global::Microsoft.AspNetCore.SignalR.HubInvocationContext, global::System.Threading.Tasks.ValueTask<object?>> next)
    {
        if (invocationContext.Hub is not THub)
            return next(invocationContext);

        _methods.TryGetValue(invocationContext.HubMethodName, out var member);
        return _diagnostics.ObserveAsync(ValioSignalRStage.Invocation, member, ValioSignalRCode.InvocationStarted,
            ValioSignalRCode.InvocationCompleted, ValioSignalRCode.InvocationFailed, () => next(invocationContext));
    }

    /// <summary>Observes the connected pipeline after the server has selected this hub.</summary>
    /// <param name="context">The original lifetime context.</param>
    /// <param name="next">The next connected handler.</param>
    /// <returns>The connected handler's completion, including any failure or cancellation.</returns>
    public global::System.Threading.Tasks.Task OnConnectedAsync(
        global::Microsoft.AspNetCore.SignalR.HubLifetimeContext context,
        global::System.Func<global::Microsoft.AspNetCore.SignalR.HubLifetimeContext, global::System.Threading.Tasks.Task> next) =>
        context.Hub is THub
            ? _diagnostics.ObserveAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Connecting,
                ValioSignalRCode.Connected, ValioSignalRCode.ConnectFailed, () => ForwardAsync(next(context))).AsTask()
            : next(context);

    /// <summary>Observes disconnection while forwarding the original reason to the rest of the pipeline.</summary>
    /// <param name="context">The original lifetime context.</param>
    /// <param name="exception">The original disconnect reason, or null on normal closure.</param>
    /// <param name="next">The next disconnected handler.</param>
    /// <returns>The disconnected handler's completion, including any failure or cancellation.</returns>
    public global::System.Threading.Tasks.Task OnDisconnectedAsync(
        global::Microsoft.AspNetCore.SignalR.HubLifetimeContext context, global::System.Exception? exception,
        global::System.Func<global::Microsoft.AspNetCore.SignalR.HubLifetimeContext, global::System.Exception?, global::System.Threading.Tasks.Task> next) =>
        context.Hub is THub
            ? _diagnostics.ObserveAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Disconnecting,
                exception is null ? ValioSignalRCode.Disconnected : ValioSignalRCode.ConnectionLost,
                ValioSignalRCode.DisconnectFailed, () => ForwardAsync(next(context, exception))).AsTask()
            : next(context, exception);

    /// <summary>Adapts a resultless lifecycle callback to the common pipeline without changing its outcome.</summary>
    /// <param name="task">The task returned by the native continuation.</param>
    /// <returns>Null after successful completion.</returns>
    private static async global::System.Threading.Tasks.ValueTask<object?> ForwardAsync(global::System.Threading.Tasks.Task task)
    {
        await task.ConfigureAwait(false);
        return null;
    }
}

/// <summary>Runs each server operation once and publishes only fixed categories and declared contract names.</summary>
/// <param name="hub">The generated hub name.</param>
/// <param name="observer">The optional application observer.</param>
internal sealed partial class ValioSignalRServerDiagnostics(string hub, global::System.Action<ValioSignalRDiagnostic>? observer)
{
    /// <summary>Measures the supplied continuation, including synchronous failures and incomplete value tasks.</summary>
    /// <param name="stage">The lifecycle or invocation boundary.</param>
    /// <param name="member">The canonical declared method, or null when no contract method applies.</param>
    /// <param name="started">The initial notification.</param>
    /// <param name="completed">The terminal notification when the continuation succeeds.</param>
    /// <param name="failed">The failure category when no specific classification applies.</param>
    /// <param name="next">The continuation supplied by ASP.NET Core.</param>
    /// <returns>The exact value supplied by the continuation.</returns>
    /// <exception cref="global::System.Exception">The original hub failure is rethrown after recording its category and duration.</exception>
    internal async global::System.Threading.Tasks.ValueTask<object?> ObserveAsync(ValioSignalRStage stage, string? member,
        ValioSignalRCode started, ValioSignalRCode completed, ValioSignalRCode failed, global::System.Func<global::System.Threading.Tasks.ValueTask<object?>> next)
    {
        var start = global::System.Diagnostics.Stopwatch.GetTimestamp();
        var parent = global::System.Diagnostics.Activity.Current;
        global::System.Diagnostics.Activity? owned = null;
        BeginTelemetry(hub, member, stage, parent, ref owned);
        Notify(new ValioSignalRDiagnostic(hub, member, stage, started, 1, global::System.TimeSpan.Zero));
        var code = completed;
        try
        {
            return await next().ConfigureAwait(false);
        }
        catch (global::System.Exception error)
        {
            code = error switch
            {
                global::System.TimeoutException or
                    global::System.OperationCanceledException { InnerException: global::System.TimeoutException } => ValioSignalRCode.Timeout,
                global::System.OperationCanceledException => ValioSignalRCode.Cancelled,
                global::Microsoft.AspNetCore.SignalR.HubException when stage == ValioSignalRStage.Invocation => ValioSignalRCode.HubError,
                _ => failed
            };
            throw;
        }
        finally
        {
            var diagnostic = new ValioSignalRDiagnostic(hub, member, stage, code, 1, global::System.Diagnostics.Stopwatch.GetElapsedTime(start));
            EndTelemetry(diagnostic, parent, owned);
            Notify(diagnostic);
        }
    }

    /// <summary>Isolates observer failures and ambient activity changes from the hub pipeline.</summary>
    /// <param name="diagnostic">The immutable metadata for this boundary.</param>
    private void Notify(ValioSignalRDiagnostic diagnostic)
    {
        if (observer is null) return;
        var previous = global::System.Diagnostics.Activity.Current;
        try { observer(diagnostic); }
        catch (global::System.Exception) { /* The observer cannot replace the hub outcome. */ }
        finally { RestoreActivity(previous); }
    }

    /// <summary>Restores the ambient activity even when a listener changes it or throws.</summary>
    /// <param name="previous">The activity visible before entering an observer or listener.</param>
    private static void RestoreActivity(global::System.Diagnostics.Activity? previous)
    {
        if (ReferenceEquals(global::System.Diagnostics.Activity.Current, previous)) return;
        try { global::System.Diagnostics.Activity.Current = previous; }
        catch (global::System.Exception) { /* global::System.Diagnostics.Activity.Current has already changed before notifications run. */ }
    }

    /// <summary>Starts a fallback span only when the server has no current activity.</summary>
    /// <param name="hubName">The declared hub name.</param>
    /// <param name="member">The optional declared method name.</param>
    /// <param name="stage">The current operation boundary.</param>
    /// <param name="parent">The existing activity, if supplied by the host.</param>
    /// <param name="owned">Receives the activity that the generated filter must complete.</param>
    static partial void BeginTelemetry(string hubName, string? member, ValioSignalRStage stage,
        global::System.Diagnostics.Activity? parent, ref global::System.Diagnostics.Activity? owned);

    /// <summary>Records the terminal event, then completes only the activity owned by the filter.</summary>
    /// <param name="diagnostic">The terminal observation.</param>
    /// <param name="parent">The host activity, when available.</param>
    /// <param name="owned">The sampled fallback activity, if any.</param>
    static partial void EndTelemetry(ValioSignalRDiagnostic diagnostic, global::System.Diagnostics.Activity? parent, global::System.Diagnostics.Activity? owned);
}
