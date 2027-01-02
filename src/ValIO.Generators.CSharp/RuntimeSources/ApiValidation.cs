#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;

/// <summary>Opts a client into retaining selected numeric and boolean values for local inspection.</summary>
public sealed class ApiValidationOptions
{
    /// <summary>Exact paths copied from the caller to prevent changes during concurrent calls.</summary>
    private readonly HashSet<string> _paths;

    /// <summary>Allows scalar inspection only at the given wire paths.</summary>
    /// <param name="valuePaths">Case-sensitive full paths with no wildcards.</param>
    public ApiValidationOptions(params string[] valuePaths) => _paths = new(valuePaths, StringComparer.Ordinal);

    /// <summary>Checks an already filtered path against the caller's explicit selection.</summary>
    /// <param name="path">An absolute, nonsensitive path.</param>
    /// <returns>True when the path was selected by this client.</returns>
    internal bool Includes(string path) => _paths.Contains(path);
}

/// <summary>Describes a single schema violation without keeping the original payload, URI or exception.</summary>
public sealed class ApiValidationIssue
{
    /// <summary>Optional local scalar excluded from public property serialization and formatting.</summary>
    private readonly object? _value;

    /// <summary>Snapshots one safe diagnostic before the request or JSON document is released.</summary>
    /// <param name="operation">The declared operation identifier.</param>
    /// <param name="statusCode">Zero before dispatch or the observed HTTP status.</param>
    /// <param name="path">The absolute location built from schema names and array offsets.</param>
    /// <param name="code">The machine-readable reason.</param>
    /// <param name="expected">The declared type or wire shape.</param>
    /// <param name="actual">The observed type or absence.</param>
    /// <param name="limit">The numeric constraint, if applicable.</param>
    /// <param name="length">The safe string length, when available.</param>
    /// <param name="value">An explicitly selected and filtered scalar.</param>
    internal ApiValidationIssue(string operation, int statusCode, string path, string code, string expected,
        string actual, decimal? limit, int? length, object? value)
    {
        Operation = operation;
        StatusCode = statusCode;
        Path = path;
        Code = code;
        Expected = expected;
        Actual = actual;
        Limit = limit;
        Length = length;
        _value = value;
    }

    /// <summary>Identifies the operation without including its URL.</summary>
    /// <value>The original operation identifier.</value>
    public string Operation { get; }

    /// <summary>Identifies the direction of validation.</summary>
    /// <value>Either request or response.</value>
    public string Stage => StatusCode == 0 ? "request" : "response";

    /// <summary>Preserves the HTTP status when one was received.</summary>
    /// <value>The numeric status, or zero for input validation.</value>
    public int StatusCode { get; }

    /// <summary>Identifies the failing argument, field or element.</summary>
    /// <value>The wire path with zero-based array indices and masked dictionary keys.</value>
    public string Path { get; }

    /// <summary>Identifies the failed validation rule.</summary>
    /// <value>A stable uppercase code.</value>
    public string Code { get; }

    /// <summary>Describes the required shape.</summary>
    /// <value>The expected type or wire format.</value>
    public string Expected { get; }

    /// <summary>Describes what was observed without including text from the payload.</summary>
    /// <value>A type name, missing, null, or a parser-independent category.</value>
    public string Actual { get; }

    /// <summary>Reports a violated schema bound.</summary>
    /// <value>The required numeric or length limit, if applicable.</value>
    public decimal? Limit { get; }

    /// <summary>Reports the number of Unicode scalar values in a rejected nonsensitive string.</summary>
    /// <value>The length, or null for protected and non-string values.</value>
    public int? Length { get; }

    /// <summary>Retrieves a locally selected numeric or boolean scalar without exposing it through logging properties.</summary>
    /// <returns>Null unless a safe scalar was explicitly selected in <see cref="ApiValidationOptions"/>.</returns>
    public object? GetValue() => _value;
}

/// <summary>Reports all collected issues for one request or response.</summary>
public sealed class ApiValidationException : Exception
{
    /// <summary>Copies the issues without carrying a parser exception or transport object.</summary>
    /// <param name="issues">A nonempty set of failures from one operation.</param>
    internal ApiValidationException(List<ApiValidationIssue> issues)
        : base(issues[0].Stage == "request" ? "Request validation failed." : "Response validation failed.")
        => Issues = Array.AsReadOnly(issues.ToArray());

    /// <summary>Identifies the failed operation.</summary>
    /// <value>The original operation identifier.</value>
    public string Operation => Issues[0].Operation;

    /// <summary>Identifies the rejected direction.</summary>
    /// <value>Either request or response.</value>
    public string Stage => Issues[0].Stage;

    /// <summary>Classifies the exception independently of the individual rule codes.</summary>
    /// <value>INVALID_REQUEST before dispatch or INVALID_RESPONSE after headers arrive.</value>
    public string Code => StatusCode == 0 ? "INVALID_REQUEST" : "INVALID_RESPONSE";

    /// <summary>Reports the status of the response, if received.</summary>
    /// <value>Zero before dispatch or the observed HTTP status.</value>
    public int StatusCode => Issues[0].StatusCode;

    /// <summary>Exposes an immutable snapshot suitable for structured logging.</summary>
    /// <value>Up to 64 issues in validation order.</value>
    public IReadOnlyList<ApiValidationIssue> Issues { get; }
}

