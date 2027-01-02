using ValIO.Core.IR;

namespace ValIO.Generators.Cpp.Services;

/// <summary>Validates the response selectors used by generated Unreal header and body checks.</summary>
internal static class UEResponseStatus
{
    /// <summary>Rejects selectors that cannot name an OpenAPI response or would overlap an equivalent selector.</summary>
    /// <param name="responses">The original declarations in specification order.</param>
    /// <exception cref="NotSupportedException">A response selector is invalid or duplicated.</exception>
    internal static void Validate(IReadOnlyList<IrResponse> responses)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < responses.Count; index++)
        {
            var status = responses[index].StatusCode;
            if (status != "default" && (status.Length != 3 || status[0] is < '1' or > '5'
                || !status.EndsWith("XX", StringComparison.OrdinalIgnoreCase)
                    && !(char.IsAsciiDigit(status[1]) && char.IsAsciiDigit(status[2]))))
                throw new NotSupportedException($"Unreal response declaration {index + 1} needs an exact HTTP status, a 1XX–5XX range, or 'default'.");
            if (!seen.Add(status))
                throw new NotSupportedException($"Unreal response declaration {index + 1} duplicates an earlier HTTP status selector.");
        }
    }

    /// <summary>Identifies declarations for statuses that can never carry response content.</summary>
    /// <param name="status">A validated OpenAPI response selector.</param>
    /// <returns>True when the entire declaration is bodyless by HTTP semantics.</returns>
    internal static bool IsBodyless(string status) => status is "204" or "205" or "304" || status.StartsWith('1');

    /// <summary>Determines whether an operation can receive content under the selected response declaration.</summary>
    /// <param name="operation">The operation whose HTTP method governs all of its responses.</param>
    /// <param name="response">The exact, range or fallback response declaration.</param>
    /// <returns>False for HEAD and for selectors that can only match bodyless statuses.</returns>
    internal static bool CanHaveBody(IrOperation operation, IrResponse response) =>
        !operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase) && !IsBodyless(response.StatusCode);

    /// <summary>Identifies selectors that cover both body-bearing and bodyless statuses.</summary>
    /// <param name="status">A validated OpenAPI response selector.</param>
    /// <returns>True when the received status must be checked before processing content.</returns>
    internal static bool RequiresBodyStatusCheck(string status) => status == "default"
        || status.Equals("2XX", StringComparison.OrdinalIgnoreCase) || status.Equals("3XX", StringComparison.OrdinalIgnoreCase);
}
