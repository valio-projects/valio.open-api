#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;

/// <summary>Identifies the HTTP boundary that produced an observation or failure.</summary>
public enum ValioCallPhase
{
    /// <summary>Checking caller-provided values against the operation contract.</summary>
    RequestValidation,
    /// <summary>Formatting the request path, parameters, headers or content.</summary>
    RequestSerialization,
    /// <summary>Dispatching the request, including cancellation and timeouts.</summary>
    Transport,
    /// <summary>Receiving headers or reading the response body.</summary>
    ResponseReceive,
    /// <summary>Receiving a non-success HTTP status.</summary>
    Http,
    /// <summary>Decoding a JSON representation.</summary>
    ResponseJson,
    /// <summary>Checking the declared response schema or headers.</summary>
    ResponseValidation,
    /// <summary>Processing a response outside the transport or schema checks.</summary>
    ResponseProcessing
}

/// <summary>Contains only static operation data, validated identifiers, status and retry timing.</summary>
/// <param name="OperationId">The original OpenAPI operation identifier.</param>
/// <param name="Method">The HTTP verb from the operation contract.</param>
/// <param name="Path">The path template with unsubstituted parameters and no query or fragment.</param>
/// <param name="Phase">The typed HTTP boundary that produced this event.</param>
/// <param name="Code">The machine-readable event or failure code.</param>
/// <param name="Status">The HTTP status when available.</param>
/// <param name="RequestId">A nonempty request UUID when available.</param>
/// <param name="ResponseId">A nonempty response UUID when available.</param>
/// <param name="TraceId">A nonzero W3C trace identifier when available.</param>
/// <param name="RetryAfterSeconds">The validated Retry-After delay in whole seconds.</param>
public sealed record ValioCallDiagnostic(string OperationId, string Method, string Path, ValioCallPhase Phase,
    string Code, int? Status = null, string? RequestId = null, string? ResponseId = null, string? TraceId = null,
    long? RetryAfterSeconds = null)
{
    /// <summary>Exposes the shared transport stage name used by other generated clients.</summary>
    /// <value>The stable wire spelling of the typed phase.</value>
    public string Stage => Phase switch
    {
        ValioCallPhase.RequestValidation => "request-validation",
        ValioCallPhase.RequestSerialization => "request-serialization",
        ValioCallPhase.Transport => "transport",
        ValioCallPhase.ResponseReceive => "response-receive",
        ValioCallPhase.Http => "http",
        ValioCallPhase.ResponseJson => "response-json",
        ValioCallPhase.ResponseValidation => "response-validation",
        _ => "response-processing"
    };
}

/// <summary>Preserves the original failure for local inspection. Only the diagnostic is intended for telemetry.</summary>
public sealed class ValioCallException : Exception
{
    /// <summary>Wraps the native failure without formatting any of its potentially sensitive properties.</summary>
    /// <param name="diagnostic">The immutable failure observation.</param>
    /// <param name="cause">The original client, HTTP or contract exception.</param>
    internal ValioCallException(ValioCallDiagnostic diagnostic, Exception cause)
        : base(diagnostic.OperationId + " failed: " + diagnostic.Code, cause) => Diagnostic = diagnostic;

    /// <summary>Gets the same safe metadata delivered to the observer.</summary>
    /// <value>The failure observation for this call.</value>
    public ValioCallDiagnostic Diagnostic { get; }

    /// <summary>Omits the inner exception, which may contain a private URL or payload.</summary>
    /// <returns>The operation identifier and the machine-readable reason.</returns>
    public override string ToString() => Message;
}

/// <summary>Preserves task cancellation and the native cancellation token alongside the safe diagnostic.</summary>
public sealed class ValioCallCanceledException : OperationCanceledException
{
    /// <summary>Wraps cancellation without changing the task to a faulted state.</summary>
    /// <param name="diagnostic">The immutable cancellation or timeout observation.</param>
    /// <param name="cause">The original cancellation, including its token.</param>
    internal ValioCallCanceledException(ValioCallDiagnostic diagnostic, OperationCanceledException cause)
        : base(diagnostic.OperationId + " failed: " + diagnostic.Code, cause, cause.CancellationToken) => Diagnostic = diagnostic;

    /// <summary>Gets the same safe metadata delivered to the observer.</summary>
    /// <value>The cancellation or timeout observation for this call.</value>
    public ValioCallDiagnostic Diagnostic { get; }