/// <summary>Preserves schema information lost when mapping a wire value to a CLR property.</summary>
/// <param name="required">Whether the member must be present.</param>
/// <param name="nullable">Whether explicit null is legal.</param>
/// <param name="level">Zero for the member or argument, incremented for each container.</param>
/// <param name="nullOnly">Whether the only permitted value is null.</param>
/// <param name="minLength">The minimum Unicode length or minus one.</param>
/// <param name="maxLength">The maximum Unicode length or minus one.</param>
/// <param name="pattern">The schema's regular expression, if any.</param>
/// <param name="min">The inclusive lower bound in invariant notation.</param>
/// <param name="max">The inclusive upper bound in invariant notation.</param>
/// <param name="exclusiveMin">The exclusive lower bound in invariant notation.</param>
/// <param name="exclusiveMax">The exclusive upper bound in invariant notation.</param>
/// <param name="multipleOf">The exact positive divisor, if declared.</param>
/// <param name="minItems">The minimum array length or minus one.</param>
/// <param name="maxItems">The maximum array length or minus one.</param>
/// <param name="uniqueItems">Whether duplicates are forbidden, with minus one for an omitted keyword.</param>
/// <param name="minProperties">The minimum object size or minus one.</param>
/// <param name="maxProperties">The maximum object size or minus one.</param>
/// <param name="format">The normalized schema format, including custom identifiers.</param>
/// <param name="defaultJson">The schema default serialized as JSON, when present.</param>
/// <param name="wireName">The original property or parameter name, including HTTP header spelling.</param>
/// <param name="mediaType">The media declaration of the body or content-based response header.</param>
/// <param name="statusCode">The exact response status, family or default selector.</param>
/// <param name="mixedPrimitive">Whether a checked JSON scalar retains distinct primitive alternatives.</param>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public sealed class ApiValidationRuleAttribute(bool required, bool nullable, int level, bool nullOnly = false, int minLength = -1,
    int maxLength = -1, string? pattern = null, string? min = null, string? max = null,
    string? exclusiveMin = null, string? exclusiveMax = null, string? multipleOf = null,
    int minItems = -1, int maxItems = -1, int uniqueItems = -1, int minProperties = -1, int maxProperties = -1,
    string? format = null, string? defaultJson = null, string? wireName = null, string? mediaType = null,
    string? statusCode = null, bool mixedPrimitive = false) : Attribute
{
    /// <summary>Whether omission violates the contract.</summary>
    public readonly bool Required = required;
    /// <summary>Whether null can be supplied explicitly.</summary>
    public readonly bool Nullable = nullable;
    /// <summary>Whether all non-null values violate the schema.</summary>
    public readonly bool NullOnly = nullOnly;
    /// <summary>Whether string and number constraints must be applied to the selected primitive branch.</summary>
    public readonly bool MixedPrimitive = mixedPrimitive;
    /// <summary>The nesting level within this collection schema.</summary>
    public readonly int Level = level;
    /// <summary>The inclusive lower bound on Unicode scalar count.</summary>
    public readonly int? MinLength = Limit(minLength);
    /// <summary>The inclusive upper bound on Unicode scalar count.</summary>
    public readonly int? MaxLength = Limit(maxLength);
    /// <summary>The pattern applied to strings.</summary>
    public readonly string? Pattern = pattern;
    /// <summary>The inclusive minimum numeric value.</summary>
    public readonly decimal? Min = Parse(min);
    /// <summary>The inclusive maximum numeric value.</summary>
    public readonly decimal? Max = Parse(max);
    /// <summary>The exclusive minimum numeric value.</summary>
    public readonly decimal? ExclusiveMin = Parse(exclusiveMin);
    /// <summary>The exclusive maximum numeric value.</summary>
    public readonly decimal? ExclusiveMax = Parse(exclusiveMax);
    /// <summary>The exact positive divisor for a numeric value.</summary>
    public readonly decimal? MultipleOf = Parse(multipleOf);
    /// <summary>The minimum number of array items.</summary>
    public readonly int? MinItems = Limit(minItems);
    /// <summary>The maximum number of array items.</summary>
    public readonly int? MaxItems = Limit(maxItems);
    /// <summary>Whether the array must be unique, preserving an explicit false.</summary>
    public readonly bool? UniqueItems = uniqueItems < 0 ? null : uniqueItems != 0;
    /// <summary>The minimum number of object properties.</summary>
    public readonly int? MinProperties = Limit(minProperties);
    /// <summary>The maximum number of object properties.</summary>
    public readonly int? MaxProperties = Limit(maxProperties);
    /// <summary>The original wire format when specified.</summary>
    public readonly string? Format = format;
    /// <summary>The JSON schema default, distinguished from omission even for zero, false and empty strings.</summary>
    public readonly string? DefaultJson = defaultJson;
    /// <summary>The source property or parameter name before C# normalization.</summary>
    public readonly string? WireName = wireName;
    /// <summary>The declared media type where this rule identifies a representation.</summary>
    public readonly string? MediaType = mediaType;
    /// <summary>The exact status, status family or default selector of a response-specific rule.</summary>
    public readonly string? StatusCode = statusCode;

    /// <summary>Distinguishes an explicit JSON null from an omitted default.</summary>
    /// <value>True when the document supplied a default keyword.</value>
    public bool HasDefault => DefaultJson is not null;

    /// <summary>Reads a fresh typed copy of the declared default without applying it to an omitted value.</summary>
    /// <typeparam name="T">The generated scalar, collection or model type.</typeparam>
    /// <returns>The typed default when the schema declares one.</returns>
    /// <exception cref="InvalidOperationException">The schema did not declare a default.</exception>
    /// <exception cref="JsonException">The default is incompatible with the requested type.</exception>
    /// <exception cref="NotSupportedException">The supplied type has no JSON converter.</exception>
    public T? GetDefault<T>() => DefaultJson is null
        ? throw new InvalidOperationException("The schema has no default.")
        : JsonSerializer.Deserialize<T>(DefaultJson);

    /// <summary>Restores omitted integer keywords while preserving explicit zero.</summary>
    /// <param name="value">The attribute argument with a negative sentinel.</param>
    /// <returns>The size declared by the schema, if any.</returns>
    private static int? Limit(int value) => value < 0 ? null : value;

    /// <summary>Restores decimal bounds that cannot appear as attribute constants.</summary>
    /// <param name="text">An invariant decimal literal emitted by the generator.</param>
    /// <returns>The exact decimal bound when present.</returns>
    /// <exception cref="FormatException">The supplied literal is invalid.</exception>
    /// <exception cref="OverflowException">The supplied literal exceeds decimal precision.</exception>
    private static decimal? Parse(string? text) => text is null ? null : decimal.Parse(text, CultureInfo.InvariantCulture);
}

