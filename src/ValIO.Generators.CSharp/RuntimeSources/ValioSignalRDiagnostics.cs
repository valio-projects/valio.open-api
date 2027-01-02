#nullable enable

/// <summary>Identifies the SignalR operation boundary at which an observation was made.</summary>
public enum ValioSignalRStage
{
    /// <summary>Observing a connection lifecycle operation or transition.</summary>
    Connection,
    /// <summary>Calling or handling a hub method.</summary>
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
    /// <summary>The client requested a start or the server entered its connected callback.</summary>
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
    /// <summary>The connection closed with a native error.</summary>
    ConnectionLost,
    /// <summary>The native client entered its automatic reconnect loop.</summary>
    Reconnecting,
    /// <summary>The native client completed its reconnect loop.</summary>
    Reconnected,
    /// <summary>The client or server began an invocation.</summary>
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
    DisposeFailed,
    /// <summary>The server entered its disconnected callback.</summary>
    Disconnecting,
    /// <summary>The server handled a normal disconnection.</summary>
    Disconnected,
    /// <summary>The server's disconnected callback failed.</summary>
    DisconnectFailed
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
        int attempt, global::System.TimeSpan duration, global::System.Net.HttpStatusCode? status = null)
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
    /// <value>The declared wire name, or null for a lifecycle event or a method outside the contract.</value>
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
    /// <value>A one-based client connection attempt, or one for server callbacks and member operations.</value>
    public int Attempt { get; }

    /// <summary>Gets the elapsed operation time.</summary>
    /// <value>The measured interval, or zero for a start or standalone notification.</value>
    public global::System.TimeSpan Duration { get; }

    /// <summary>Gets elapsed time in the unit used by diagnostic callbacks across languages.</summary>
    /// <value>Elapsed milliseconds including fractional milliseconds.</value>
    public double DurationMs => Duration.TotalMilliseconds;

    /// <summary>Returns the stable stage used by the observer, spans and metric dimensions.</summary>
    /// <param name="stage">The typed SignalR boundary.</param>
    /// <returns>The language-independent stage name.</returns>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The stage has no declared wire name.</exception>
    public static string ToWireValue(ValioSignalRStage stage) => stage switch
    {
        ValioSignalRStage.Connection => "connection",
        ValioSignalRStage.Invocation => "invocation",
        ValioSignalRStage.Subscription => "subscription",
        ValioSignalRStage.Event => "event",
        ValioSignalRStage.Unsubscription => "unsubscription",
        ValioSignalRStage.Dispose => "dispose",
        _ => throw new global::System.ArgumentOutOfRangeException(nameof(stage))
    };

    /// <summary>Returns the stable name of a milestone or failure category.</summary>
    /// <param name="code">The typed SignalR milestone or failure.</param>
    /// <returns>The language-independent code.</returns>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The code has no declared wire name.</exception>
    public static string ToWireValue(ValioSignalRCode code) => Describe(code).Name;

    /// <summary>Returns the stable outcome name shared by all SignalR stages.</summary>
    /// <param name="outcome">The typed operation outcome.</param>
    /// <returns>The language-independent outcome.</returns>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The outcome has no declared wire name.</exception>
    public static string ToWireValue(ValioSignalROutcome outcome) => outcome switch
    {
        ValioSignalROutcome.Started => "started",
        ValioSignalROutcome.Succeeded => "succeeded",
        ValioSignalROutcome.Failed => "failed",
        ValioSignalROutcome.Cancelled => "cancelled",
        ValioSignalROutcome.Observed => "observed",
        _ => throw new global::System.ArgumentOutOfRangeException(nameof(outcome))
    };

    /// <summary>Assigns each code its wire name and outcome together so telemetry and callbacks cannot disagree.</summary>
    /// <param name="code">The milestone or failure identified by the adapter.</param>
    /// <returns>The stable name and associated outcome.</returns>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The code is outside the declared set.</exception>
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
        ValioSignalRCode.Disconnecting => ("disconnecting", ValioSignalROutcome.Started),
        ValioSignalRCode.Disconnected => ("disconnected", ValioSignalROutcome.Succeeded),
        ValioSignalRCode.DisconnectFailed => ("disconnect_failed", ValioSignalROutcome.Failed),
        _ => throw new global::System.ArgumentOutOfRangeException(nameof(code))
    };
}
