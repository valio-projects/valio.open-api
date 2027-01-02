#nullable enable

/// <summary>Provides opt-in Activity and Meter instrumentation for generated SignalR clients.</summary>
internal sealed partial class ValioSignalRDiagnostics
{
    /// <summary>Identifies the instrumentation scope for both traces and metrics.</summary>
    private const string TelemetrySourceName = "ValIO.SignalR";

    /// <summary>Distinguishes an operation whose span was sampled out from an event with no start.</summary>
    private static readonly object NoTelemetryActivity = new();

    /// <summary>Registers the tracing source on first use of tracing.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.ActivitySource> TelemetryActivitySource = new(() => new(TelemetrySourceName));

    /// <summary>Registers the metrics source on first use of metrics.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.Metrics.Meter> TelemetryMeter = new(() => new(TelemetrySourceName));

    /// <summary>Counts completed SignalR operations by hub, stage, and code.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.Metrics.Counter<long>> TelemetryOperations =
        new(() => TelemetryMeter.Value.CreateCounter<long>(
            "valio.signalr.operations", "{operation}", "Number of completed SignalR operations"));

    /// <summary>Measures completed operations in seconds, matching the TypeScript histogram.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.Metrics.Histogram<double>> TelemetryDuration =
        new(() => TelemetryMeter.Value.CreateHistogram<double>(
            "valio.signalr.operation.duration", "s", "Duration of completed SignalR operations"));

    /// <summary>Starts the span for an opted-in operation and preserves the sampling decision until completion.</summary>
    /// <param name="hub">The generated hub name.</param>
    /// <param name="member">The generated member name, when the operation applies to a member.</param>
    /// <param name="stage">The stable SignalR stage.</param>
    /// <param name="state">Receives the activity or the marker for a start that produced no span.</param>
    static partial void BeginTelemetry(string hub, string? member, ValioSignalRStage stage, ref object? state)
    {
        state = (object?)StartTelemetryActivity(hub, member, ValioSignalRDiagnostic.ToWireValue(stage)) ?? NoTelemetryActivity;
    }

    /// <summary>Completes the span and records a single counter and duration measurement.</summary>
    /// <param name="diagnostic">The validated diagnostic for the completion or notification.</param>
    /// <param name="state">The state from the start, or null for a standalone notification.</param>
    static partial void EndTelemetry(ValioSignalRDiagnostic diagnostic, object? state)
    {
        var activity = state is null
            ? StartTelemetryActivity(diagnostic.Hub, diagnostic.Member, diagnostic.Stage)
            : state as global::System.Diagnostics.Activity;
        if (activity is not null)
        {
            var current = global::System.Diagnostics.Activity.Current;
            var restore = ReferenceEquals(current, activity) ? activity.Parent : current;
            try
            {
                activity.SetTag("valio.signalr.code", diagnostic.Code);
                activity.SetTag("valio.signalr.outcome", diagnostic.Outcome);
                activity.SetTag("valio.signalr.attempt", diagnostic.Attempt);
                if (diagnostic.Status is { } status)
                    activity.SetTag("http.response.status_code", (int)status);
                if (diagnostic.OutcomeKind == ValioSignalROutcome.Failed)
                {
                    activity.SetTag("error.type", diagnostic.Code);
                    activity.SetStatus(global::System.Diagnostics.ActivityStatusCode.Error);
                }
                else if (diagnostic.OutcomeKind == ValioSignalROutcome.Succeeded)
                    activity.SetStatus(global::System.Diagnostics.ActivityStatusCode.Ok);
            }
            finally
            {
                StopTelemetryActivity(activity, restore);
            }
        }

        var tags = new global::System.Diagnostics.TagList
        {
            { "valio.signalr.hub", diagnostic.Hub },
            { "valio.signalr.stage", diagnostic.Stage },
            { "valio.signalr.code", diagnostic.Code }
        };
        var previous = global::System.Diagnostics.Activity.Current;
        try
        {
            TelemetryOperations.Value.Add(1, tags);
        }
        catch (global::System.Exception)
        {
            // A counter listener must not prevent the duration measurement.
        }
        finally
        {
            RestoreTelemetryActivity(previous);
        }

        try
        {
            TelemetryDuration.Value.Record(diagnostic.Duration.TotalSeconds, tags);
        }
        catch (global::System.Exception)
        {
            // A metric listener must not affect the completed operation.
        }
        finally
        {
            RestoreTelemetryActivity(previous);
        }
    }

    /// <summary>Creates a sampled span and starts it while retaining access to it if notification fails.</summary>
    /// <param name="hub">The generated hub name.</param>
    /// <param name="member">The generated member name, if present.</param>
    /// <param name="stage">The stable SignalR stage.</param>
    /// <returns>The started span, or null when sampling or instrumentation produces no span.</returns>
    private static global::System.Diagnostics.Activity? StartTelemetryActivity(string hub, string? member, string stage)
    {
        var previous = global::System.Diagnostics.Activity.Current;
        global::System.Diagnostics.Activity? activity = null;
        try
        {
            var source = TelemetryActivitySource.Value;
            if (!source.HasListeners())
                return null;

            var tags = new global::System.Diagnostics.ActivityTagsCollection
            {
                { "valio.signalr.hub", hub },
                { "valio.signalr.stage", stage }
            };
            if (member is not null)
                tags.Add("valio.signalr.member", member);

            activity = source.CreateActivity($"valio.signalr.{stage}", global::System.Diagnostics.ActivityKind.Internal,
                default(global::System.Diagnostics.ActivityContext), tags);
            return activity?.Start();
        }
        catch (global::System.Exception)
        {
            StopTelemetryActivity(activity, previous);
            return null;
        }
    }

    /// <summary>Stops a span and restores the ambient activity even if stop notification throws.</summary>
    /// <param name="activity">The span to stop, if one was created.</param>
    /// <param name="restore">The activity to leave current after cleanup.</param>
    private static void StopTelemetryActivity(global::System.Diagnostics.Activity? activity, global::System.Diagnostics.Activity? restore)
    {
        try
        {
            activity?.Dispose();
        }
        catch (global::System.Exception)
        {
            // Activity listeners are independent from the generated operation.
        }
        finally
        {
            RestoreTelemetryActivity(restore);
        }
    }

    /// <summary>Restores the ambient tracing context without propagating failures from change listeners.</summary>
    /// <param name="activity">The activity that should be current.</param>
    private static void RestoreTelemetryActivity(global::System.Diagnostics.Activity? activity)
    {
        if (ReferenceEquals(global::System.Diagnostics.Activity.Current, activity))
            return;

        try
        {
            global::System.Diagnostics.Activity.Current = activity;
        }
        catch (global::System.Exception)
        {
            // Activity.Current updates its value before notifying change listeners.
        }
    }
}
