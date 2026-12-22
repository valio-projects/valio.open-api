using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;

namespace ValIO.Generators.TypeScript.TanStackQuery.Ast.Builders;

/// <summary>Builds an opt-in query boundary that keeps upstream failure payloads out of query state.</summary>
/// <remarks>
/// Generated transport operations are asynchronous. Separate promise fulfillment and rejection handlers
/// discard upstream exceptions while preserving a successful result and the caller's cancellation reason.
/// The emitted failure contains only a checked-in message and an HTTP status, or zero for transport failures.
/// </remarks>
public static class TanStackQueryErrorPolicyBuilder
{
    /// <summary>Builds the body of an asynchronous generated query function with a fixed safe failure message.</summary>
    /// <param name="clientCall">The asynchronous generated transport invocation to await.</param>
    /// <param name="message">The validated, nonempty application-owned failure message.</param>
    /// <param name="finishCall">An optional projection applied after checking the original HTTP status.</param>
    /// <param name="detailedValidation">Whether to preserve trusted diagnostics behind the fixed query message.</param>
    /// <returns>A query-function body that retains no original exception, response body, request, or configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clientCall"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="message"/> is null, empty, or whitespace.</exception>
    public static BlockNode BuildBody(ExpressionNode clientCall, string message, Func<ExpressionNode, ExpressionNode>? finishCall = null,
        bool detailedValidation = false)
    {
        ArgumentNullException.ThrowIfNull(clientCall);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        var fulfilled = new ArrowFunctionExpressionNode(
            [new ParameterDeclarationNode(new IdentifierNode("response"), type: null)],
            new BlockNode([
                BuildObservedCancellation(),
                new IfStatementNode(
                    new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(Id("response"), "isSuccessful")),
                    new BlockNode([new ThrowStatementNode(BuildSafeError(message, Member(Id("response"), "status")))])),
                new ReturnStatementNode(Id("response")),
            ]));
        var rejected = new ArrowFunctionExpressionNode(detailedValidation ? [new(new("error"), type: null)] : [], new BlockNode([
            BuildObservedCancellation(),
            new ThrowStatementNode(detailedValidation
                ? new CallExpressionNode(Id("valioQueryFailure"), [Id("error"), new LiteralExpressionNode(message, LiteralKind.String)])
                : BuildSafeError(message, new LiteralExpressionNode(0, LiteralKind.Number))),
        ]));
        var handled = new CallExpressionNode(Member(clientCall, "then"), [fulfilled, rejected]);
        return new BlockNode([new ReturnStatementNode(new AwaitExpressionNode(finishCall?.Invoke(handled) ?? handled))]);
    }

    /// <summary>Preserves cancellation observed before handling either fulfillment or rejection.</summary>
    /// <returns>A guard that rethrows only the caller-owned signal reason.</returns>
    private static IfStatementNode BuildObservedCancellation()
    {
        var signal = Member(Id("context"), "signal");
        return new IfStatementNode(Member(signal, "aborted"), new BlockNode([
            new ThrowStatementNode(Member(signal, "reason")),
        ]));
    }

    /// <summary>Creates a fresh ordinary error without retaining the original failure object or payload.</summary>
    /// <param name="message">The fixed application-owned message.</param>
    /// <param name="status">The HTTP status expression, or zero for a transport or validation failure.</param>
    /// <returns>An error carrying a numeric status and no upstream response, request, configuration, or cause.</returns>
    private static ExpressionNode BuildSafeError(string message, ExpressionNode status) => new CallExpressionNode(
        Member(Id("Object"), "assign"),
        [
            new CallExpressionNode(Id("Error"), [new LiteralExpressionNode(message, LiteralKind.String)], isNewExpression: true),
            new ObjectLiteralExpressionNode([new PropertyAssignmentNode(new IdentifierNode("status"), status)]),
        ]);

    /// <summary>Builds an identifier expression for a known generated local or standard JavaScript binding.</summary>
    /// <param name="name">The fixed identifier name.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Builds a direct member access on an existing expression.</summary>
    /// <param name="source">The object expression.</param>
    /// <param name="name">The fixed member name.</param>
    /// <returns>The member-access expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode source, string name) => new(source, new IdentifierNode(name));
}
