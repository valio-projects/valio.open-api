using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Builds response decoding that respects protocol and documented no-body responses.</summary>
public static class TypeScriptResponseBody
{
    /// <summary>Decodes declared responses and preserves an undocumented non-JSON HTTP error.</summary>
    /// <param name="operation">The operation whose documented statuses determine how the body is read.</param>
    /// <param name="response">The native Response expression from the fetch transport.</param>
    /// <param name="decoder">The existing JSON decoder, including the exact-number variant when enabled.</param>
    /// <returns>A bodyless, text, or JSON expression selected from the response contract.</returns>
    internal static ExpressionNode ReadFetch(IrOperation operation, ExpressionNode response, ExpressionNode decoder)
    {
        var status = new MemberAccessExpressionNode(response, new IdentifierNode("status"));
        ExpressionNode? textCondition = null;
        foreach (var variant in operation.Responses)
        {
            if (!int.TryParse(variant.StatusCode, out _))
                continue;

            var matches = TypeScriptResponseMedia.StatusMatches(status, variant.StatusCode);
            if (variant.ContentTypes.Count == 1 && string.Equals(variant.ContentTypes[0], "text/plain", StringComparison.OrdinalIgnoreCase)
                && variant.Type is { } type && IrTypeQueries.UnwrapNullableOptional(type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String })
            {
                textCondition = Or(textCondition, matches);
                continue;
            }

            foreach (var media in TypeScriptResponseMedia.Alternatives(operation, variant).Where(TypeScriptResponseMedia.IsPlainText))
                textCondition = Or(textCondition, new BinaryExpressionNode(matches, BinaryOperator.LogicalAnd, TypeScriptResponseMedia.Matches(media.Name)));
        }

        var undocumentedFailure = UndocumentedFailure(operation, response, status);
        var contentType = Call(Member(Member(response, "headers"), "get"), Str("content-type"));
        var headerValue = new BinaryExpressionNode(contentType, BinaryOperator.NullishCoalescing, Str(string.Empty));
        var jsonMedia = new CallExpressionNode(Id("RegExp"),
            [Str("^(application/json|text/json|[^/;]+/[^;]+[+]json)( *;| *$)"), Str("i")], isNewExpression: true);
        var isJson = Call(Member(jsonMedia, "test"), headerValue);
        var isRawError = new BinaryExpressionNode(undocumentedFailure, BinaryOperator.LogicalAnd,
            new UnaryExpressionNode(UnaryOperator.LogicalNot, isJson));

        var textDecoder = new AwaitExpressionNode(Call(Member(response, "text")));
        decoder = new ConditionalExpressionNode(Or(textCondition, isRawError), textDecoder, decoder);

        var missingBody = new BinaryExpressionNode(Member(response, "body"), BinaryOperator.Equal,
            new LiteralExpressionNode(null, LiteralKind.Null));
        var emptyError = new BinaryExpressionNode(undocumentedFailure, BinaryOperator.LogicalAnd, missingBody);
        decoder = new ConditionalExpressionNode(emptyError, Id("undefined"), decoder);

        return Read(operation, status, decoder);
    }

    /// <summary>Recognizes an HTTP rejection that has no generated status-specific result branch.</summary>
    /// <param name="operation">The declared operation.</param>
    /// <param name="response">The native Fetch response.</param>
    /// <param name="status">Its received status.</param>
    /// <returns>A condition that leaves documented variants on their existing validation path.</returns>
    private static ExpressionNode UndocumentedFailure(IrOperation operation, ExpressionNode response, ExpressionNode status)
    {
        var notSuccessful = new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "ok"));
        var known = operation.Responses.Select(variant => variant.StatusCode)
            .Where(code => int.TryParse(code, out _)).Distinct(StringComparer.Ordinal)
            .Select(code => (ExpressionNode)new LiteralExpressionNode(int.Parse(code), LiteralKind.Number))
            .ToArray();
        if (known.Length == 0)
            return notSuccessful;

        var matches = Call(Member(new ArrayLiteralExpressionNode(known), "includes"), status);
        var undocumented = new UnaryExpressionNode(UnaryOperator.LogicalNot, matches);
        return new BinaryExpressionNode(notSuccessful, BinaryOperator.LogicalAnd, undocumented);
    }

    private static LiteralExpressionNode Str(string value) => new(value, LiteralKind.String);

    /// <summary>Appends a match to an optional condition that has not yet received its first branch.</summary>
    /// <param name="condition">The existing condition, if any.</param>
    /// <param name="match">The alternative condition.</param>
    /// <returns>The combined condition.</returns>
    private static ExpressionNode Or(ExpressionNode? condition, ExpressionNode match) =>
        condition is null ? match : new BinaryExpressionNode(condition, BinaryOperator.LogicalOr, match);

    /// <summary>Skips a response body decoder for HEAD, 204/205, and explicitly bodyless response variants.</summary>
    /// <param name="operation">The operation whose response contract determines decoding.</param>
    /// <param name="status">The received response status expression.</param>
    /// <param name="decoder">The body decoder expression, evaluated only when content is permitted.</param>
    /// <returns>The conditional decoded value, or undefined for HEAD.</returns>
    public static ExpressionNode Read(IrOperation operation, ExpressionNode status, ExpressionNode decoder)
    {
        var undefined = new IdentifierExpressionNode(new IdentifierNode("undefined"));
        if (string.Equals(operation.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            return undefined;

        var bodylessStatuses = new HashSet<int> { 204, 205 };
        foreach (var response in operation.Responses)
        {
            if (response.Type == null && int.TryParse(response.StatusCode, out var statusCode))
                bodylessStatuses.Add(statusCode);
        }

        ExpressionNode? condition = null;
        foreach (var statusCode in bodylessStatuses.Order())
        {
            var matches = new BinaryExpressionNode(status, BinaryOperator.Equal, new LiteralExpressionNode(statusCode, LiteralKind.Number));
            condition = condition == null ? matches : new BinaryExpressionNode(condition, BinaryOperator.LogicalOr, matches);
        }

        return new ConditionalExpressionNode(condition!, undefined, decoder);
    }
}