    /// <summary>Omits the potentially sensitive native cancellation message.</summary>
    /// <returns>The operation identifier and the machine-readable reason.</returns>
    public override string ToString() => Message;
}

/// <summary>Tracks a single invocation without retaining the request, response, headers or payload.</summary>
internal sealed class ValioCall
{
    /// <summary>The observer selected by the generated client.</summary>
    private readonly Action<ValioCallDiagnostic>? _observer;

    /// <summary>Safe values observed so far, replaced with immutable copies as the call progresses.</summary>
    private ValioCallDiagnostic _context;

    /// <summary>The current failure boundary, separate from already published events.</summary>
    private ValioCallPhase _phase = ValioCallPhase.RequestValidation;

    /// <summary>Whether the HTTP content serializes JSON lazily during dispatch.</summary>
    private bool _deferredJson;

    /// <summary>Retains the HTTP observation for ordinary clients that subsequently throw an API exception.</summary>
    private ValioCallDiagnostic? _httpError;

    /// <summary>Starts observation before the generated cancellation and request guards.</summary>
    /// <param name="operationId">The original OpenAPI operation identifier.</param>
    /// <param name="method">The static HTTP verb.</param>
    /// <param name="path">The static path template.</param>
    /// <param name="observer">Optional consumer of safe metadata.</param>
    internal ValioCall(string operationId, string method, string path, Action<ValioCallDiagnostic>? observer)
    {
        _context = new ValioCallDiagnostic(operationId, method, path, _phase, "request_validation_failed");
        _observer = observer;
    }

    /// <summary>Marks the start of request formatting after all generated input checks have passed.</summary>
    internal void Serializing() => _phase = ValioCallPhase.RequestSerialization;

    /// <summary>Captures only allowlisted request identifiers before the actual HTTP dispatch.</summary>
    /// <param name="client">The HTTP client supplying any default headers.</param>
    /// <param name="request">The fully configured request, still owned by the generated client.</param>
    internal void Sending(HttpClient client, HttpRequestMessage request)
    {
        _phase = ValioCallPhase.Transport;
        _deferredJson = request.Content is JsonContent;
        _context = _context with
        {
            RequestId = Uuid(Header(request.Headers, "X-Request-Id", client.DefaultRequestHeaders)),
            TraceId = Trace(request.Headers, client.DefaultRequestHeaders)
        };
        Report(_phase, "request_sent");
    }

    /// <summary>Observes the response before any generated header validation can dispose it.</summary>
    /// <param name="response">The original response, including streamed and non-success responses.</param>
    /// <returns>The same response with ownership unchanged.</returns>
    internal HttpResponseMessage Received(HttpResponseMessage response)
    {
        ReceiveHeaders(response);
        return response;
    }

    /// <summary>Captures header metadata before generated response checks or explicit content reads.</summary>
    /// <param name="response">The native response received by the operation or metadata reader.</param>
    internal void ReceiveHeaders(HttpResponseMessage response)
    {
        _phase = ValioCallPhase.ResponseReceive;
        var headers = response.Headers;
        var status = (int)response.StatusCode;
        var sent = response.RequestMessage?.Headers;
        _context = _context with
        {
            Status = status is >= 100 and <= 599 ? status : null,
            RequestId = Uuid(Header(headers, "X-Request-Id")) ??
                (sent is null ? null : Uuid(Header(sent, "X-Request-Id"))) ?? _context.RequestId,
            ResponseId = Uuid(Header(headers, "X-Response-Id")),
            TraceId = Trace(headers) ?? (sent is null ? null : Trace(sent)) ?? _context.TraceId,
            RetryAfterSeconds = RetryDelay(headers)
        };
        if (_context.Status is null)
        {
            _httpError = Report(_phase, "response_receive_failed");
            return;
        }
        Report(_phase, "response_received");
        if (!response.IsSuccessStatusCode)
            _httpError = Report(ValioCallPhase.Http, "http_error");
    }

    /// <summary>Marks processing after the native response content has been read.</summary>
    internal void Processing() => _phase = ValioCallPhase.ResponseProcessing;

    /// <summary>Marks conversion from the declared JSON representation.</summary>
    internal void Decoding() => _phase = ValioCallPhase.ResponseJson;

    /// <summary>Marks the checks for required content and declared response members.</summary>
    internal void Validating() => _phase = ValioCallPhase.ResponseValidation;

