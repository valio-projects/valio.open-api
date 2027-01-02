using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Options;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Builds a per-invocation diagnostic boundary shared by all TypeScript transports.</summary>
internal static class TypeScriptCallDiagnostics
{
    /// <summary>Extensionless path of the transport-neutral runtime relative to the generated output root.</summary>
    internal const string ModulePath = "runtime/call-diagnostics";

    /// <summary>Declares value and type imports separately for verbatim module syntax.</summary>
    /// <param name="module">Import path relative to the current operation or service.</param>
    /// <param name="stripObserver">Whether this client merges native options with the diagnostic observer.</param>
    /// <returns>Imports required by this transport.</returns>
    internal static IEnumerable<ImportNode> Imports(string module, bool stripObserver = false)
    {
        var names = new List<IdentifierNode> { new("createValioCall") };
        if (stripObserver)
            names.Add(new("withoutValioDiagnostic"));
        yield return new ImportNode(names, module, ImportKind.Named);
        yield return new ImportNode([new IdentifierNode("ValioCallOptions")], module, ImportKind.Named, isTypeOnly: true);
    }

    /// <summary>References the public observer option without exposing native request objects.</summary>
    /// <returns>The imported diagnostic options type.</returns>
    internal static TypeNode OptionsType() => new SimpleTypeNode(new("ValioCallOptions"));

    /// <summary>Removes the diagnostic observer before spreading the remaining native options.</summary>
    /// <param name="options">The options expression before passing it to the native client.</param>
    /// <returns>A call that retains the ownership and optionality of the argument.</returns>
    internal static ExpressionNode StripObserver(ExpressionNode options) => Call(Id("withoutValioDiagnostic"), options);

    /// <summary>Marks an observable step without injecting raw TypeScript into generated functions.</summary>
    /// <param name="method">An internal method from the shared call contract.</param>
    /// <param name="arguments">Optional status, headers or input to the metadata reader.</param>
    /// <returns>The method call as a standalone statement.</returns>
    internal static ExpressionStatementNode Mark(string method, params ExpressionNode[] arguments) =>
        new(Call(Member(Id("valioCall"), method), arguments));

    /// <summary>Constructs the per-attempt state outside the guarded body, once per call or RxJS subscription.</summary>
    /// <param name="operation">Operation with a stable ID and path template.</param>
    /// <param name="transport">A normalized transport name.</param>
    /// <param name="optionsName">The parameter carrying the observer callback.</param>
    /// <returns>The local state declaration.</returns>
    internal static VariableDeclarationStatementNode Start(IrOperation operation, string transport, string optionsName = "options")
    {
        var axios = transport == TypeScriptOptionIds.Transport.Axios;
        var factory = Id(axios ? "createValioAxiosCall" : "createValioCall");
        var arguments = new List<ExpressionNode>();
        if (!axios)
            arguments.Add(new LiteralExpressionNode(transport, LiteralKind.String));
        arguments.Add(new LiteralExpressionNode(operation.OriginalMethodName, LiteralKind.String));
        arguments.Add(new LiteralExpressionNode(operation.HttpMethod.ToUpperInvariant(), LiteralKind.String));
        arguments.Add(new LiteralExpressionNode(operation.Path, LiteralKind.String));
        arguments.Add(new MemberAccessExpressionNode(Id(optionsName), new("onValioDiagnostic"), useOptionalChaining: true));
        return new VariableDeclarationStatementNode(new("valioCall"), initializer: new CallExpressionNode(factory, arguments));
    }

    /// <summary>Preserves the original return paths and classifies only exceptions escaping the operation.</summary>
    /// <param name="operation">The unexpanded OpenAPI contract.</param>
    /// <param name="transport">A stable transport identifier.</param>
    /// <param name="body">The generated statements for an individual call.</param>
    /// <param name="optionsName">The parameter carrying the observer callback.</param>
    /// <returns>The local state followed by a guarded block and a typed failure path.</returns>
    internal static BlockNode Guard(IrOperation operation, string transport, BlockNode body, string optionsName = "options")
    {
        var failure = new ThrowStatementNode(Call(Member(Id("valioCall"), "failure"), Id("cause")));
        var guarded = new TryCatchStatementNode(body, [
            new CatchClauseNode(new BlockNode([failure]), exceptionVariable: new IdentifierNode("cause"))
        ]);
        return new BlockNode([Start(operation, transport, optionsName), guarded]);
    }
}
