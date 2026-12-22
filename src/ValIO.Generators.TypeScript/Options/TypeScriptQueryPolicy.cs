using System.Text;
using ValIO.Core.IR;

namespace ValIO.Generators.TypeScript.Options;

/// <summary>Applies only explicit TypeScript operation policy while preserving default HTTP-verb behavior.</summary>
public static class TypeScriptQueryPolicy
{
    /// <summary>Classifies an operation after an explicitly configured read-only POST override.</summary>
    /// <param name="operation">The finalized operation carrying its original operation ID.</param>
    /// <param name="options">The optional TypeScript policy document.</param>
    /// <returns>True for an unoverridden POST, PUT, PATCH, or DELETE operation.</returns>
    public static bool IsMutation(IrOperation operation, TypeScriptGenerationOptions? options) =>
        operation.HttpMethod is "POST" or "PUT" or "PATCH" or "DELETE"
        && !(options?.ReadOnlyOperations?.Contains(operation.OriginalMethodName, StringComparer.Ordinal) ?? false);

    /// <summary>Finds the explicit pagination contract by exact original operation ID.</summary>
    /// <param name="operation">The finalized operation.</param>
    /// <param name="options">The optional TypeScript policy document.</param>
    /// <returns>The configured contract, or null when legacy infinite-query behavior is retained.</returns>
    public static TypeScriptCursorPaginationOptions? PaginationFor(IrOperation operation, TypeScriptGenerationOptions? options) =>
        options?.CursorPagination?.GetValueOrDefault(operation.OriginalMethodName);

    /// <summary>Finds a fixed safe failure message for one explicitly configured generated query.</summary>
    /// <param name="operation">The finalized operation.</param>
    /// <param name="options">The optional TypeScript policy document.</param>
    /// <returns>The configured literal, or null when existing error behavior is retained.</returns>
    public static string? ErrorMessageFor(IrOperation operation, TypeScriptGenerationOptions? options) =>
        options?.QueryErrorMessages?.GetValueOrDefault(operation.OriginalMethodName);

    /// <summary>Validates identifier and field-path shapes before document-specific validation.</summary>
    /// <param name="options">The policy to validate, including directly constructed options.</param>
    /// <returns>Safe structural errors without depending on schema contents.</returns>
    internal static IReadOnlyList<string> ShapeErrors(TypeScriptGenerationOptions options)
    {
        var errors = new List<string>();
        if (options.ReadOnlyOperations is null || options.CursorPagination is null || options.QueryErrorMessages is null)
            return ["TypeScript query policies cannot be null."];
        if (options.ReadOnlyOperations.Count > 256 || options.CursorPagination.Count > 256 || options.QueryErrorMessages.Count > 256)
            errors.Add("TypeScript query policies exceed 256 operations.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in options.ReadOnlyOperations)
            if (!ValidIdentifier(id) || !ids.Add(id))
                errors.Add("readOnlyOperations requires distinct nonempty operation IDs.");
        foreach (var (id, policy) in options.CursorPagination)
        {
            if (!ValidIdentifier(id) || policy is null || !ValidIdentifier(policy.CursorParameter)
                || !ValidPath(policy.NextCursorPath) || policy.HasMorePath is not null && !ValidPath(policy.HasMorePath))
                errors.Add("cursorPagination requires an operation ID, cursor parameter, and valid response paths.");
        }
        foreach (var (id, message) in options.QueryErrorMessages)
            if (!ValidIdentifier(id) || string.IsNullOrWhiteSpace(message) || Encoding.UTF8.GetByteCount(message) > 512)
                errors.Add("queryErrorMessages requires operation IDs and nonempty messages of at most 512 UTF-8 bytes.");
        return errors;
    }

    /// <summary>Checks an exact bounded identifier without normalizing its identity.</summary>
    /// <param name="value">The operation or query parameter name.</param>
    /// <returns>True for a nonempty control-free value with no surrounding whitespace.</returns>
    private static bool ValidIdentifier(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 256 && value == value.Trim() && !value.Any(char.IsControl);

    /// <summary>Accepts at most eight ordinary JavaScript field-name components.</summary>
    /// <param name="value">The dot-separated response field path.</param>
    /// <returns>True when every component can be emitted as a safe direct property access.</returns>
    private static bool ValidPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512) return false;
        var parts = value.Split('.');
        return parts.Length <= 8 && parts.All(part => part.Length > 0
            && (char.IsAsciiLetter(part[0]) || part[0] is '_' or '$')
            && part.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '$')
            && part is not "__proto__" and not "constructor" and not "prototype");
    }
}