    /// <summary>Distinguishes malformed JSON from valid JSON rejected by a typed converter only after a failed read.</summary>
    /// <param name="content">The operation's existing decoded text, used transiently for syntax checking.</param>
    internal void RejectedJson(string content)
    {
        try
        {
            using var syntax = global::System.Text.Json.JsonDocument.Parse(content);
            Validating();
        }
        catch (JsonException)
        {
            Decoding();
        }
    }

    /// <summary>Reports a metadata decode failure while preserving a response with an unconfirmed body.</summary>
    /// <param name="validSyntax">Whether the rejected representation was syntactically valid.</param>
    internal void RejectedMetadata(bool validSyntax)
    {
        if (validSyntax)
            Report(ValioCallPhase.ResponseValidation, "response_validation_failed");
        else
            Report(ValioCallPhase.ResponseJson, "invalid_json");
    }

    /// <summary>Classifies the detailed validator's first rule without retaining its fields or scalar values.</summary>
    /// <param name="cause">The original structured validation exception.</param>
    /// <param name="status">Zero for input checks or the observed HTTP status.</param>
    /// <param name="rule">The first validator rule code.</param>
    /// <returns>A failure preserving the validator's complete set of issues as its native cause.</returns>
    internal ValioCallException ValidationFailure(Exception cause, int status, string rule)
    {
        var diagnostic = status == 0 ? Report(ValioCallPhase.RequestValidation, "request_validation_failed")
            : rule == "INVALID_JSON" ? Report(ValioCallPhase.ResponseJson, "invalid_json")
            : Report(ValioCallPhase.ResponseValidation, "response_validation_failed");
        return new ValioCallException(diagnostic, cause);
    }

    /// <summary>Classifies one failure without copying exception text or repeating a reported HTTP status.</summary>
    /// <param name="cause">The original failure, retained solely as the inner exception.</param>
    /// <param name="cancellationToken">The caller's token, independent of the HTTP deadline.</param>
    /// <returns>A structured exception preserving the native task cancellation state.</returns>
    internal Exception Failure(Exception cause, CancellationToken cancellationToken)
    {
        if (_context.Status is null && cause is HttpRequestException { StatusCode: { } status } && (int)status is >= 100 and <= 599)
            _context = _context with { Status = (int)status };

        ValioCallDiagnostic diagnostic;
        if (cause is OperationCanceledException && cancellationToken.IsCancellationRequested)
            diagnostic = Report(ValioCallPhase.Transport, "cancelled");
        else if (cause is TimeoutException or { InnerException: TimeoutException } or HttpRequestException { InnerException: OperationCanceledException })
            diagnostic = Report(ValioCallPhase.Transport, "timeout");
        else if (cause is OperationCanceledException)
            diagnostic = Report(ValioCallPhase.Transport, "cancelled");
        else if (cause is ApiException && _httpError is not null)
            diagnostic = _httpError;
        else if (_phase == ValioCallPhase.Transport && _deferredJson &&
            cause is JsonException or NotSupportedException or ArgumentException or { InnerException: JsonException })
            diagnostic = Report(ValioCallPhase.RequestSerialization, "request_serialization_failed");
        else if (_phase == ValioCallPhase.Transport && _context.Status is < 200 or >= 300)
            diagnostic = Report(ValioCallPhase.Http, "http_error");
        else if (cause is HttpRequestException http && IsReceiveError(http.HttpRequestError) ||
            cause is HttpIOException io && IsReceiveError(io.HttpRequestError) ||
            _phase == ValioCallPhase.ResponseReceive && cause is IOException or HttpRequestException)
            diagnostic = Report(ValioCallPhase.ResponseReceive, "response_receive_failed");
        else
            diagnostic = _phase switch
            {
                ValioCallPhase.RequestValidation => Report(_phase, "request_validation_failed"),
                ValioCallPhase.RequestSerialization => Report(_phase, "request_serialization_failed"),
                ValioCallPhase.Transport => Report(_phase, "transport_failed"),
                ValioCallPhase.ResponseJson when cause is ApiException or JsonException => Report(_phase, "invalid_json"),
                ValioCallPhase.ResponseValidation => Report(_phase, "response_validation_failed"),
                _ => Report(ValioCallPhase.ResponseProcessing, "response_processing_failed")
            };

        return cause is OperationCanceledException canceled
            ? new ValioCallCanceledException(diagnostic, canceled)
            : new ValioCallException(diagnostic, cause);
    }

    /// <summary>Recognizes native response failures that can occur before HttpClient returns the buffered response.</summary>
    /// <param name="reason">The .NET HTTP failure category.</param>
    /// <returns>True when the failure occurred during response reception.</returns>
    private static bool IsReceiveError(HttpRequestError reason) => reason is HttpRequestError.ResponseEnded
        or HttpRequestError.InvalidResponse or HttpRequestError.ConfigurationLimitExceeded;

