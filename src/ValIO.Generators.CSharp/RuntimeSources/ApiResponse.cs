#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Captures the actual HTTP response and any payload verified against its declared wire contract.</summary>
/// <typeparam name="T">The primary body type declared for a successful response.</typeparam>
public sealed class ApiResponse<T>
{
    /// <summary>The decoded non-null payload for the observed status and media type.</summary>
    private readonly object? _body;

    /// <summary>Snapshots response metadata before the underlying response is disposed.</summary>
    /// <param name="response">The observed HTTP response.</param>
    /// <param name="body">The validated body or null when no body was decoded.</param>
    /// <param name="isBodyless">Whether the response confirms a declared bodyless outcome.</param>
    internal ApiResponse(HttpResponseMessage response, object? body = null, bool isBodyless = false)
    {
        _body = body;
        StatusCode = (int)response.StatusCode;
        ContentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        CacheControlNoStore = response.Headers.CacheControl?.NoStore == true;
        IsBodyless = isBodyless;
        var headers = response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
            .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key.ToLowerInvariant(),
                group => (IReadOnlyList<string>)Array.AsReadOnly(group.SelectMany(header => header.Value).ToArray()),
                StringComparer.OrdinalIgnoreCase);
        Headers = new ReadOnlyDictionary<string, IReadOnlyList<string>>(headers);
    }

    /// <summary>Gets the observed numeric status code, including non-success responses.</summary>
    /// <value>The actual HTTP status code.</value>
    public int StatusCode { get; }

    /// <summary>Gets the normalized media type of the observed response.</summary>
    /// <value>The lowercase type and subtype without parameters, or null if unavailable.</value>
    public string? ContentType { get; }

    /// <summary>Gets a case-insensitive snapshot of received response and content headers.</summary>
    /// <value>The observed names and their values, with no synthetic entries for missing headers.</value>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; }

    /// <summary>Gets whether the received Cache-Control header specifies no-store.</summary>
    /// <value>True when the HTTP header carries the parsed no-store directive.</value>
    public bool CacheControlNoStore { get; }

    /// <summary>Gets whether a declared empty response matches the actual transport.</summary>
    /// <value>False for an unknown, malformed, or unexpectedly empty typed response.</value>
    public bool IsBodyless { get; }

    /// <summary>Gets whether the response carried a confirmed primary body.</summary>
    /// <value>True when <see cref="Body"/> holds a decoded primary payload.</value>
    public bool HasBody => _body is T;

    /// <summary>Gets the decoded primary payload, also available for an error using the same schema.</summary>
    /// <value>The payload or the default value of <typeparamref name="T"/> when <see cref="HasBody"/> is false.</value>
    public T? Body => _body is T value ? value : default;

    /// <summary>Tries to obtain a body decoded from the declared status and media type.</summary>
    /// <typeparam name="TBody">The requested primary or alternate result model.</typeparam>
    /// <param name="body">The typed payload, when the result is true.</param>
    /// <returns>True when the result contains the requested payload type.</returns>
    public bool TryGetBody<TBody>([NotNullWhen(true)] out TBody? body)
    {
        if (_body is TBody value)
        {
            body = value;
            return true;
        }

        body = default;
        return false;
    }
}

/// <summary>Reports a transport failure after the server status and headers were received.</summary>
public sealed class ApiResponseBodyException : HttpRequestException
{
    /// <summary>Keeps the received metadata before the failed response is disposed.</summary>
    /// <param name="response">The native response whose body could not be read.</param>
    /// <param name="error">The transport exception or deadline failure while reading the body.</param>
    internal ApiResponseBodyException(HttpResponseMessage response, Exception error)
        : base("The received HTTP response body could not be read.", error, response.StatusCode)
    {
        Response = new ApiResponse<object>(response);
    }

    /// <summary>Gets the observed status, media type, and headers without a confirmed body.</summary>
    /// <value>The metadata of the failed response.</value>
    public ApiResponse<object> Response { get; }
}

/// <summary>Describes a status and one response representation emitted from OpenAPI.</summary>
internal sealed class ApiResponseContract
{
    /// <summary>Initializes one response status and media alternative.</summary>
    /// <param name="status">An exact code or a negative status family.</param>
    /// <param name="mediaType">The declared media type, or null for no body.</param>
    /// <param name="bodyType">The CLR type that can be decoded, or null when no type is available.</param>
    /// <param name="decoder">The optional operation-specific validator for a bounded body.</param>
    internal ApiResponseContract(int status, string? mediaType, Type? bodyType,
        Func<int, ReadOnlyMemory<byte>?, object?>? decoder = null)
    {
        Status = status;
        MediaType = mediaType;
        BodyType = bodyType;
        Decoder = decoder;
    }

