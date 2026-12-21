#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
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
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
internal sealed class ApiValidationRuleAttribute(bool required, bool nullable, int level, bool nullOnly = false, int minLength = -1,
    int maxLength = -1, string? pattern = null, string? min = null, string? max = null,
    string? exclusiveMin = null, string? exclusiveMax = null) : Attribute
{
    /// <summary>Whether omission violates the contract.</summary>
    internal readonly bool Required = required;
    /// <summary>Whether null can be supplied explicitly.</summary>
    internal readonly bool Nullable = nullable;
    /// <summary>Whether all non-null values violate the schema.</summary>
    internal readonly bool NullOnly = nullOnly;
    /// <summary>The nesting level within this collection schema.</summary>
    internal readonly int Level = level;
    /// <summary>The inclusive lower bound on Unicode scalar count.</summary>
    internal readonly int MinLength = minLength;
    /// <summary>The inclusive upper bound on Unicode scalar count.</summary>
    internal readonly int MaxLength = maxLength;
    /// <summary>The pattern applied to strings.</summary>
    internal readonly string? Pattern = pattern;
    /// <summary>The inclusive minimum numeric value.</summary>
    internal readonly decimal? Min = Parse(min);
    /// <summary>The inclusive maximum numeric value.</summary>
    internal readonly decimal? Max = Parse(max);
    /// <summary>The exclusive minimum numeric value.</summary>
    internal readonly decimal? ExclusiveMin = Parse(exclusiveMin);
    /// <summary>The exclusive maximum numeric value.</summary>
    internal readonly decimal? ExclusiveMax = Parse(exclusiveMax);

    /// <summary>Restores decimal bounds that cannot appear as attribute constants.</summary>
    /// <param name="text">An invariant decimal literal emitted by the generator.</param>
    /// <returns>The exact decimal bound when present.</returns>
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
    /// <summary>Stores exact and family header requirements only for operations declaring them.</summary>
    private Dictionary<string, string[]>? _headers;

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
            !path.Contains("[*]", StringComparison.Ordinal) &&
            !ProtectedNames.Any(name => path.Contains(name, StringComparison.OrdinalIgnoreCase));
        var scalar = safe && options?.Includes(path) == true ? value switch
        {
            bool or int or long or ulong or decimal or double => value,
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
    internal void Check(string group, string? name, object? value, Type type, params ApiValidationRuleAttribute[] rules) =>
        Visit(name is null ? group : Field(group, name), value, type, rules, 0, 0);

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

    /// <summary>Checks header names before transferring a live response to its caller.</summary>
    /// <param name="response">The native response received from the transport.</param>
    /// <returns>The original response with its content still unread.</returns>
    /// <exception cref="ApiValidationException">Required headers are absent and the rejected response was disposed.</exception>
    internal HttpResponseMessage CheckedResponse(HttpResponseMessage response)
    {
        try
        {
            CheckHeaders((int)response.StatusCode, response.Headers.NonValidated
                .Concat(response.Content.Headers.NonValidated).Select(header => header.Key));
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Validates header presence without reading or retaining any header values.</summary>
    /// <param name="status">The observed HTTP status.</param>
    /// <param name="names">Names from the transport or metadata snapshot.</param>
    /// <exception cref="ApiValidationException">A declared required header is missing.</exception>
    internal void CheckHeaders(int status, IEnumerable<string> names)
    {
        _status = status;
        var selector = status.ToString(CultureInfo.InvariantCulture);
        if (_headers is null || (!_headers.TryGetValue(selector, out var required) &&
            !_headers.TryGetValue(selector[0] + "XX", out required) && !_headers.TryGetValue("default", out required)))
            return;
        foreach (var name in required.Except(names, StringComparer.OrdinalIgnoreCase))
            Add(Field("response.headers", name), "REQUIRED", "HTTP header", "missing");
        ThrowIfInvalid();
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
        params ApiValidationRuleAttribute[] rules)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Decode<T>(status, string.IsNullOrWhiteSpace(content), required, () => JsonDocument.Parse(content), rules);
    }

    /// <summary>Creates a decoder for a bounded metadata response, including declared error bodies.</summary>
    /// <typeparam name="T">The body type for one status and media type.</typeparam>
    /// <param name="rules">The retained schema for that representation.</param>
    /// <returns>A callback that consumes the bounded transport buffer before it is returned.</returns>
    internal Func<int, ReadOnlyMemory<byte>?, object?> Decoder<T>(params ApiValidationRuleAttribute[] rules) =>
        (status, data) =>
        {
            if (data is not { } bytes)
            {
                _status = status;
                Add("response.body", "BODY_TOO_LARGE", "bounded JSON", "oversized");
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
    private T Decode<T>(int status, bool empty, bool required, Func<JsonDocument> parse, ApiValidationRuleAttribute[] rules)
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
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return "string";
        if (type == typeof(int) || type == typeof(long) || type == typeof(ulong)) return "integer";
        if (type == typeof(double) || type == typeof(decimal)) return "number";
        if (type == typeof(bool)) return "boolean";
        if (type == typeof(byte[])) return "base64";
        if (type.IsArray) return "array";
        if (typeof(IDictionary).IsAssignableFrom(type)) return "object";
        return type.Name;
    }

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

    /// <summary>Traverses CLR request values and JSON response tokens against the same rule set.</summary>
    /// <param name="path">The trusted location of this value.</param>
    /// <param name="value">A CLR argument or a JSON response token.</param>
    /// <param name="type">The expected CLR type.</param>
    /// <param name="rules">The rules for this value and its elements.</param>
    /// <param name="level">The index of the current rule.</param>
    /// <param name="depth">The total nesting depth across all objects and collections.</param>
    /// <param name="quoted">Whether a numeric property accepts quoted values.</param>
    private void Visit(string path, object? value, Type type, ApiValidationRuleAttribute[] rules,
        int level, int depth, bool quoted = false)
    {
        if (_issues.Count >= MaxIssues)
            return;
        var rule = rules[level];
        var json = _status == 0 ? default : (global::System.Text.Json.JsonElement)value!;
        type = Nullable.GetUnderlyingType(type) ?? type;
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

        if (level + 1 < rules.Length)
        {
            var array = type.IsArray;
            var element = array ? type.GetElementType()! : type.GetGenericArguments()[1];
            if (_status != 0 && json.ValueKind != (array ? JsonValueKind.Array : JsonValueKind.Object))
            {
                Add(path, "TYPE_MISMATCH", Expected(type), Actual(json.ValueKind), json);
                return;
            }

            IEnumerable children = _status == 0
                ? array ? (Array)value : ((IDictionary)value).Values
                : array ? json.EnumerateArray() : json.EnumerateObject().Select(pair => pair.Value);
            var index = 0;
            foreach (var child in children)
            {
                if (_issues.Count >= MaxIssues)
                    break;
                var childPath = array ? path + "[" + index++.ToString(CultureInfo.InvariantCulture) + "]" : path + "[*]";
                Visit(childPath, child, element, rules, level + 1, depth + 1);
            }
            return;
        }

        var members = GetMembers(type);
        if (members.Length > 0)
        {
            if (_status != 0 && json.ValueKind != JsonValueKind.Object)
            {
                Add(path, "TYPE_MISMATCH", Expected(type), Actual(json.ValueKind), json);
                return;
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
            }
            catch (Exception error) when (error is JsonException or FormatException or NotSupportedException)
            {
                Add(path, type.IsEnum ? "ENUM" : "TYPE_MISMATCH", Expected(type), Actual(json.ValueKind), json);
                return;
            }
        }
        CheckScalar(path, value, type, rule);
    }

    /// <summary>Applies constraints to an already typed scalar.</summary>
    /// <param name="path">The trusted location of the scalar.</param>
    /// <param name="value">The value being checked.</param>
    /// <param name="type">The declared type.</param>
    /// <param name="rule">The scalar's constraints.</param>
    private void CheckScalar(string path, object? value, Type type, ApiValidationRuleAttribute rule)
    {
        if (value is Enum item && !Enum.IsDefined(type, item))
            Add(path, "ENUM", Expected(type), "enum");
        if (value is string text)
        {
            if (path.StartsWith("request.headers", StringComparison.Ordinal) && text.IndexOfAny(['\r', '\n', '\0']) >= 0)
                Add(path, "INVALID_HEADER", "HTTP header", "string");
            var length = text.EnumerateRunes().Count();
            if (length < rule.MinLength)
                Add(path, "MIN_LENGTH", "string", "string", text, rule.MinLength);
            if (rule.MaxLength >= 0 && length > rule.MaxLength)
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
        if (value is double number && !double.IsFinite(number))
        {
            Add(path, "NON_FINITE", "number", "non-finite");
            return;
        }
        if (value is not (int or long or ulong or double or decimal))
            return;

        var kind = Expected(type);
        if (rule.Min is { } min && Compare(value, min) < 0)
            Add(path, "MINIMUM", kind, kind, value, min);
        if (rule.Max is { } max && Compare(value, max) > 0)
            Add(path, "MAXIMUM", kind, kind, value, max);
        if (rule.ExclusiveMin is { } lower && Compare(value, lower) <= 0)
            Add(path, "EXCLUSIVE_MINIMUM", kind, kind, value, lower);
        if (rule.ExclusiveMax is { } upper && Compare(value, upper) >= 0)
            Add(path, "EXCLUSIVE_MAXIMUM", kind, kind, value, upper);
    }

    /// <summary>Preserves exact integral and decimal bounds while supporting the full finite double range.</summary>
    /// <param name="value">An already validated number.</param>
    /// <param name="limit">The exact schema bound.</param>
    /// <returns>The comparison result for the mapped numeric type.</returns>
    private static int Compare(object value, decimal limit) => value is double number
        ? number.CompareTo((double)limit)
        : Convert.ToDecimal(value, CultureInfo.InvariantCulture).CompareTo(limit);
}