    /// <summary>Delivers an immutable snapshot while isolating the operation from observer failures.</summary>
    /// <param name="phase">The observed HTTP phase.</param>
    /// <param name="code">The stable event or failure code.</param>
    /// <returns>The exact snapshot sent to the observer.</returns>
    private ValioCallDiagnostic Report(ValioCallPhase phase, string code)
    {
        var diagnostic = _context with { Phase = phase, Code = code };
        try
        {
            _observer?.Invoke(diagnostic);
        }
        catch (Exception)
        {
            // An observer cannot change a response, retry a request or replace the original exception.
        }
        return diagnostic;
    }

    /// <summary>Reads a single named value without triggering header parsing or combining duplicate values.</summary>
    /// <param name="headers">The request or response headers.</param>
    /// <param name="name">The allowlisted header name.</param>
    /// <param name="defaults">Optional client defaults used only when the request omitted this header.</param>
    /// <returns>One raw value for immediate validation, or null when absent or ambiguous.</returns>
    private static string? Header(HttpHeaders headers, string name, HttpHeaders? defaults = null)
    {
        if (!headers.NonValidated.TryGetValues(name, out var values) &&
            (defaults is null || !defaults.NonValidated.TryGetValues(name, out values)))
            return null;
        return values.Count == 1 ? values.ToString() : null;
    }

    /// <summary>Rejects empty, noncanonical and zero correlation identifiers.</summary>
    /// <param name="value">One untrusted identifier.</param>
    /// <returns>A validated UUID in hyphenated form.</returns>
    private static string? Uuid(string? value) =>
        value is { Length: 36 } && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty &&
        string.Equals(id.ToString("D"), value, StringComparison.OrdinalIgnoreCase) ? value : null;

    /// <summary>Selects the trace identifier without retaining the span, flags or other headers.</summary>
    /// <param name="headers">The request or response headers.</param>
    /// <param name="defaults">Optional default request headers.</param>
    /// <returns>The nonzero trace identifier, if valid.</returns>
    private static string? Trace(HttpHeaders headers, HttpHeaders? defaults = null)
    {
        var trace = Header(headers, "X-Trace-Id", defaults);
        if (trace is null && Header(headers, "traceparent", defaults) is { Length: 55 } parent &&
            parent[2] == '-' && parent[35] == '-' && parent[52] == '-' &&
            IsHex(parent.AsSpan(0, 2)) && IsHex(parent.AsSpan(36, 16)) && IsHex(parent.AsSpan(53, 2)))
            trace = parent.Substring(3, 32);
        return trace is { Length: 32 } && trace != "00000000000000000000000000000000" && IsHex(trace) ? trace : null;
    }

    /// <summary>Checks only the ASCII hexadecimal alphabet accepted by trace headers.</summary>
    /// <param name="value">A fixed-length trace header component.</param>
    /// <returns>True when all characters are hexadecimal digits.</returns>
    private static bool IsHex(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
            if (!char.IsAsciiHexDigit(character))
                return false;
        return true;
    }

    /// <summary>Accepts a single delay in seconds or a canonical HTTP date, preferring the server clock.</summary>
    /// <param name="headers">The response headers.</param>
    /// <returns>A nonnegative integer safe to exchange with JavaScript, or null for unusable timing.</returns>
    private static long? RetryDelay(HttpHeaders headers)
    {
        var after = Header(headers, "Retry-After");
        if (after is { Length: > 0 } && !after.AsSpan().ContainsAnyExceptInRange('0', '9') &&
            long.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return seconds <= 9007199254740991L ? seconds : null;
        if (HttpDate(after) is not { } target)
            return null;
        var origin = HttpDate(Header(headers, "Date")) ?? DateTimeOffset.UtcNow;
        return Math.Max(0L, (long)Math.Ceiling((target - origin).TotalSeconds));
    }

    /// <summary>Accepts the canonical IMF-fixdate spelling, including the correct weekday.</summary>
    /// <param name="value">The untrusted HTTP date header.</param>
    /// <returns>The validated timestamp, or null for any other format.</returns>
    private static DateTimeOffset? HttpDate(string? value) =>
        value is { Length: 29 } && DateTimeOffset.TryParseExact(value, "R", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var date) && date.ToString("R", CultureInfo.InvariantCulture) == value ? date : null;
}
