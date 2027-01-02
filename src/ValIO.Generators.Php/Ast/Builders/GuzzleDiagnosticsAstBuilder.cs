using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;

namespace ValIO.Generators.Php.Ast.Builders;

/// <summary>Instruments the actual generated Guzzle operation and preserves the original response and failure.</summary>
internal static class GuzzleDiagnosticsAstBuilder
{
    /// <summary>Places diagnostics around validation, URI serialization and the native request.</summary>
    /// <param name="operation">The operation owning the static diagnostic metadata.</param>
    /// <param name="runtimeNamespace">The namespace containing the generated diagnostic helper.</param>
    /// <param name="occupied">The argument and local names already in use.</param>
    /// <param name="guards">The existing argument validation statements.</param>
    /// <param name="method">The HTTP method literal.</param>
    /// <param name="pathPreparation">The statements encoding path collection items before URI interpolation.</param>
    /// <param name="path">The original path interpolation expression.</param>
    /// <param name="optionsPreparation">The request option serialization statements.</param>
    /// <param name="requestOptions">The native request options when serialization supplies them.</param>
    /// <returns>The instrumented PHP operation body.</returns>
    internal static BlockNode BuildBody(
        IrOperation operation,
        string runtimeNamespace,
        HashSet<string> occupied,
        IReadOnlyList<StatementNode> guards,
        LiteralExpressionNode method,
        IReadOnlyList<StatementNode> pathPreparation,
        ExpressionNode path,
        IReadOnlyList<StatementNode> optionsPreparation,
        ExpressionNode? requestOptions)
    {
        var call = GuzzleClientAstBuilder.AllocateLocal("valioCall", occupied);
        var uri = GuzzleClientAstBuilder.AllocateLocal("valioUri", occupied);
        var reply = GuzzleClientAstBuilder.AllocateLocal("valioResponse", occupied);
        var cause = GuzzleClientAstBuilder.AllocateLocal("valioCause", occupied);
        var self = new IdentifierExpressionNode(new IdentifierNode("$this"));
        var observer = new MemberAccessExpressionNode(self, new IdentifierNode("onValioDiagnostic"));
        var client = new MemberAccessExpressionNode(self, new IdentifierNode("client"));
        var runtime = new IdentifierExpressionNode(new IdentifierNode($@"\{runtimeNamespace}\GuzzleCallDiagnostics"));
        var template = operation.Path.Split(['?', '#'], 2)[0];
        var createCall = new CallExpressionNode(runtime, [
            observer,
            new LiteralExpressionNode(operation.OriginalMethodName, LiteralKind.String),
            method,
            new LiteralExpressionNode(template, LiteralKind.String)
        ], isNewExpression: true);
        var diagnosticOptions = Invoke(call, "options", client);
        var options = requestOptions is null
            ? diagnosticOptions
            : new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode(@"\array_replace")),
                [requestOptions, diagnosticOptions]);
        var request = GuzzleClientAstBuilder.BuildRequest(method, Reference(uri), options);

        return new BlockNode([
            new VariableDeclarationStatementNode(call, initializer: createCall),
            new TryCatchStatementNode(new BlockNode([
                .. guards,
                new ExpressionStatementNode(Invoke(call, "serializing")),
                .. pathPreparation,
                new VariableDeclarationStatementNode(uri, initializer: path),
                .. optionsPreparation,
                new VariableDeclarationStatementNode(reply, initializer: request),
                new ExpressionStatementNode(Invoke(call, "receive", Reference(reply))),
                new ReturnStatementNode(Reference(reply))
            ]), [
                new CatchClauseNode(new BlockNode([
                    new ExpressionStatementNode(Invoke(call, "failure", Reference(cause))),
                    new ThrowStatementNode(Reference(cause))
                ]), exceptionVariable: cause)
            ])
        ]);
    }

    /// <summary>Creates a reference to a PHP local variable.</summary>
    /// <param name="name">The variable's unprefixed declaration name.</param>
    /// <returns>A PHP variable expression.</returns>
    private static IdentifierExpressionNode Reference(IdentifierNode name) =>
        new(new IdentifierNode("$" + name.Name));

    /// <summary>Creates a call to a phase method on the diagnostic helper.</summary>
    /// <param name="call">The diagnostic helper variable.</param>
    /// <param name="member">The runtime method name.</param>
    /// <param name="arguments">The expressions passed to the runtime method.</param>
    /// <returns>The helper member call as a PHP AST expression.</returns>
    private static CallExpressionNode Invoke(IdentifierNode call, string member, params ExpressionNode[] arguments) =>
        new(new MemberAccessExpressionNode(Reference(call), new IdentifierNode(member)), arguments);
}
