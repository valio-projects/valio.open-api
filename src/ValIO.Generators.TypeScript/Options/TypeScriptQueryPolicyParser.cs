using System.Text.Json;

namespace ValIO.Generators.TypeScript.Options;

/// <summary>Strictly decodes opt-in query policy fields without changing unrelated legacy options.</summary>
internal static class TypeScriptQueryPolicyParser
{
    /// <summary>Parses explicit read-only and pagination configuration, retaining malformed input as errors.</summary>
    /// <param name="raw">The original per-language options.</param>
    /// <param name="options">The target typed options document.</param>
    /// <param name="errors">The caller-owned validation error collection.</param>
    internal static void Parse(Dictionary<string, JsonElement> raw, TypeScriptGenerationOptions options, List<string> errors)
    {
        if (raw.TryGetValue("readOnlyOperations", out var readOnly))
        {
            if (readOnly.ValueKind != JsonValueKind.Array)
                errors.Add("Option 'readOnlyOperations' must be an array of operation IDs.");
            else
                foreach (var item in readOnly.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) options.ReadOnlyOperations.Add(item.GetString()!);
                    else errors.Add("Option 'readOnlyOperations' accepts string operation IDs only.");
        }
        if (raw.TryGetValue("cursorPagination", out var pagination))
        {
            if (pagination.ValueKind != JsonValueKind.Object)
                errors.Add("Option 'cursorPagination' must be an operation-policy object.");
            else
                foreach (var entry in pagination.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object || options.CursorPagination.ContainsKey(entry.Name))
                    {
                        errors.Add("Option 'cursorPagination' requires distinct object-valued operation policies.");
                        continue;
                    }
                    var policy = new TypeScriptCursorPaginationOptions();
                    var fields = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var field in entry.Value.EnumerateObject())
                    {
                        if (!fields.Add(field.Name) || field.Value.ValueKind != JsonValueKind.String)
                        {
                            errors.Add("Cursor pagination fields must be distinct strings.");
                            continue;
                        }
                        switch (field.Name)
                        {
                            case "cursorParameter": policy.CursorParameter = field.Value.GetString()!; break;
                            case "nextCursorPath": policy.NextCursorPath = field.Value.GetString()!; break;
                            case "hasMorePath": policy.HasMorePath = field.Value.GetString(); break;
                            default: errors.Add("Unknown cursor pagination field."); break;
                        }
                    }
                    options.CursorPagination.Add(entry.Name, policy);
                }
        }
        if (raw.TryGetValue("queryErrorMessages", out var messages))
        {
            if (messages.ValueKind != JsonValueKind.Object)
                errors.Add("Option 'queryErrorMessages' must be an operation-message object.");
            else
                foreach (var entry in messages.EnumerateObject())
                    if (entry.Value.ValueKind != JsonValueKind.String || !options.QueryErrorMessages.TryAdd(entry.Name, entry.Value.GetString()!))
                        errors.Add("Option 'queryErrorMessages' requires distinct operation IDs with string messages.");
        }
        errors.AddRange(TypeScriptQueryPolicy.ShapeErrors(options));
    }
}