/// <summary>Accumulates bounded diagnostics for one client invocation.</summary>
/// <param name="operation">The original operation identifier.</param>
/// <param name="options">The caller's optional scalar selection.</param>
internal sealed class ApiValidation(string operation, ApiValidationOptions? options)
{
    /// <summary>Limits memory retained after a malformed batch.</summary>
    private const int MaxIssues = 64;
    /// <summary>Bounds traversal of cyclic CLR graphs.</summary>
    private const int MaxDepth = 64;
    /// <summary>Only these annotated properties take part in recursive checks.</summary>
    private static readonly ConcurrentDictionary<Type, Member[]> Members = new();
    /// <summary>Matches the quoted numeric alternative on generated properties.</summary>
    private static readonly JsonSerializerOptions QuotedNumbers = new() { NumberHandling = JsonNumberHandling.AllowReadingFromString };
    /// <summary>Protects headers, dynamic names, and credential-like fields even if selected explicitly.</summary>
    private static readonly string[] ProtectedNames =
        ["auth", "cookie", "key", "secret", "token", "pass", "pwd", "credential", "session", "signature", "pin", "cvv", "bearer", "jwt"];
    /// <summary>Owns the issues for just this invocation.</summary>
    private readonly List<ApiValidationIssue> _issues = [];
    /// <summary>Remains zero until a response is available.</summary>
    private int _status;
    /// <summary>Whether request values use the HTTP scalar formatter instead of JSON serialization.</summary>
    private bool _wireText;
    /// <summary>Stores exact and family header requirements only for operations declaring them.</summary>
    private Dictionary<string, string[]>? _headers;
    /// <summary>Retains the declared names and schemas of typed response headers for each status.</summary>
    private readonly Dictionary<string, List<Header>> _typedHeaders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Describes a header without retaining its value.</summary>
    /// <param name="Name">The case-preserving schema name.</param>
    /// <param name="Type">The header's declared CLR type.</param>
    /// <param name="Rules">The validation rules for the scalar or repeated field.</param>
    private sealed record Header(string Name, Type Type, IReadOnlyList<ApiValidationRuleAttribute> Rules);

    /// <summary>Captures generated schema metadata once per CLR model.</summary>
    /// <param name="Property">The generated declaration.</param>
    /// <param name="Name">Its original JSON property name.</param>
    /// <param name="Rules">The rule at each collection level.</param>
    /// <param name="Quoted">Whether a numeric property accepts a JSON string.</param>
    private sealed record Member(PropertyInfo Property, string Name, ApiValidationRuleAttribute[] Rules, bool Quoted);

    /// <summary>Builds paths using only declared names, quoting punctuation to keep components distinct.</summary>
    /// <param name="path">The parent path.</param>
    /// <param name="name">The declared member or parameter name.</param>
    /// <returns>The path of the child value.</returns>
    private static string Field(string path, string name) =>
        name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? path + "." + name : path + "[" + JsonSerializer.Serialize(name) + "]";

