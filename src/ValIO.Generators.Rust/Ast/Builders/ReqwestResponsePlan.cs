using System.Globalization;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;

namespace ValIO.Generators.Rust.Ast.Builders;

/// <summary>Separates body-bearing and empty HTTP successes before Rust signatures and decoders are built.</summary>
internal sealed class ReqwestResponsePlan
{
    /// <summary>Gets the schema used by the typed reader.</summary>
    /// <value>The first body-bearing exact success in status order, or the applicable fallback schema.</value>
    internal IrType? Payload { get; }

    /// <summary>Gets the statuses that override the fallback's presence rule.</summary>
    /// <value>Exact payload codes for an empty range, otherwise exact bodyless codes.</value>
    internal IReadOnlyList<int> Overrides { get; } = [];

    /// <summary>Gets whether only explicit payload statuses within a success range can carry content.</summary>
    /// <value>True when the declared 2XX range has no body schema.</value>
    internal bool EmptyRange { get; }

    /// <summary>Gets whether the return type needs an outer Option for missing HTTP content.</summary>
    /// <value>True when both a decoded value and an empty response are possible.</value>
    internal bool Optional => Overrides.Count > 0;

    /// <summary>Resolves exact responses first and leaves a default error schema out of a declared success contract.</summary>
    /// <param name="operation">The normalized operation with its original method and response selectors.</param>
    internal ReqwestResponsePlan(IrOperation operation)
    {
        if (operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return;

        var exact = operation.Responses
            .Where(response => int.TryParse(response.StatusCode, NumberStyles.None, CultureInfo.InvariantCulture,
                out var code) && code is >= 200 and < 300)
            .OrderBy(response => response.StatusCode, StringComparer.Ordinal)
            .ToArray();
        var range = operation.Responses.FirstOrDefault(response => response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        if (range is null && exact.Length == 0)
            range = operation.Responses.FirstOrDefault(response => response.StatusCode == "default");

        Payload = exact.FirstOrDefault(HasPayload)?.Type ?? (range is not null && HasPayload(range) ? range.Type : null);
        if (Payload is null)
            return;

        EmptyRange = range is not null && !HasPayload(range);
        var codes = exact.Where(response => HasPayload(response) == EmptyRange)
            .Select(response => int.Parse(response.StatusCode, CultureInfo.InvariantCulture)).ToList();
        if (range is not null && !EmptyRange)
            codes.AddRange([204, 205]);
        Overrides = codes.Distinct().Order().ToArray();
    }

    /// <summary>Recognizes schemas that can actually produce an HTTP response representation.</summary>
    /// <param name="response">An exact or fallback success contract.</param>
    /// <returns>False for empty declarations and statuses forbidding a body.</returns>
    private static bool HasPayload(IrResponse response) => response.StatusCode is not ("204" or "205") &&
        response.Type is not (null or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void });
}
