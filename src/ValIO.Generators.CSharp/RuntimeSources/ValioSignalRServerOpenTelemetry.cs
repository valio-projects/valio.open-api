#nullable enable

/// <summary>Shares the server instruments across every generated hub in this SDK.</summary>
internal sealed partial class ValioSignalRServerDiagnostics
{
    /// <summary>Names the server meter and the fallback source for hosts without an ambient activity.</summary>
    private const string SourceName = "ValIO.SignalR.Server";

    /// <summary>Creates fallback activities only when an application listener requests them.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.ActivitySource> Source = new(() => new(SourceName));

    /// <summary>Provides a single meter independent of the number of registered hub types.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.Metrics.Meter> ServerMeter = new(() => new(SourceName));

    /// <summary>Counts terminal server observations, including failures and cancellations.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.Metrics.Counter<long>> Operations =
        new(() => ServerMeter.Value.CreateCounter<long>(
            "valio.signalr.server.operations", "{operation}", "Completed SignalR server callbacks"));

    /// <summary>Measures the elapsed time of the observed server pipeline in seconds.</summary>
    private static readonly global::System.Lazy<global::System.Diagnostics.Metrics.Histogram<double>> Duration =
        new(() => ServerMeter.Value.CreateHistogram<double>(
            "valio.signalr.server.operation.duration", "s", "Duration of SignalR server callbacks"));

    /// <summary>Uses the host's current activity if present and otherwise starts a sampled server activity.</summary>
    /// <param name="hubName">The declared hub name.</param>
    /// <param name="member">The declared hub method, when available.</param>
    /// <param name="stage">The lifecycle or invocation boundary.</param>
    /// <param name="parent">The ambient activity owned by the host.</param>
    /// <param name="owned">Receives the generated fallback activity, if sampled.</param>
    static partial void BeginTelemetry(string hubName, string? member, ValioSignalRStage stage,
        global::System.Diagnostics.Activity? parent, ref global::System.Diagnostics.Activity? owned)
    {
        if (parent is not null) return;
        try
        {
            var source = Source.Value;
            if (!source.HasListeners()) return;
            var stageName = ValioSignalRDiagnostic.ToWireValue(stage);
            var tags = ContractTags(hubName, member, stageName);
            owned = source.CreateActivity("valio.signalr.server." + stageName, global::System.Diagnostics.ActivityKind.Server,
                default(global::System.Diagnostics.ActivityContext), tags);
            owned?.Start();
        }
        catch (global::System.Exception)
        {
            FinishActivity(owned, parent);
            owned = null;
        }
    }

    /// <summary>Publishes one terminal trace observation and independently attempts both measurements.</summary>
    /// <param name="diagnostic">The safe operation metadata.</param>
    /// <param name="parent">The host activity, left running with its original status.</param>
    /// <param name="owned">The sampled fallback activity that this filter owns.</param>
    static partial void EndTelemetry(ValioSignalRDiagnostic diagnostic, global::System.Diagnostics.Activity? parent, global::System.Diagnostics.Activity? owned)
    {
        try
        {
            if (parent is { IsAllDataRequested: true })
            {
                var tags = ContractTags(diagnostic.Hub, diagnostic.Member, diagnostic.Stage);
                tags.Add("valio.signalr.code", diagnostic.Code);
                tags.Add("valio.signalr.outcome", diagnostic.Outcome);
                tags.Add("valio.signalr.duration_ms", diagnostic.DurationMs);
                parent.AddEvent(new global::System.Diagnostics.ActivityEvent("valio.signalr.server." + diagnostic.Stage, tags: tags));
            }
            else if (owned is not null)
            {
                owned.SetTag("valio.signalr.code", diagnostic.Code);
                owned.SetTag("valio.signalr.outcome", diagnostic.Outcome);
                if (diagnostic.OutcomeKind == ValioSignalROutcome.Failed)
                {
                    owned.SetTag("error.type", diagnostic.Code);
                    owned.SetStatus(global::System.Diagnostics.ActivityStatusCode.Error);
                }
                else if (diagnostic.OutcomeKind == ValioSignalROutcome.Succeeded)
                    owned.SetStatus(global::System.Diagnostics.ActivityStatusCode.Ok);
            }
        }
        catch (global::System.Exception) { /* A tracing listener cannot replace the hub outcome. */ }
        finally { FinishActivity(owned, parent); }

        var dimensions = new global::System.Diagnostics.TagList
        {
            { "valio.signalr.hub", diagnostic.Hub },
            { "valio.signalr.stage", diagnostic.Stage },
            { "valio.signalr.code", diagnostic.Code }
        };
        try { Operations.Value.Add(1, dimensions); }
        catch (global::System.Exception) { /* A counter listener cannot prevent duration recording. */ }
        finally { RestoreActivity(parent); }
        try { Duration.Value.Record(diagnostic.Duration.TotalSeconds, dimensions); }
        catch (global::System.Exception) { /* A histogram listener cannot change the invocation result. */ }
        finally { RestoreActivity(parent); }
    }

    /// <summary>Creates trace dimensions entirely from the generated contract.</summary>
    /// <param name="hub">The generated hub name.</param>
    /// <param name="member">The canonical declared method name, if present.</param>
    /// <param name="stage">The shared wire spelling of the stage.</param>
    /// <returns>Trace dimensions excluding caller and connection state.</returns>
    private static global::System.Diagnostics.ActivityTagsCollection ContractTags(string hub, string? member, string stage)
    {
        var tags = new global::System.Diagnostics.ActivityTagsCollection
        {
            { "valio.signalr.hub", hub },
            { "valio.signalr.stage", stage }
        };
        if (member is not null)
            tags.Add("valio.signalr.member", member);
        return tags;
    }

    /// <summary>Stops only the filter's activity and restores the host context after any listener failure.</summary>
    /// <param name="owned">The sampled fallback activity, if present.</param>
    /// <param name="parent">The activity visible before the filter ran.</param>
    private static void FinishActivity(global::System.Diagnostics.Activity? owned, global::System.Diagnostics.Activity? parent)
    {
        try { owned?.Dispose(); }
        catch (global::System.Exception) { /* The application owns the listener. */ }
        finally { RestoreActivity(parent); }
    }
}
