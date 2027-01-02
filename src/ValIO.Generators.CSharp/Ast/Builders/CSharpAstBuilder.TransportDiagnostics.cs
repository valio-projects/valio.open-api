using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;

namespace ValIO.Generators.CSharp.Ast.Builders;

/// <summary>Instruments generated HTTP operations at their actual validation, dispatch and response boundaries.</summary>
public partial class CSharpAstBuilder
{
    /// <summary>References the diagnostic state owned by this invocation, avoiding collisions with wire arguments.</summary>
    /// <param name="local">The method's local name allocator.</param>
    /// <param name="member">The runtime method used by a statement or response callback.</param>
    /// <returns>The method group on the per-call state.</returns>
    private static MemberAccessExpressionNode DiagnosticMember(Func<string, string> local, string member) =>
        new(new IdentifierExpressionNode(new IdentifierNode(local("valioCall"))), new IdentifierNode(member));

    /// <summary>Invokes a diagnostic method without modifying the transport expression's result.</summary>
    /// <param name="local">The method's local name allocator.</param>
    /// <param name="member">The runtime method name.</param>
    /// <param name="arguments">The typed arguments for this boundary.</param>
    /// <returns>An invocation on the operation-local state.</returns>
    private static CallExpressionNode DiagnosticCall(Func<string, string> local, string member, params ExpressionNode[] arguments) =>
        new(DiagnosticMember(local, member), arguments);

    /// <summary>Creates one failure boundary around all operation statements, including cancellation and disposal.</summary>
    /// <param name="operation">The original HTTP operation whose static metadata is safe to report.</param>
    /// <param name="local">The method's local name allocator.</param>
    /// <param name="body">The generated method implementation.</param>
    /// <returns>The original block when disabled, otherwise the diagnostic scope and the guarded implementation.</returns>
    private BlockNode WithTransportDiagnostics(IrOperation operation, Func<string, string> local, BlockNode body)
    {
        if (!_options.TransportDiagnostics)
            return body;

        var call = new VariableDeclarationStatementNode(new IdentifierNode(local("valioCall")), initializer:
            new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("ValioCall")), [
                ValidationString(operation.OriginalMethodName),
                ValidationString(operation.HttpMethod.ToUpperInvariant()),
                ValidationString(operation.Path.Split(['?', '#'], 2)[0]),
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this")),
                    new IdentifierNode("OnValioDiagnostic"))
            ], isNewExpression: true));
        var catches = new List<CatchClauseNode>();
        var error = new IdentifierExpressionNode(new IdentifierNode(local("valioError")));
        if (_options.DetailedValidation)
        {
            var firstIssue = new IndexAccessExpressionNode(
                new MemberAccessExpressionNode(error, new IdentifierNode("Issues")), new LiteralExpressionNode("0", LiteralKind.Number));
            var failure = DiagnosticCall(local, "ValidationFailure", error,
                new MemberAccessExpressionNode(error, new IdentifierNode("StatusCode")),
                new MemberAccessExpressionNode(firstIssue, new IdentifierNode("Code")));
            catches.Add(new CatchClauseNode(new BlockNode([new ThrowStatementNode(failure)]),
                BuildSimpleType("ApiValidationException"), error.Identifier));
        }

        var classified = DiagnosticCall(local, "Failure", error, new IdentifierExpressionNode(new IdentifierNode("cancellationToken")));
        catches.Add(new CatchClauseNode(new BlockNode([new ThrowStatementNode(classified)]), BuildSimpleType("Exception"), error.Identifier));
        return new BlockNode([call, new TryCatchStatementNode(body, catches)]);
    }
}