    /// <summary>Records only structural fields and the selected safe projection.</summary>
    /// <param name="path">The trusted location of the failure.</param>
    /// <param name="code">The stable rule identifier.</param>
    /// <param name="expected">The required type.</param>
    /// <param name="actual">The observed structural type.</param>
    /// <param name="value">A possible scalar to filter immediately.</param>
    /// <param name="limit">The violated bound, when known.</param>
    private void Add(string path, string code, string expected, string actual, object? value = null, decimal? limit = null)
    {
        if (_issues.Count >= MaxIssues)
            return;
        var safe = !path.StartsWith("request.headers", StringComparison.Ordinal) &&
            !path.StartsWith("response.headers", StringComparison.Ordinal) &&
            !path.Contains("[*]", StringComparison.Ordinal) &&
            !ProtectedNames.Any(name => path.Contains(name, StringComparison.OrdinalIgnoreCase));
        var scalar = safe && options?.Includes(path) == true ? value switch
        {
            bool or sbyte or byte or short or ushort or int or uint or long or ulong or decimal or double or float => value,
            global::System.Text.Json.JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } boolean => boolean.GetBoolean(),
            global::System.Text.Json.JsonElement { ValueKind: JsonValueKind.Number } number when number.TryGetDecimal(out var result) => result,
            _ => null
        } : null;
        int? length = safe && value is string text ? text.EnumerateRunes().Count() : null;
        _issues.Add(new ApiValidationIssue(operation, _status, path, code, expected, actual, limit, length, scalar));
    }

    /// <summary>Checks an input against its declared schema without formatting or sending it.</summary>
    /// <param name="group">The request location.</param>
    /// <param name="name">A wire parameter name, or null for the body.</param>
    /// <param name="value">The value supplied to the client.</param>
    /// <param name="type">The declared CLR type.</param>
    /// <param name="rules">The rules for this value and its elements.</param>
    /// <param name="media">The normalized body media type, omitted for parameters.</param>
    internal void Check(string group, string? name, object? value, Type type, IReadOnlyList<ApiValidationRuleAttribute> rules, string? media = null)
    {
        _wireText = media is "text/plain" or "multipart/form-data" or "application/x-www-form-urlencoded";
        if (value is null && rules[0].Required && (_wireText || media == "application/octet-stream"))
        {
            // These codecs have no representation for a present JSON null.
            Add(group, "REQUIRED", Expected(type), "null");
            return;
        }
        if (media == "application/octet-stream" && value is byte[] bytes)
        {
            CheckBinaryLength(group, bytes.Length, rules[0]);
            return;
        }
        Visit(name is null ? group : Field(group, name), value, type, rules, 0, 0);
    }

    /// <summary>Converts a failed transport header assignment into a structural error.</summary>
    /// <param name="name">The declared HTTP header name.</param>
    /// <returns>The exception to throw before dispatch.</returns>
    internal ApiValidationException InvalidHeader(string name)
    {
        Add(Field("request.headers", name), "INVALID_HEADER", "HTTP header", "invalid");
        return new ApiValidationException(_issues);
    }

    /// <summary>Registers a response header contract, including explicit bodyless overrides.</summary>
    /// <param name="selector">An exact status, status family, or default response.</param>
    /// <param name="names">The required header names for the selected status.</param>
    internal void ExpectHeaders(string selector, params string[] names) =>
        (_headers ??= new(StringComparer.OrdinalIgnoreCase))[selector] = names;

    /// <summary>Registers a declared response header even when its presence is optional.</summary>
    /// <param name="selector">An exact status, status family, or default response.</param>
    /// <param name="name">The original header name.</param>
    /// <param name="type">The declared scalar or array type.</param>
    /// <param name="rules">The schema constraints for that representation.</param>
    internal void ExpectHeaderValue(string selector, string name, Type type, IReadOnlyList<ApiValidationRuleAttribute> rules)
    {
        if (!_typedHeaders.TryGetValue(selector, out var fields))
            _typedHeaders.Add(selector, fields = []);
        fields.Add(new Header(name, type, rules));
    }

    /// <summary>Checks header names before transferring a live response to its caller.</summary>
    /// <param name="response">The native response received from the transport.</param>
    /// <returns>The original response with its content still unread.</returns>
    /// <exception cref="ApiValidationException">Required headers are absent and the rejected response was disposed.</exception>
    internal HttpResponseMessage CheckedResponse(HttpResponseMessage response)
    {
        try
        {
            CheckHeaders((int)response.StatusCode, response.Headers.NonValidated
                .Concat(response.Content.Headers.NonValidated)
                .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.SelectMany(pair => pair.Value).ToArray(),
                    StringComparer.OrdinalIgnoreCase));
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Checks presence and typed values using the most specific declared status.</summary>
    /// <param name="status">The observed HTTP status.</param>
    /// <param name="headers">A case-insensitive transport or metadata snapshot.</param>
    /// <exception cref="ApiValidationException">A required header is missing or a declared header is invalid.</exception>
    internal void CheckHeaders(int status, IReadOnlyDictionary<string, IReadOnlyList<string>> headers)
    {
        _status = status;
        var selector = status.ToString(CultureInfo.InvariantCulture);
        if (_headers is null)
            return;
        if (!_headers.ContainsKey(selector))
            selector = selector[0] + "XX";
        if (!_headers.ContainsKey(selector))
            selector = "default";
        if (!_headers.TryGetValue(selector, out var required))
            return;
        foreach (var name in required.Except(headers.Keys, StringComparer.OrdinalIgnoreCase))
            Add(Field("response.headers", name), "REQUIRED", "HTTP header", "missing");
        if (_typedHeaders.TryGetValue(selector, out var fields))
            foreach (var field in fields)
                if (headers.TryGetValue(field.Name, out var values))
                    CheckHeaderValue(field, values);
        ThrowIfInvalid();
    }

    /// <summary>Decodes simple-style header arrays and scalar fields without disclosing any values.</summary>
    /// <param name="field">The declaration selected for the observed status.</param>
    /// <param name="values">Raw values from all matching header lines.</param>
    private void CheckHeaderValue(Header field, IReadOnlyList<string> values)
    {
        var path = Field("response.headers", field.Name);
        var media = field.Rules[0].MediaType?.Split(';', 2)[0].Trim();
        var json = media is not null && (media.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            media.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
        var array = !json && field.Rules.Count > 1 && IsSequence(field.Type);
        if (!array && values.Count != 1)
        {
            Add(path, "TYPE_MISMATCH", Expected(field.Type), "repeated");
            return;
        }
        try
        {
            var token = json ? JsonSerializer.Deserialize<global::System.Text.Json.JsonElement>(values[0])
                : array
                ? JsonSerializer.SerializeToElement(values.SelectMany(item => item.Split(',', StringSplitOptions.TrimEntries))
                    .Select(item => HeaderToken(item, ItemType(field.Type))).ToArray())
                : HeaderToken(values[0], field.Type);
            Visit(path, token, field.Type, field.Rules, 0, 0);
        }
        catch (JsonException)
        {
            Add(path, "TYPE_MISMATCH", Expected(field.Type), "string");
        }
    }

    /// <summary>Converts a wire scalar to the matching JSON kind so header and body validation agree.</summary>
    /// <param name="value">The unescaped scalar header text.</param>
    /// <param name="type">The declared element type.</param>
    /// <returns>A JSON token suitable for the shared typed reader.</returns>
    /// <exception cref="JsonException">A numeric or boolean header is malformed.</exception>
    private static global::System.Text.Json.JsonElement HeaderToken(string value, Type type)
    {
        type = global::System.Nullable.GetUnderlyingType(type) ?? type;
        if (Expected(type) is "integer" or "number" or "boolean" ||
            type.IsEnum && type.GetCustomAttribute<JsonConverterAttribute>() is null)
        {
            var token = JsonSerializer.Deserialize<global::System.Text.Json.JsonElement>(value);
            if (token.ValueKind is not (JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                throw new JsonException();
            return token;
        }
        return JsonSerializer.SerializeToElement(value);
    }

    /// <summary>Rejects the current stage once its independent checks have completed.</summary>
    /// <exception cref="ApiValidationException">At least one schema rule failed.</exception>
    internal void ThrowIfInvalid()
    {
        if (_issues.Count > 0)
            throw new ApiValidationException(_issues);
    }

    /// <summary>Decodes a typed result from the transport's charset-aware string.</summary>
    /// <typeparam name="T">The generated body type.</typeparam>
    /// <param name="content">The observed response body.</param>
    /// <param name="status">The HTTP status code.</param>
    /// <param name="required">Whether this status requires a body.</param>
    /// <param name="cancellationToken">The cancellation token of the call.</param>
    /// <param name="rules">The rules retained on the response schema.</param>
    /// <returns>The validated result or the default for an allowed empty response.</returns>
    /// <exception cref="ApiValidationException">The response violates its schema.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the operation.</exception>
    internal T Read<T>(string content, int status, bool required, CancellationToken cancellationToken,
        IReadOnlyList<ApiValidationRuleAttribute> rules)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Decode<T>(status, string.IsNullOrWhiteSpace(content), required, () => JsonDocument.Parse(content), rules);
    }

    /// <summary>Retains raw bytes only for a confirmed, bounded binary metadata response.</summary>
    /// <param name="rules">The binary schema selected by status and media type.</param>
    /// <returns>A callback that copies the payload before the pooled buffer is returned.</returns>
    internal Func<int, ReadOnlyMemory<byte>?, object?> BinaryDecoder(IReadOnlyList<ApiValidationRuleAttribute> rules) =>
        (status, data) =>
        {
            _status = status;
            if (data is not { } bytes)
            {
                Add("response.body", "BODY_TOO_LARGE", "bounded binary", "oversized");
                throw new ApiValidationException(_issues);
            }
            CheckBinaryLength("response.body", bytes.Length, rules[0]);
            ThrowIfInvalid();
            return bytes.ToArray();
        };

    /// <summary>Creates a decoder for a bounded metadata response, including declared error bodies.</summary>
    /// <typeparam name="T">The body type for one status and media type.</typeparam>
    /// <param name="rules">The retained schema for that representation.</param>
    /// <returns>A callback that consumes the bounded transport buffer before it is returned.</returns>
    internal Func<int, ReadOnlyMemory<byte>?, object?> Decoder<T>(IReadOnlyList<ApiValidationRuleAttribute> rules) =>
        (status, data) =>
        {
            if (data is not { } bytes)
            {
                _status = status;
                Add("response.body", "BODY_TOO_LARGE", "bounded body", "oversized");
                throw new ApiValidationException(_issues);
            }
            // Boxing default(T) would make an empty optional value look like a confirmed zero or false.
            if (bytes.IsEmpty && !rules[0].Required)
                return null;
            return Decode<T>(status, bytes.IsEmpty, rules[0].Required, () => JsonDocument.Parse(bytes), rules);
        };

    /// <summary>Checks the original JSON before CLR initializers can mask missing required values.</summary>
    /// <typeparam name="T">The selected response type.</typeparam>
    /// <param name="status">The actual HTTP status.</param>
    /// <param name="empty">Whether the transport observed an empty body.</param>
    /// <param name="required">Whether absence violates the selected contract.</param>
    /// <param name="parse">The parser for the current transport representation.</param>
    /// <param name="rules">The selected schema's rules.</param>
    /// <returns>The fully checked response.</returns>
    /// <exception cref="ApiValidationException">Parsing, validation or conversion failed.</exception>
    private T Decode<T>(int status, bool empty, bool required, Func<JsonDocument> parse, IReadOnlyList<ApiValidationRuleAttribute> rules)
    {
        _status = status;
        const string path = "response.body";
        if (empty)
        {
            if (!required)
                return default!;
            Add(path, "REQUIRED", Expected(typeof(T)), "missing");
            throw new ApiValidationException(_issues);
        }

        try
        {
            using var document = parse();
            Visit(path, document.RootElement, typeof(T), rules, 0, 0);
            ThrowIfInvalid();
            return document.RootElement.Deserialize<T>(JsonSerializerOptions.Default)!;
        }
        catch (Exception error) when (error is JsonException or FormatException or NotSupportedException)
        {
            Add(path, "INVALID_JSON", Expected(typeof(T)), "invalid");
            throw new ApiValidationException(_issues);
        }
    }

    /// <summary>Names the expected wire type independently of CLR nullability wrappers.</summary>
    /// <param name="type">The declared schema type.</param>
    /// <returns>A stable type label or the generated model or enum name.</returns>
    private static string Expected(Type type)
    {
        type = global::System.Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return "string";
        if (type == typeof(int) || type == typeof(long) || type == typeof(ulong) || type == typeof(uint) ||
            type == typeof(short) || type == typeof(ushort) || type == typeof(byte) || type == typeof(sbyte)) return "integer";
        if (type == typeof(double) || type == typeof(float) || type == typeof(decimal)) return "number";
        if (type == typeof(bool)) return "boolean";
        if (type == typeof(byte[])) return "base64";
        if (IsSequence(type)) return "array";
        if (typeof(IDictionary).IsAssignableFrom(type)) return "object";
        return type.Name;
    }

    /// <summary>Distinguishes JSON integer arrays from a base64 byte array.</summary>
    /// <param name="type">The declared collection type.</param>
    /// <returns>True for the array and list projections used by the generator.</returns>
    private static bool IsSequence(Type type) => type.IsArray || type == typeof(List<byte>);

    /// <summary>Locates the element type of a generated array or integer byte list.</summary>
    /// <param name="type">The declared sequence type.</param>
    /// <returns>The CLR type of the sequence elements.</returns>
    private static Type ItemType(Type type) => type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0];

    /// <summary>Converts a JSON token kind to a safe type name.</summary>
    /// <param name="kind">The token kind in the original document.</param>
    /// <returns>A lowercase type label without the token text.</returns>
    private static string Actual(JsonValueKind kind) => kind switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Undefined => "missing",
        _ => kind.ToString().ToLowerInvariant()
    };

    /// <summary>Reads rules only on generated properties, including inherited ones.</summary>
    /// <param name="type">The CLR type declared in the contract.</param>
    /// <returns>Members with wire names and schema metadata.</returns>
    private static Member[] GetMembers(Type type) => Members.GetOrAdd(type, static model =>
        model.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Select(property => new Member(property,
                property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name,
                property.GetCustomAttributes<ApiValidationRuleAttribute>().OrderBy(rule => rule.Level).ToArray(),
                property.GetCustomAttribute<JsonNumberHandlingAttribute>() is not null))
            .Where(member => member.Rules.Length > 0).ToArray());

    /// <summary>Checks object cardinality against wire members before model initializers hide missing fields.</summary>
    /// <param name="path">The declared object path.</param>
    /// <param name="count">The number of properties or dictionary entries.</param>
    /// <param name="rule">The outer object constraints.</param>
    private void CheckObjectSize(string path, int count, ApiValidationRuleAttribute rule)
    {
        if (count < rule.MinProperties)
            Add(path, "MIN_PROPERTIES", "object", "object", limit: rule.MinProperties);
        if (count > rule.MaxProperties)
            Add(path, "MAX_PROPERTIES", "object", "object", limit: rule.MaxProperties);
    }

    /// <summary>Checks an unencoded binary payload by octet count without copying its contents.</summary>
    /// <param name="path">The request or response body location.</param>
    /// <param name="size">The wire payload size in bytes.</param>
    /// <param name="rule">The original binary limits.</param>
    private void CheckBinaryLength(string path, int size, ApiValidationRuleAttribute rule)
    {
        if (size < rule.MinLength)
            Add(path, "MIN_LENGTH", "binary", "binary", limit: rule.MinLength);
        if (size > rule.MaxLength)
            Add(path, "MAX_LENGTH", "binary", "binary", limit: rule.MaxLength);
    }

    /// <summary>Compares JSON values structurally, ignoring object order and numeric spelling.</summary>
    private sealed class JsonEquality : IEqualityComparer<global::System.Text.Json.JsonElement>
    {
        /// <inheritdoc/>
        public bool Equals(global::System.Text.Json.JsonElement left, global::System.Text.Json.JsonElement right) =>
            global::System.Text.Json.JsonElement.DeepEquals(left, right);

        /// <inheritdoc/>
        public int GetHashCode(global::System.Text.Json.JsonElement value)
        {
            var hash = (int)value.ValueKind;
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var member in value.EnumerateObject())
                        hash ^= HashCode.Combine(member.Name, GetHashCode(member.Value));
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        hash = HashCode.Combine(hash, GetHashCode(item));
                    break;
                case JsonValueKind.String:
                    return StringComparer.Ordinal.GetHashCode(value.GetString()!);
                case JsonValueKind.Number:
                    // This is a bucket key only. DeepEquals resolves collisions at full wire precision.
                    return value.GetDouble().GetHashCode();
            }
            return hash;
        }
    }

    /// <summary>Checks uniqueness on serialized wire values rather than CLR reference identities.</summary>
    /// <param name="path">The array's declared path.</param>
    /// <param name="value">The request array or the original response JSON.</param>
    /// <param name="type">The declared CLR array type.</param>
    private void CheckUnique(string path, object value, Type type)
    {
        try
        {
            var items = _status == 0 ? JsonSerializer.SerializeToElement(value, type)
                : (global::System.Text.Json.JsonElement)value;
            var seen = new HashSet<global::System.Text.Json.JsonElement>(new JsonEquality());
            foreach (var item in items.EnumerateArray())
            {
                if (seen.Add(item))
                    continue;
                Add(path, "UNIQUE_ITEMS", "array", "duplicate");
                return;
            }
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            Add(path, "INVALID_JSON", "array", "invalid");
        }
    }

    /// <summary>Traverses CLR request values and JSON response tokens against the same rule set.</summary>
    /// <param name="path">The trusted location of this value.</param>
    /// <param name="value">A CLR argument or a JSON response token.</param>
    /// <param name="type">The expected CLR type.</param>
    /// <param name="rules">The rules for this value and its elements.</param>
    /// <param name="level">The index of the current rule.</param>
    /// <param name="depth">The total nesting depth across all objects and collections.</param>
    /// <param name="quoted">Whether a numeric property accepts quoted values.</param>
    private void Visit(string path, object? value, Type type, IReadOnlyList<ApiValidationRuleAttribute> rules,
        int level, int depth, bool quoted = false)
    {
        if (_issues.Count >= MaxIssues)
            return;
        var rule = rules[level];
        var json = _status == 0 ? default : (global::System.Text.Json.JsonElement)value!;
        type = global::System.Nullable.GetUnderlyingType(type) ?? type;
        if (value is null || json.ValueKind == JsonValueKind.Null)
        {
            if (!rule.Nullable && (rule.Required || _status != 0))
                Add(path, "REQUIRED", Expected(type), "null");
            return;
        }
        if (rule.NullOnly)
        {
            Add(path, "TYPE_MISMATCH", "null", _status == 0 ? "non-null" : Actual(json.ValueKind));
            return;
        }
        if (rule.MixedPrimitive)
        {
            try
            {
                if (_status == 0)
                {
                    if (!rule.Required && !rule.Nullable && value.Equals(Activator.CreateInstance(type)))
                        return;
                    json = JsonSerializer.SerializeToElement(value, type);
                }
                else
                    _ = json.Deserialize(type);
                if (json.ValueKind == JsonValueKind.String)
                    CheckScalar(path, json.GetString(), typeof(string), rule, json);
                else if (json.ValueKind == JsonValueKind.Number)
                    CheckScalar(path, json.GetDouble(), typeof(double), rule, json);
            }
            catch (JsonException)
            {
                Add(path, "TYPE_MISMATCH", "primitive", Actual(json.ValueKind));
            }
            return;
        }
        if (type == typeof(global::System.Text.Json.JsonElement))
        {
            // External JSON is opaque. Never copy its property names into diagnostics.
            try
            {
                var kind = ((global::System.Text.Json.JsonElement)value).ValueKind;
                if (kind == JsonValueKind.Undefined || kind == JsonValueKind.Null && !rule.Nullable)
                    Add(path, "REQUIRED", "JSON", Actual(kind));
            }
            catch (ObjectDisposedException)
            {
                Add(path, "INVALID_JSON", "JSON", "disposed");
            }
            return;
        }
        if (depth >= MaxDepth)
        {
            Add(path, "MAX_DEPTH", Expected(type), "nested", limit: MaxDepth);
            return;
        }

        if (level + 1 < rules.Count)
        {
            var array = IsSequence(type);
            var element = array ? ItemType(type) : type.GetGenericArguments()[1];
            if (_status != 0 && json.ValueKind != (array ? JsonValueKind.Array : JsonValueKind.Object))
            {
                Add(path, "TYPE_MISMATCH", Expected(type), Actual(json.ValueKind), json);
                return;
            }

            if (array)
            {
                var count = _status == 0 ? ((ICollection)value).Count : json.GetArrayLength();
                if (count < rule.MinItems)
                    Add(path, "MIN_ITEMS", "array", "array", limit: rule.MinItems);
                if (count > rule.MaxItems)
                    Add(path, "MAX_ITEMS", "array", "array", limit: rule.MaxItems);
            }
            else if (rule.MinProperties.HasValue || rule.MaxProperties.HasValue)
                CheckObjectSize(path, _status == 0 ? ((IDictionary)value).Count : json.EnumerateObject().Count(), rule);

            var before = _issues.Count;
            IEnumerable children = _status == 0
                ? array ? (IEnumerable)value : ((IDictionary)value).Values
                : array ? json.EnumerateArray() : json.EnumerateObject().Select(pair => pair.Value);
            var index = 0;
            foreach (var child in children)
            {
                if (_issues.Count >= MaxIssues)
                    break;
                var childPath = array ? path + "[" + index++.ToString(CultureInfo.InvariantCulture) + "]" : path + "[*]";
                Visit(childPath, child, element, rules, level + 1, depth + 1);
            }
            if (array && rule.UniqueItems == true && before == _issues.Count && before < MaxIssues)
                CheckUnique(path, value, type);
            return;
        }

        var members = GetMembers(type);
        if (members.Length > 0 || rule.MinProperties.HasValue || rule.MaxProperties.HasValue)
        {
            if (_status != 0 && json.ValueKind != JsonValueKind.Object)
            {
                Add(path, "TYPE_MISMATCH", Expected(type), Actual(json.ValueKind), json);
                return;
            }

            if (rule.MinProperties.HasValue || rule.MaxProperties.HasValue)
            {
                var count = _status != 0 ? json.EnumerateObject().Count() : members.Count(member =>
                    !_wireText && member.Property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition != JsonIgnoreCondition.WhenWritingNull
                    || member.Property.GetValue(value) is not null);
                CheckObjectSize(path, count, rule);
            }
            foreach (var member in members)
            {
                if (_issues.Count >= MaxIssues)
                    break;
                var childPath = Field(path, member.Name);
                if (_status != 0 && !json.TryGetProperty(member.Name, out _))
                {
                    if (member.Rules[0].Required)
                        Add(childPath, "REQUIRED", Expected(member.Property.PropertyType), "missing");
                    continue;
                }
                var child = _status == 0 ? member.Property.GetValue(value) : json.GetProperty(member.Name);
                Visit(childPath, child, member.Property.PropertyType, member.Rules, 0, depth + 1, member.Quoted);
            }
            return;
        }

        if (_status != 0)
        {
            try
            {
                value = json.Deserialize(type, quoted ? QuotedNumbers : JsonSerializerOptions.Default);
                if (value is decimal parsed)
                {
                    var source = json.ValueKind == JsonValueKind.String
                        ? JsonSerializer.Deserialize<global::System.Text.Json.JsonElement>(json.GetString()!) : json;
                    if (!global::System.Text.Json.JsonElement.DeepEquals(source, JsonSerializer.SerializeToElement(parsed)))
                    {
                        Add(path, "PRECISION", "decimal", "number");
                        return;
                    }
                }
            }
            catch (Exception error) when (error is JsonException or FormatException or NotSupportedException)
            {
                Add(path, type.IsEnum ? "ENUM" : "TYPE_MISMATCH", Expected(type), Actual(json.ValueKind), json);
                return;
            }
        }
        CheckScalar(path, value, type, rule, json);
    }

    /// <summary>Applies constraints to an already typed scalar.</summary>
    /// <param name="path">The trusted location of the scalar.</param>
    /// <param name="value">The value being checked.</param>
    /// <param name="type">The declared type.</param>
    /// <param name="rule">The scalar's constraints.</param>
    /// <param name="json">The original response token, or an undefined token for request values.</param>
    private void CheckScalar(string path, object? value, Type type, ApiValidationRuleAttribute rule,
        global::System.Text.Json.JsonElement json)
    {
        if (value is byte[] bytes && rule.Format == "binary")
        {
            CheckBinaryLength(path, bytes.Length, rule);
            return;
        }
        if (value is Enum item && !Enum.IsDefined(type, item))
        {
            Add(path, "ENUM", Expected(type), "enum");
            return;
        }
        var text = value as string;
        if (text is null && (rule.MinLength.HasValue || rule.MaxLength.HasValue || rule.Pattern is not null))
        {
            if (json.ValueKind == JsonValueKind.String)
                text = json.GetString();
            else if (value is Guid or DateOnly or TimeOnly or DateTime or DateTimeOffset or byte[] or Enum)
            {
                if (!_wireText && path.StartsWith("request.body", StringComparison.Ordinal))
                {
                    var encoded = JsonSerializer.SerializeToElement(value, type);
                    if (encoded.ValueKind == JsonValueKind.String)
                        text = encoded.GetString();
                }
                else
                    text = HttpWireValueFormatter.Format(value);
            }
        }
        if (text is not null)
        {
            if (path.StartsWith("request.headers", StringComparison.Ordinal) && text.IndexOfAny(['\r', '\n', '\0']) >= 0)
                Add(path, "INVALID_HEADER", "HTTP header", "string");
            var length = text.EnumerateRunes().Count();
            if (length < rule.MinLength)
                Add(path, "MIN_LENGTH", "string", "string", text, rule.MinLength);
            if (length > rule.MaxLength)
                Add(path, "MAX_LENGTH", "string", "string", text, rule.MaxLength);
            if (rule.Pattern is { } pattern)
            {
                try
                {
                    if (!Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                        Add(path, "PATTERN", "string", "string", text);
                }
                catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException)
                {
                    Add(path, "PATTERN", "string", "string");
                }
            }
        }
        if (value is double number && !double.IsFinite(number) || value is float single && !float.IsFinite(single))
        {
            Add(path, "NON_FINITE", "number", "non-finite");
            return;
        }
        if (value is not (sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal))
            return;

        if (rule.Min is null && rule.Max is null && rule.ExclusiveMin is null && rule.ExclusiveMax is null && rule.MultipleOf is null)
            return;

        var kind = Expected(type);
        var token = value is float or double
            ? json.ValueKind switch
            {
                JsonValueKind.Number => json.GetRawText(),
                JsonValueKind.String => json.GetString()!,
                _ => ((IFormattable)value).ToString("R", CultureInfo.InvariantCulture)
            }
            : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        if (!ExactNumber.TryParse(token, out var exact))
        {
            Add(path, "PRECISION", kind, kind);
            return;
        }
        if (rule.Min is { } min && exact.Compare(min) < 0)
            Add(path, "MINIMUM", kind, kind, value, min);
        if (rule.Max is { } max && exact.Compare(max) > 0)
            Add(path, "MAXIMUM", kind, kind, value, max);
        if (rule.ExclusiveMin is { } lower && exact.Compare(lower) <= 0)
            Add(path, "EXCLUSIVE_MINIMUM", kind, kind, value, lower);
        if (rule.ExclusiveMax is { } upper && exact.Compare(upper) >= 0)
            Add(path, "EXCLUSIVE_MAXIMUM", kind, kind, value, upper);
        if (rule.MultipleOf is { } step && (step <= 0 || !exact.IsMultiple(step)))
            Add(path, "MULTIPLE_OF", kind, kind, value, step);
    }

    /// <summary>Compares finite wire numbers without rounding a schema bound or using a floating-point epsilon.</summary>
    /// <param name="Coefficient">The signed significand.</param>
    /// <param name="Power">The base-ten exponent after removing the decimal point.</param>
    private readonly record struct ExactNumber(BigInteger Coefficient, int Power)
    {
        /// <summary>Parses an already typed JSON number or the CLR scalar's invariant round-trip text.</summary>
        /// <remarks>Limits bound work for untrusted exponents while covering all finite float and double values.</remarks>
        /// <param name="text">The original number or round-trip literal.</param>
        /// <param name="number">The resulting exact decimal representation.</param>
        /// <returns>False for malformed or unreasonably large representations.</returns>
        internal static bool TryParse(string text, out ExactNumber number)
        {
            number = default;
            if (text.Length > 1024)
                return false;
            var exponent = 0;
            var e = text.IndexOfAny(['e', 'E']);
            if (e >= 0)
            {
                if (!int.TryParse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
                    || exponent is < -2048 or > 2048)
                    return false;
                text = text[..e];
            }
            var point = text.IndexOf('.');
            if (point >= 0)
            {
                exponent -= text.Length - point - 1;
                text = text.Remove(point, 1);
            }
            if (!BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var coefficient))
                return false;
            number = new ExactNumber(coefficient, exponent);
            return true;
        }

        /// <summary>Aligns the integer coefficients for exact comparison and remainder.</summary>
        /// <param name="bound">The generator's exact decimal keyword.</param>
        /// <returns>The signed operands expressed in the same units.</returns>
        private (BigInteger Left, BigInteger Right) Align(decimal bound)
        {
            TryParse(bound.ToString(CultureInfo.InvariantCulture), out var other);
            return Power >= other.Power
                ? (Coefficient * BigInteger.Pow(10, Power - other.Power), other.Coefficient)
                : (Coefficient, other.Coefficient * BigInteger.Pow(10, other.Power - Power));
        }

        /// <summary>Compares this exact wire number with the declared bound.</summary>
        /// <param name="bound">The schema threshold.</param>
        /// <returns>Negative, zero or positive according to the comparison.</returns>
        internal int Compare(decimal bound)
        {
            var (left, right) = Align(bound);
            return left.CompareTo(right);
        }

        /// <summary>Checks exact divisibility without binary floating-point remainder.</summary>
        /// <param name="step">A strictly positive decimal step.</param>
        /// <returns>Whether both numbers express an integral ratio.</returns>
        /// <exception cref="DivideByZeroException">The caller supplied a zero step.</exception>
        internal bool IsMultiple(decimal step)
        {
            var (left, right) = Align(step);
            return left % right == 0;
        }
    }
}
