#nullable enable
using global::System;
using global::System.Collections.Generic;
using global::System.Diagnostics;
using global::System.Threading.Tasks;
using global::Microsoft.AspNetCore.SignalR;

/// <summary>Observes the server pipeline for exactly one generated SignalR contract.</summary>
/// <typeparam name="THub">The generated base shared by the hub implementations for this contract.</typeparam>
/// <remarks>Instances own only contract metadata and the observer. They may be shared by concurrent calls.</remarks>
public abstract class ValioSignalRHubFilter<THub> : IHubFilter where THub : Hub
{
    /// <summary>Holds the canonical contract spelling of each known method.</summary>
    private readonly HashSet<string> _methods;

    /// <summary>Publishes observations and times each operation independently.</summary>
    private readonly ValioSignalRServerDiagnostics _diagnostics;

    /// <summary>Initializes the filter with metadata supplied by the generated declaration.</summary>
    /// <param name="hub">The hub name from the contract.</param>
    /// <param name="methods">The declared method names, excluding client notifications.</param>
    /// <param name="observer">Optional thread-safe observer of immutable metadata.</param>
    private protected ValioSignalRHubFilter(string hub, string[] methods, Action<ValioSignalRDiagnostic>? observer)
    {
        _methods = new HashSet<string>(methods, StringComparer.OrdinalIgnoreCase);
        _diagnostics = new ValioSignalRServerDiagnostics(hub, observer);
    }

    /// <summary>Registers the supplied instance with a concrete implementation of this hub contract.</summary>
    /// <typeparam name="TImplementation">An application hub derived from the generated hub base.</typeparam>
    /// <param name="options">The per-hub options configured by the server's SignalR builder.</param>
    public void Register<TImplementation>(HubOptions<TImplementation> options) where TImplementation : THub =>
        options.AddFilter(this);

    /// <summary>Observes a bound hub invocation without inspecting its arguments, result or caller.</summary>
    /// <param name="invocationContext">The original context passed to the next filter.</param>
    /// <param name="next">The remaining pipeline, called exactly once.</param>
    /// <returns>The original invocation result, including null.</returns>
    /// <remarks>Unknown member names are omitted. Failures and cancellation propagate unchanged.</remarks>
    public ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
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
    public Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next) =>
        context.Hub is THub
            ? _diagnostics.ObserveAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Connecting,
                ValioSignalRCode.Connected, ValioSignalRCode.ConnectFailed, () => ForwardAsync(next(context))).AsTask()
            : next(context);

    /// <summary>Observes disconnection while forwarding the original reason to the rest of the pipeline.</summary>
    /// <param name="context">The original lifetime context.</param>
    /// <param name="exception">The original disconnect reason, or null on normal closure.</param>
    /// <param name="next">The next disconnected handler.</param>
    /// <returns>The disconnected handler's completion, including any failure or cancellation.</returns>
    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next) =>
        context.Hub is THub
            ? _diagnostics.ObserveAsync(ValioSignalRStage.Connection, null, ValioSignalRCode.Disconnecting,
                exception is null ? ValioSignalRCode.Disconnected : ValioSignalRCode.ConnectionLost,
                ValioSignalRCode.DisconnectFailed, () => ForwardAsync(next(context, exception))).AsTask()
            : next(context, exception);

    /// <summary>Adapts a resultless lifecycle callback to the common pipeline without changing its outcome.</summary>
    /// <param name="task">The task returned by the native continuation.</param>
    /// <returns>Null after successful completion.</returns>
    private static async ValueTask<object?> ForwardAsync(Task task)
    {
        await task.ConfigureAwait(false);
        return null;
    }
}

/// <summary>Runs each server operation once and publishes only fixed categories and declared contract names.</summary>
/// <param name="hub">The generated hub name.</param>
/// <param name="observer">The optional application observer.</param>
internal sealed partial class ValioSignalRServerDiagnostics(string hub, Action<ValioSignalRDiagnostic>? observer)
{
    /// <summary>Measures the supplied continuation, including synchronous failures and incomplete value tasks.</summary>
    /// <param name="stage">The lifecycle or invocation boundary.</param>
    /// <param name="member">The canonical declared method, or null when no contract method applies.</param>
    /// <param name="started">The initial notification.</param>
    /// <param name="completed">The terminal notification when the continuation succeeds.</param>
    /// <param name="failed">The failure category when no specific classification applies.</param>
    /// <param name="next">The continuation supplied by ASP.NET Core.</param>
    /// <returns>The exact value supplied by the continuation.</returns>
    /// <exception cref="Exception">The original hub failure is rethrown after recording its category and duration.</exception>
    internal async ValueTask<object?> ObserveAsync(ValioSignalRStage stage, string? member,
        ValioSignalRCode started, ValioSignalRCode completed, ValioSignalRCode failed, Func<ValueTask<object?>> next)
    {
        var start = Stopwatch.GetTimestamp();
        var parent = Activity.Current;
        Activity? owned = null;
        BeginTelemetry(hub, member, stage, parent, ref owned);
        Notify(new ValioSignalRDiagnostic(hub, member, stage, started, 1, TimeSpan.Zero));
        var code = completed;
        try
        {
            return await next().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            code = error switch
            {
                TimeoutException or OperationCanceledException { InnerException: TimeoutException } => ValioSignalRCode.Timeout,
                OperationCanceledException => ValioSignalRCode.Cancelled,
                HubException when stage == ValioSignalRStage.Invocation => ValioSignalRCode.HubError,
                _ => failed
            };
            throw;
        }
        finally
        {
            var diagnostic = new ValioSignalRDiagnostic(hub, member, stage, code, 1, Stopwatch.GetElapsedTime(start));
            EndTelemetry(diagnostic, parent, owned);
            Notify(diagnostic);
        }
    }

    /// <summary>Isolates observer failures and ambient activity changes from the hub pipeline.</summary>
    /// <param name="diagnostic">The immutable metadata for this boundary.</param>
    private void Notify(ValioSignalRDiagnostic diagnostic)
    {
        if (observer is null) return;
        var previous = Activity.Current;
        try { observer(diagnostic); }
        catch (Exception) { /* The observer cannot replace the hub outcome. */ }
        finally { RestoreActivity(previous); }
    }

    /// <summary>Restores the ambient activity even when a listener changes it or throws.</summary>
    /// <param name="previous">The activity visible before entering an observer or listener.</param>
    private static void RestoreActivity(Activity? previous)
    {
        if (ReferenceEquals(Activity.Current, previous)) return;
        try { Activity.Current = previous; }
        catch (Exception) { /* Activity.Current has already changed before notifications run. */ }
    }

    /// <summary>Starts a fallback span only when the server has no current activity.</summary>
    /// <param name="hubName">The declared hub name.</param>
    /// <param name="member">The optional declared method name.</param>
    /// <param name="stage">The current operation boundary.</param>
    /// <param name="parent">The existing activity, if supplied by the host.</param>
    /// <param name="owned">Receives the activity that the generated filter must complete.</param>
    static partial void BeginTelemetry(string hubName, string? member, ValioSignalRStage stage,
        Activity? parent, ref Activity? owned);

    /// <summary>Records the terminal event, then completes only the activity owned by the filter.</summary>
    /// <param name="diagnostic">The terminal observation.</param>
    /// <param name="parent">The host activity, when available.</param>
    /// <param name="owned">The sampled fallback activity, if any.</param>
    static partial void EndTelemetry(ValioSignalRDiagnostic diagnostic, Activity? parent, Activity? owned);
}
