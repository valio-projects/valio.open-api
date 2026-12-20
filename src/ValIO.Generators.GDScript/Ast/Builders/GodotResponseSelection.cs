using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Shares the rules for decoding a successful response and exposing its typed payload.</summary>
internal static class GodotResponseSelection
{
    /// <summary>Identifies JSON media types, including vendor types and charset parameters.</summary>
    /// <param name="media">The original media type.</param>
    /// <returns>Whether the transport parses this representation as JSON.</returns>
    public static bool IsJson(string media)
    {
        var mime = media.Split(';', 2)[0].Trim();
        return mime.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Chooses the first declared JSON schema, supporting older IR with only a primary schema.</summary>
    /// <param name="response">The status-specific response declaration.</param>
    /// <returns>The JSON schema, or null for a binary or empty representation.</returns>
    public static IrType? JsonType(IrResponse response) =>
        response.MediaTypes.Count > 0
            ? response.MediaTypes.FirstOrDefault(media => IsJson(media.Name))?.Type
            : response.ContentTypes.Count == 0 || response.ContentTypes.Any(IsJson) ? response.Type : null;

    /// <summary>Builds a success guard where explicit statuses take precedence over a 2XX range.</summary>
    /// <param name="operation">The operation declaring all status codes.</param>
    /// <param name="response">The status whose payload should be handled.</param>
    /// <param name="source">The transport response expression.</param>
    /// <returns>The status guard, or null for a non-success declaration.</returns>
    public static ExpressionNode? Condition(IrOperation operation, IrResponse response, ExpressionNode source)
    {
        var status = Member(source, "status");
        ExpressionNode condition = Member(source, "ok");
        if (int.TryParse(response.StatusCode, out var code) && code is >= 200 and < 300)
            return new BinaryExpressionNode(condition, BinaryOperator.LogicalAnd,
                new BinaryExpressionNode(status, BinaryOperator.Equal, Num(code)));

        var fallback = response.StatusCode.Equals("default", StringComparison.OrdinalIgnoreCase);
        if (fallback && HasRange(operation, 2) ||
            !fallback && !response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var exact in operation.Responses)
        {
            if (int.TryParse(exact.StatusCode, out var specific) && specific is >= 200 and < 300)
                condition = new BinaryExpressionNode(condition, BinaryOperator.LogicalAnd,
                    new BinaryExpressionNode(status, BinaryOperator.NotEqual, Num(specific)));
        }
        return condition;
    }

    /// <summary>Matches declared client and server errors, preferring exact statuses over ranges and ranges over default.</summary>
    /// <param name="operation">The operation owning the response declarations.</param>
    /// <param name="response">The declaration for the typed reader.</param>
    /// <returns>The error guard or null if no error status can reach this reader.</returns>
    public static ExpressionNode? ErrorCondition(IrOperation operation, IrResponse response)
    {
        var status = Id("status");
        if (int.TryParse(response.StatusCode, out var exact))
            return exact is >= 400 and < 600 ? new BinaryExpressionNode(status, BinaryOperator.Equal, Num(exact)) : null;

        ExpressionNode? match = null;
        foreach (var group in new[] { 4, 5 })
        {
            if (!response.StatusCode.Equals($"{group}XX", StringComparison.OrdinalIgnoreCase) &&
                (!response.StatusCode.Equals("default", StringComparison.OrdinalIgnoreCase) || HasRange(operation, group)))
                continue;

            ExpressionNode range = new BinaryExpressionNode(
                new BinaryExpressionNode(status, BinaryOperator.GreaterThanOrEqual, Num(group * 100)), BinaryOperator.LogicalAnd,
                new BinaryExpressionNode(status, BinaryOperator.LessThan, Num((group + 1) * 100)));
            foreach (var declared in operation.Responses)
                if (int.TryParse(declared.StatusCode, out var code) && code / 100 == group)
                    range = new BinaryExpressionNode(range, BinaryOperator.LogicalAnd,
                        new BinaryExpressionNode(status, BinaryOperator.NotEqual, Num(code)));
            match = match is null ? range : new BinaryExpressionNode(match, BinaryOperator.LogicalOr, range);
        }
        return match;
    }

    /// <summary>Checks whether the operation already covers a complete class of statuses.</summary>
    /// <param name="operation">The operation declaring the responses.</param>
    /// <param name="group">The hundreds digit of the HTTP status code.</param>
    /// <returns>True when a wildcard shadows the default for this group.</returns>
    private static bool HasRange(IrOperation operation, int group) =>
        operation.Responses.Any(r => r.StatusCode.Equals($"{group}XX", StringComparison.OrdinalIgnoreCase));
}
