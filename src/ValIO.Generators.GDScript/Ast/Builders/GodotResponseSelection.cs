using ValIO.Core.IR;
using ValIO.Core.IR.Types;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Shares exact, wildcard and fallback precedence between decoding and typed response accessors.</summary>
internal static class GodotResponseSelection
{
    /// <summary>HTTP statuses that do not carry a representation even when a fallback schema matches.</summary>
    private static readonly int[] BodylessStatuses = [204, 205, 304];

    /// <summary>Finds bodyless HTTP statuses that could match this declaration.</summary>
    /// <param name="response">An exact status, wildcard or fallback response.</param>
    /// <returns>Statuses requiring a bypass of schema decoding and typed payload assignment.</returns>
    public static IEnumerable<int> BodylessMatches(IrResponse response)
    {
        var code = response.StatusCode;
        foreach (var status in BodylessStatuses)
            if (code.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                code.Equals($"{status / 100}XX", StringComparison.OrdinalIgnoreCase) ||
                int.TryParse(code, out var exact) && exact == status)
                yield return status;
    }

    /// <summary>Identifies JSON media types, including vendor types and charset parameters.</summary>
    /// <param name="media">The original media type.</param>
    /// <returns>Whether the transport parses this representation as JSON.</returns>
    public static bool IsJson(string media)
    {
        var mime = media.Split(';', 2)[0].Trim();
        return mime.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Resolves media names from the original declarations or their translated representations.</summary>
    /// <param name="response">The source status declaration.</param>
    /// <returns>All media types for the selected response.</returns>
    public static IReadOnlyList<string> MediaTypes(IrResponse response) =>
        response.ContentTypes.Count > 0 ? response.ContentTypes : response.MediaTypes.Select(item => item.Name).ToArray();

    /// <summary>Chooses the first declared JSON schema, supporting older IR with only a primary schema.</summary>
    /// <param name="response">The status-specific response declaration.</param>
    /// <returns>The JSON schema, or null for a binary or empty representation.</returns>
    public static IrType? JsonType(IrResponse response) =>
        response.MediaTypes.Count > 0
            ? response.MediaTypes.FirstOrDefault(media => IsJson(media.Name))?.Type
            : response.ContentTypes.Count == 0 || response.ContentTypes.Any(IsJson) ? response.Type : null;

    /// <summary>Orders exact successes before the wildcard or default, including explicitly empty responses.</summary>
    /// <param name="operation">The operation declaring the available HTTP representations.</param>
    /// <returns>Exact status codes in source order, then at most one fallback with a null status.</returns>
    public static IEnumerable<(IrResponse Response, int? Status)> Successes(IrOperation operation)
    {
        IrResponse? range = null;
        IrResponse? fallback = null;
        foreach (var response in operation.Responses)
        {
            if (int.TryParse(response.StatusCode, out var status) && status is >= 200 and < 300)
                yield return (response, status);
            else if (response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase))
                range = response;
            else if (response.StatusCode.Equals("default", StringComparison.OrdinalIgnoreCase))
                fallback = response;
        }

        if ((range ?? fallback) is { } remaining)
            yield return (remaining, null);
    }

    /// <summary>Splits a non-success declaration into the HTTP groups it covers before excluding exact overrides.</summary>
    /// <param name="operation">The operation owning the error declarations.</param>
    /// <param name="response">The declaration for the typed reader.</param>
    /// <returns>One interval per eligible status class. Zero is reserved for transport failures.</returns>
    public static IEnumerable<(int First, int Last)> ErrorRanges(IrOperation operation, IrResponse response)
    {
        if (int.TryParse(response.StatusCode, out var exact))
        {
            if (exact is >= 100 and < 200 or >= 300 and < 600)
                yield return (exact, exact);
            yield break;
        }

        var fallback = response.StatusCode.Equals("default", StringComparison.OrdinalIgnoreCase);
        foreach (var group in new[] { 1, 3, 4, 5 })
            if (response.StatusCode.Equals($"{group}XX", StringComparison.OrdinalIgnoreCase) ||
                fallback && !HasRange(operation, group))
                yield return (group * 100, group * 100 + 99);
    }

    /// <summary>Finds the statuses that override a range or default reader.</summary>
    /// <param name="operation">The operation owning all declarations.</param>
    /// <param name="first">The lowest status matched by the reader.</param>
    /// <param name="last">The highest status matched by the reader.</param>
    /// <returns>Explicitly declared statuses to reject individually.</returns>
    public static IEnumerable<int> Overrides(IrOperation operation, int first, int last)
    {
        foreach (var response in operation.Responses)
            if (int.TryParse(response.StatusCode, out var code) && code >= first && code <= last)
                yield return code;
    }

    /// <summary>Checks whether the operation already covers a complete class of statuses.</summary>
    /// <param name="operation">The operation declaring the responses.</param>
    /// <param name="group">The hundreds digit of the HTTP status code.</param>
    /// <returns>True when a wildcard shadows the default for this group.</returns>
    private static bool HasRange(IrOperation operation, int group) =>
        operation.Responses.Any(r => r.StatusCode.Equals($"{group}XX", StringComparison.OrdinalIgnoreCase));
}
