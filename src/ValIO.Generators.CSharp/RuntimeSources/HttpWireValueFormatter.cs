using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Formats scalar HTTP values consistently across URL, header, and form transports.</summary>
internal static class HttpWireValueFormatter
{
    /// <summary>Rejects unknown enum members without including their values in diagnostics.</summary>
    /// <param name="value">The declared enum member, or null for omitted values.</param>
    /// <param name="name">The generated argument or property name.</param>
    /// <exception cref="ArgumentOutOfRangeException">The member is outside the schema.</exception>
    internal static void CheckEnum(Enum? value, string name)
    {
        if (value is null)
            return;
        if (!Enum.IsDefined(value.GetType(), value))
            throw new ArgumentOutOfRangeException(name, "The enum value is not declared by the schema.");
    }

    /// <summary>Rejects non-finite numbers before serialization or HTTP formatting.</summary>
    /// <param name="value">The number to check, or null for omitted values.</param>
    /// <param name="name">The generated argument or property name.</param>
    /// <exception cref="ArgumentOutOfRangeException">The number cannot be represented in JSON.</exception>
    internal static void CheckFinite(double? value, string name)
    {
        if (!value.HasValue)
            return;
        if (!double.IsFinite(value.Value))
            throw new ArgumentOutOfRangeException(name, "The number must be finite.");
    }

    /// <summary>Formats one scalar using its invariant wire representation.</summary>
    /// <param name="value">The scalar value, or null.</param>
    /// <returns>The invariant text before transport-specific escaping.</returns>
    /// <exception cref="NotSupportedException">The value is not a supported HTTP scalar.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An enum value is outside its declared members.</exception>
    internal static string Format(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        byte[] bytes => Convert.ToBase64String(bytes),
        bool boolean => boolean ? "true" : "false",
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
        Enum enumValue => FormatEnum(enumValue),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
        _ => throw new NotSupportedException($"The HTTP scalar type {value.GetType().Name} is not supported."),
    };

    /// <summary>Adapts decoded plain text for the same typed reader used by a JSON response.</summary>
    /// <param name="content">The text decoded using the response charset.</param>
    /// <param name="response">The response whose declared media type selects the codec.</param>
    /// <param name="type">The schema's CLR scalar type.</param>
    /// <returns>A JSON scalar, preserving a literal empty string and leaving JSON content unchanged.</returns>
    internal static string NormalizeResponse(string content, HttpResponseMessage response, Type type) =>
        (int)response.StatusCode is not (204 or 205 or 304) &&
        string.Equals(response.Content.Headers.ContentType?.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase)
            ? TextScalar(content, type) : content;

    /// <summary>Quotes text-backed scalars without treating user text as pre-encoded JSON.</summary>
    /// <param name="content">The decoded scalar value.</param>
    /// <param name="type">The CLR type declared in the schema.</param>
    /// <returns>A quoted JSON string for textual types, otherwise the original number or boolean token.</returns>
    internal static string TextScalar(string content, Type type)
    {
        type = global::System.Nullable.GetUnderlyingType(type) ?? type;
        return global::System.Type.GetTypeCode(type) is TypeCode.String or TypeCode.DateTime or TypeCode.Object ||
            type.IsEnum && type.GetCustomAttribute<JsonConverterAttribute>() is not null
            ? JsonSerializer.Serialize(content) : content;
    }

    /// <summary>Encodes form fields in declaration order, repeating a key for each non-null array element.</summary>
    /// <typeparam name="T">The generated request model with its original JSON field names.</typeparam>
    /// <param name="request">The populated form model.</param>
    /// <returns>Form content with invariant scalar values escaped exactly once.</returns>
    /// <exception cref="ArgumentNullException">The form is missing.</exception>
    /// <exception cref="NotSupportedException">The schema contains nested objects or files.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An enum has no declared member.</exception>
    internal static FormUrlEncodedContent Form<T>(T request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fields = new List<KeyValuePair<string, string>>();
        foreach (var property in typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            var value = property.GetValue(request);
            if (value is null)
                continue;
            var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;
            if (value is IEnumerable items and not string and not byte[])
            {
                foreach (var item in items)
                    if (item is not null)
                        fields.Add(new(name, Format(item)));
            }
            else
                fields.Add(new(name, Format(value)));
        }
        return new FormUrlEncodedContent(fields);
    }

    /// <summary>Formats an HTTP collection with separators outside the optional per-item escaping.</summary>
    /// <typeparam name="T">The generated scalar item type.</typeparam>
    /// <param name="values">The supplied collection, or null for a nullable schema.</param>
    /// <param name="separator">The delimiter between adjacent items.</param>
    /// <param name="escape">Whether to percent-encode the individual items.</param>
    /// <returns>The formatted values, separated by the declared delimiter.</returns>
    /// <exception cref="ArgumentException">An exploded label item contains its own separator, which System.Uri would unescape.</exception>
    internal static string JoinValues<T>(IEnumerable<T>? values, string separator, bool escape) =>
        values is null ? string.Empty : string.Join(separator, values.Select(value =>
        {
            var text = Format(value);
            if (escape && separator == "." && text.Contains('.'))
                throw new ArgumentException("An exploded path label cannot contain a dot within an item.", nameof(values));
            return escape ? Uri.EscapeDataString(text) : text;
        }));

    /// <summary>Rejects dot segments before URI resolution can remove a path component or its parent.</summary>
    /// <param name="target">The assembled escaped relative path and optional query.</param>
    /// <returns>The unchanged request target when its segments survive URI canonicalization.</returns>
    /// <exception cref="ArgumentException">The expanded path contains a dot segment.</exception>
    internal static string CheckPath(string target)
    {
        var query = target.IndexOf('?');
        var path = query < 0 ? target.AsSpan() : target.AsSpan(0, query);
        foreach (var range in path.Split('/'))
            if (path[range] is "." or "..")
                throw new ArgumentException("A path segment cannot consist of one or two dots.", nameof(target));
        return target;
    }

    /// <summary>Uses declared string wire names and underlying numeric values for enum fields.</summary>
    /// <param name="value">The declared enum member.</param>
    /// <returns>The original schema value.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The enum value has no declared member.</exception>
    private static string FormatEnum(Enum value)
    {
        var type = value.GetType();
        var memberName = Enum.GetName(type, value)
            ?? throw new ArgumentOutOfRangeException(nameof(value), "The enum value is not declared by the schema.");
        var wireName = type.GetField(memberName)?.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name;
        return wireName ?? Convert.ToString(
            Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