    /// <summary>Gets the response status selector.</summary>
    /// <value>The numeric status or the negated leading digit of a status range.</value>
    internal int Status { get; }

    /// <summary>Gets the declared media type.</summary>
    /// <value>The type and subtype, or null for a bodyless response.</value>
    internal string? MediaType { get; }

    /// <summary>Gets the CLR payload type associated with the representation.</summary>
    /// <value>The known CLR payload type, or null for no schema or unsupported content.</value>
    internal Type? BodyType { get; }

    /// <summary>Validates the selected representation when detailed diagnostics are enabled.</summary>
    /// <value>The decoder receives null for a response above the configured byte limit.</value>
    internal Func<int, ReadOnlyMemory<byte>?, object?>? Decoder { get; }
}

/// <summary>Sends the request once and reads only the body selected by its observed status and media type.</summary>
internal static class ApiResponseReader
{
    /// <summary>Applies one HTTP timeout to headers and to bounded body reading.</summary>
    /// <typeparam name="T">The primary operation result type.</typeparam>
    /// <param name="http">The caller-configured HTTP client.</param>
    /// <param name="request">The request owned by the generated operation.</param>
    /// <param name="maxBodyBytes">The maximum decodable body size.</param>
    /// <param name="cancellationToken">The original request cancellation token.</param>
    /// <param name="contracts">The operation's exact and range response declarations.</param>
    /// <returns>The observed response metadata and any confirmed body.</returns>
    /// <exception cref="HttpRequestException">The transport failed or its timeout expired.</exception>
    /// <exception cref="ApiResponseBodyException">The body transport failed after the response headers arrived.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the request.</exception>
    internal static Task<ApiResponse<T>> SendAsync<T>(HttpClient http, HttpRequestMessage request, int maxBodyBytes,
        CancellationToken cancellationToken, params ApiResponseContract[] contracts) =>
        SendAsync<T>(http, request, maxBodyBytes, cancellationToken, null, null, contracts);

