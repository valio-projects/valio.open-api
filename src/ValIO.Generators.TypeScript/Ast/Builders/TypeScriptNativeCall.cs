using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Shares the HTTP send and receive boundaries of generated native clients.</summary>
internal static class TypeScriptNativeCall
{
    /// <summary>Keeps diagnostics separate from the native options, signal and configured client.</summary>
    /// <returns>The optional final argument for an instrumented operation.</returns>
    internal static ParameterDeclarationNode CallOptions() =>
        new(new IdentifierNode("callOptions"), TypeScriptCallDiagnostics.OptionsType(), isRequired: false);

    /// <summary>Evaluates inline options before dispatch so serialization failures precede the send event.</summary>
    /// <param name="statements">The operation body receiving the options declaration.</param>
    /// <param name="options">The options normally passed inline to Got or ofetch.</param>
    /// <returns>The options reference, with literal types preserved for native overload resolution.</returns>
    internal static ExpressionNode BindOptions(List<StatementNode> statements, ObjectLiteralExpressionNode options)
    {
        statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("requestOptions"),
            initializer: new ObjectLiteralExpressionNode(options.Properties, preferMultilineFormat: true, asConstAssertion: true)));
        return Id("requestOptions");
    }

    /// <summary>References the serialized headers only when the inferred options type declares them.</summary>
    /// <param name="options">The native request options literal.</param>
    /// <returns>The header expression or no argument for a headerless operation.</returns>
    internal static ExpressionNode? Headers(ObjectLiteralExpressionNode options) =>
        options.Properties.Any(property => property.Name.Name == "headers") ? Member(Id("requestOptions"), "headers") : null;

    /// <summary>Awaits the native client once, retaining status metadata even on bodyless operations.</summary>
    /// <param name="statements">The operation statements receiving the native request.</param>
    /// <param name="request">The configured client invocation.</param>
    /// <param name="hasResultType">Whether the operation decodes a response body.</param>
    /// <param name="diagnostics">Whether to emit per-call events and phase transitions.</param>
    /// <param name="statusMember">The HTTP status property on the native response.</param>
    /// <param name="headers">The outgoing headers, when the request declares them.</param>
    /// <param name="signal">The native option's effective abort signal when it can override the operation argument.</param>
    internal static void Dispatch(List<StatementNode> statements, ExpressionNode request, bool hasResultType,
        bool diagnostics, string statusMember, ExpressionNode? headers, ExpressionNode? signal = null)
    {
        if (diagnostics)
            statements.Add(TypeScriptCallDiagnostics.Mark("sending", headers ?? Id("undefined"), signal ?? Id("signal")));
        var pending = new AwaitExpressionNode(request);
        if (!hasResultType && !diagnostics)
        {
            statements.Add(new ExpressionStatementNode(pending));
            return;
        }

        statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("response"), initializer: pending));
        if (diagnostics)
        {
            statements.Add(TypeScriptCallDiagnostics.Mark("received", Member(Id("response"), statusMember), Member(Id("response"), "headers")));
            statements.Add(TypeScriptCallDiagnostics.Mark(hasResultType ? "reading" : "decoded"));
        }
    }

    /// <summary>Finishes decoding before a status-specific schema can reject the response.</summary>
    /// <param name="statements">The operation statements preceding status dispatch.</param>
    /// <param name="data">The already decoded payload.</param>
    /// <param name="validation">Whether response schemas are enabled.</param>
    internal static void Decoded(List<StatementNode> statements, ExpressionNode data, bool validation)
    {
        statements.Add(TypeScriptCallDiagnostics.Mark("decoded", data));
        if (validation)
            statements.Add(TypeScriptCallDiagnostics.Mark("validating"));
    }
}