    /// <summary>Exposes headers before a bounded read and reports rejected JSON without changing metadata results.</summary>
    /// <typeparam name="T">The primary operation result type.</typeparam>
    /// <param name="http">The caller-configured HTTP client.</param>
    /// <param name="request">The request owned by the generated operation.</param>
    /// <param name="maxBodyBytes">The maximum decodable body size.</param>
    /// <param name="cancellationToken">The original request cancellation token.</param>
    /// <param name="received">Optional hook invoked once when headers become available.</param>
    /// <param name="rejected">Optional hook receiving the syntax check for a rejected representation.</param>
    /// <param name="contracts">The operation's exact and range response declarations.</param>
    /// <returns>The observed response metadata and any confirmed body.</returns>
    /// <exception cref="HttpRequestException">The transport failed or its timeout expired.</exception>
    /// <exception cref="ApiResponseBodyException">The body transport failed after the response headers arrived.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the request.</exception>
    internal static async Task<ApiResponse<T>> SendAsync<T>(HttpClient http, HttpRequestMessage request, int maxBodyBytes,
        CancellationToken cancellationToken, Action<HttpResponseMessage>? received, Action<bool>? rejected,
        params ApiResponseContract[] contracts)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            received?.Invoke(response);
            try
            {
                return await ReadAsync<T>(response, request.Method, maxBodyBytes, deadline.Token, contracts, rejected).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new ApiResponseBodyException(response, error);
            }
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The HTTP response deadline expired.", error);
        }
    }

    /// <summary>Reads the exact declared response without treating an unknown status or media type as evidence.</summary>
    /// <typeparam name="T">The primary operation result type.</typeparam>
    /// <param name="response">The native response that owns the received content.</param>
    /// <param name="method">The emitted HTTP method, including HEAD with no body.</param>
    /// <param name="maxBodyBytes">The maximum decodable body size.</param>
    /// <param name="cancellationToken">The combined request deadline.</param>
    /// <param name="contracts">The operation's exact and range response declarations.</param>
    /// <param name="rejected">Optional hook receiving the syntax check for a rejected representation.</param>
    /// <returns>The metadata and the payload confirmed by the operation contract.</returns>
    /// <exception cref="IOException">The response stream failed while reading.</exception>
    /// <exception cref="HttpRequestException">The HTTP content reader failed.</exception>
    /// <exception cref="OperationCanceledException">The response body reading was canceled.</exception>
    private static async Task<ApiResponse<T>> ReadAsync<T>(HttpResponseMessage response, HttpMethod method, int maxBodyBytes,
        CancellationToken cancellationToken, IReadOnlyList<ApiResponseContract> contracts, Action<bool>? rejected)
    {
        var status = (int)response.StatusCode;
        var selector = contracts.Any(contract => contract.Status == status) ? status : -(status / 100);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        foreach (var contract in contracts)
        {
            if (contract.Status != selector)
                continue;

            // A typed family cannot grant a body to a status or method that forbids one.
            if (method == HttpMethod.Head || status is 204 or 205 or 304)
                return new ApiResponse<T>(response, isBodyless: true);

            if (contract.MediaType is null)
            {
                var empty = await HasEmptyBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
                return new ApiResponse<T>(response, isBodyless: empty);
            }

            if (contract.BodyType is not null && string.Equals(contract.MediaType, mediaType, StringComparison.OrdinalIgnoreCase))
            {
                var body = await ReadBodyAsync(response.Content, status, contract, maxBodyBytes, cancellationToken, rejected).ConfigureAwait(false);
                return new ApiResponse<T>(response, body);
            }
        }

        return new ApiResponse<T>(response);
    }

    /// <summary>Checks an explicitly bodyless response without buffering an unexpected payload.</summary>
    /// <param name="content">The received HTTP content.</param>
    /// <param name="cancellationToken">The combined request deadline.</param>
    /// <returns>True when the content stream ends before yielding a byte.</returns>
    private static async Task<bool> HasEmptyBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > 0)
            return false;

        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await stream.ReadAsync(new byte[1].AsMemory(), cancellationToken).ConfigureAwait(false) == 0;
    }

    /// <summary>Bounds the received bytes before decoding JSON, a text scalar or an octet stream.</summary>
    /// <param name="content">The HTTP content when its declared media type matched.</param>
    /// <param name="status">The HTTP status received from the server.</param>
    /// <param name="contract">The selected JSON representation and optional validator.</param>
    /// <param name="maxBodyBytes">The maximum accepted size in bytes.</param>
    /// <param name="cancellationToken">The combined request deadline.</param>
    /// <param name="rejected">Optional hook receiving the syntax check without access to the payload or parser error.</param>
    /// <returns>The typed result, or null for missing, malformed, or oversized content.</returns>
    /// <exception cref="IOException">The response stream failed while reading.</exception>
    /// <exception cref="HttpRequestException">The HTTP content reader failed.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the body read.</exception>
    private static async Task<object?> ReadBodyAsync(HttpContent content, int status, ApiResponseContract contract, int maxBodyBytes,
        CancellationToken cancellationToken, Action<bool>? rejected)
    {
        if (content.Headers.ContentLength > maxBodyBytes)
            return contract.Decoder?.Invoke(status, null);

        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(maxBodyBytes + 1);
        var count = 0;
        try
        {
            count = await stream.ReadAtLeastAsync(buffer.AsMemory(0, maxBodyBytes + 1), maxBodyBytes + 1,
                throwOnEndOfStream: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (count > maxBodyBytes)
                return contract.Decoder?.Invoke(status, null);
            if (contract.MediaType == "text/plain")
            {
                using var bounded = new ByteArrayContent(buffer, 0, count);
                bounded.Headers.ContentType = content.Headers.ContentType;
                var text = await bounded.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var scalar = HttpWireValueFormatter.TextScalar(text, contract.BodyType!);
                return contract.Decoder is { } verify
                    ? verify(status, Encoding.UTF8.GetBytes(scalar))
                    : JsonSerializer.Deserialize(scalar, contract.BodyType!, JsonSerializerOptions.Default);
            }
            if (contract.Decoder is { } decode)
                return decode(status, buffer.AsMemory(0, count));
            if (contract.MediaType == "application/octet-stream")
                return buffer.AsSpan(0, count).ToArray();
            if (count == 0)
                return null;

            return JsonSerializer.Deserialize(buffer.AsSpan(0, count), contract.BodyType!, JsonSerializerOptions.Default);
        }
        catch (JsonException)
        {
            rejected?.Invoke(contract.MediaType == "text/plain" || HasValidSyntax(buffer.AsMemory(0, count)));
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>Disambiguates a typed conversion error only when diagnostics observe a failed JSON read.</summary>
    /// <param name="bytes">The bounded input while the pooled buffer is still owned by the reader.</param>
    /// <returns>True when the wire JSON is valid but incompatible with its target type.</returns>
    private static bool HasValidSyntax(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var syntax = global::System.Text.Json.JsonDocument.Parse(bytes);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
