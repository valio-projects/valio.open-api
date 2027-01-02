using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>
/// Builds the query-string parameters of a request for transports that need explicit
/// <see cref="System.Collections.Specialized.NameValueCollection">URLSearchParams</see> builder with a presence
/// check per optional parameter.
/// </summary>
/// <remarks>
/// This centralizes the query-string generation that both the fetch and Next.js transports need, replacing an
/// earlier inline template-literal concatenation (which appended <c>name=undefined</c> for absent optional params
/// and hand-rolled <c>encodeURIComponent</c>). The emitted shape is:
/// <code>
/// const query = new URLSearchParams();
/// query.set("required", String(source.required));
/// if (source.optional !== undefined) query.set("optional", String(source.optional));
/// for (const item of source.ids ?? []) query.append("ids", String(item));
/// const url = path + (query.size &gt; 0 ? `?${query}` : "");
/// </code>
/// <c>URLSearchParams</c> performs the percent-encoding. Form arrays with the default <c>explode: true</c>
/// repeat the parameter name for every value. Form arrays with <c>explode: false</c> keep a single comma-delimited
/// value. Each URLSearchParams key uses
/// <see cref="IrParameter.OriginalName"/>, while its value access uses the sanitized
/// <see cref="IrParameter.Name"/>.
/// </remarks>
/// <seealso cref="TypeScriptRequestPath"/>
public static class TypeScriptQueryString
{
    /// <summary>Detects query contracts that cannot be represented by a native scalar option dictionary.</summary>
    /// <param name="operation">The endpoint and its declared HTTP parameters.</param>
    /// <returns>True when the URL must preserve existing URI components or control query expansion.</returns>
    internal static bool RequiresInlineQuery(IrOperation operation) =>
        operation.Path.Contains('?') || operation.Path.Contains('#') ||
        operation.QueryParameters.Any(parameter => IsFormArray(parameter) || parameter.Style == IrParameterStyle.DeepObject);

    /// <summary>Builds a native URL and consumes query arguments only when the URL owns their serialization.</summary>
    /// <param name="operation">The endpoint whose parameter wire names are preserved.</param>
    /// <param name="sources">The active request values. A consumed query must not also be passed as a native option.</param>
    /// <param name="statements">The operation body receiving the query construction statements.</param>
    /// <returns>The encoded path, optionally including the serialized query.</returns>
    internal static ExpressionNode BuildNativeUrl(IrOperation operation, TypeScriptParameterSources sources,
        List<StatementNode> statements)
    {
        var path = TypeScriptRequestPath.BuildUrl(operation, sources.RouteSource);
        if (sources.QuerySource == null || !RequiresInlineQuery(operation))
            return path;

        var url = AppendQueryToUrl(operation, path, sources.QuerySource, sources.QuerySourceMayBeUndefined, statements);
        sources.QuerySource = null;
        return url;
    }

    /// <summary>
    /// Appends the query-string build for <paramref name="operation"/> to <paramref name="statements"/> and returns
    /// the full request-URL expression (<paramref name="urlExpr"/> plus the conditional <c>?query</c> tail).
    /// </summary>
    /// <param name="operation">The IR operation whose query parameters are folded into the URL.</param>
    /// <param name="urlExpr">The already-built path URL expression (literal or template literal).</param>
    /// <param name="querySource">
    /// The query object the parameter values are read from (e.g. <c>params.query</c>, <c>params</c>, or a validated
    /// <c>parsedQuery</c>), or <see langword="null"/> when the operation has no query source.
    /// </param>
    /// <param name="queryMayBeUndefined">
    /// Whether <paramref name="querySource"/> itself may be <c>undefined</c> at runtime; when <see langword="true"/>
    /// per-parameter access uses optional chaining.
    /// </param>
    /// <param name="statements">The function-body statement list the URLSearchParams build is appended to.</param>
    /// <returns>
    /// The full URL expression. When the operation has no query parameters (or no source) this is
    /// <paramref name="urlExpr"/> unchanged and no statements are appended.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="operation"/>, <paramref name="urlExpr"/> or <paramref name="statements"/> is <see langword="null"/>.</exception>
    public static ExpressionNode AppendQueryToUrl(
        IrOperation operation,
        ExpressionNode urlExpr,
        ExpressionNode? querySource,
        bool queryMayBeUndefined,
        List<StatementNode> statements)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(urlExpr);
        ArgumentNullException.ThrowIfNull(statements);

        if (operation.QueryParameters.Count == 0 || querySource == null)
            return urlExpr;

        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("query"),
            type: null,
            initializer: new CallExpressionNode(Id("URLSearchParams"), ImmutableList<ExpressionNode>.Empty, isNewExpression: true)));

        foreach (var parameter in operation.QueryParameters)
        {
            var access = TypeScriptRequestPath.BuildParameterAccess(querySource, parameter.Name, queryMayBeUndefined);
            if (parameter.Style == IrParameterStyle.DeepObject)
            {
                var source = new BinaryExpressionNode(access, BinaryOperator.NullishCoalescing, new ObjectLiteralExpressionNode([]));
                var entries = new CallExpressionNode(Member(Id("Object"), "entries"), [source]);
                var key = new TemplateLiteralExpressionNode([
                    new TemplateLiteralPart(parameter.OriginalName + "["),
                    new TemplateLiteralPart(new IndexAccessExpressionNode(Id("entry"), Num(0))),
                    new TemplateLiteralPart("]")
                ]);
                var value = new IndexAccessExpressionNode(Id("entry"), Num(1));
                statements.Add(new ForEachStatementNode(new IdentifierNode("entry"), entries, new BlockNode([
                    new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.NotEqual, Id("undefined")),
                        new BlockNode([WriteValue("append", key, value)]))
                ])));
                continue;
            }

            if (IsFormArray(parameter))
            {
                if (parameter.Explode == false)
                {
                    var length = new MemberAccessExpressionNode(access, new IdentifierNode("length"), useOptionalChaining: true);
                    statements.Add(new IfStatementNode(length, new BlockNode([WriteValue("set", Str(parameter.OriginalName), access)])));
                }
                else
                {
                    var items = new BinaryExpressionNode(access, BinaryOperator.NullishCoalescing, new ArrayLiteralExpressionNode([]));
                    statements.Add(new ForEachStatementNode(new IdentifierNode("item"), items,
                        new BlockNode([WriteValue("append", Str(parameter.OriginalName), Id("item"))])));
                }
                continue;
            }

            var setCall = WriteValue("set", Str(parameter.OriginalName), access);
            if (!queryMayBeUndefined && !TypeScriptParameterModel.IsOptional(parameter))
                statements.Add(setCall);
            else
                statements.Add(new IfStatementNode(
                    new BinaryExpressionNode(access, BinaryOperator.NotEqual, Id("undefined")),
                    new BlockNode(ImmutableList.Create<StatementNode>(setCall))));
        }
        statements.Add(new BlankLineStatementNode());

        var hash = operation.Path.IndexOf('#');
        var beforeFragment = hash < 0 ? operation.Path : operation.Path[..hash];
        var separator = !beforeFragment.Contains('?') ? "?"
            : beforeFragment.EndsWith('?') || beforeFragment.EndsWith('&') ? string.Empty : "&";
        var queryTail = new ConditionalExpressionNode(
            new BinaryExpressionNode(Member(Id("query"), "size"), BinaryOperator.GreaterThan, Num(0)),
            new TemplateLiteralExpressionNode([new TemplateLiteralPart(separator), new TemplateLiteralPart(Id("query"))]),
            Str(string.Empty));
        if (hash >= 0)
            return new CallExpressionNode(Member(urlExpr, "replace"), [Str("#"), new BinaryExpressionNode(queryTail, BinaryOperator.Add, Str("#"))]);
        return new BinaryExpressionNode(urlExpr, BinaryOperator.Add, queryTail);
    }

    /// <summary>Identifies a query array whose wire format is determined by OpenAPI form expansion.</summary>
    /// <param name="parameter">The query parameter to inspect.</param>
    /// <returns>Whether the parameter is an array with explicit or default form style.</returns>
    internal static bool IsFormArray(IrParameter parameter) =>
        (parameter.Style ?? IrParameterStyle.Form) == IrParameterStyle.Form
        && IrTypeQueries.UnwrapNullableOptional(parameter.Type) is IrArrayType;

    /// <summary>Writes a query value under its original OpenAPI parameter name.</summary>
    /// <param name="method">The URLSearchParams method to use for a single or repeated value.</param>
    /// <param name="name">The parameter name on the wire.</param>
    /// <param name="value">The TypeScript expression containing the value to encode.</param>
    /// <returns>The statement writing the stringified value.</returns>
    private static ExpressionStatementNode WriteValue(string method, ExpressionNode name, ExpressionNode value) => new(
        new CallExpressionNode(Member(Id("query"), method),
            [name, new CallExpressionNode(Id("String"), [value])]));

    /// <summary>Builds an identifier expression.</summary>
    /// <param name="name">The identifier name.</param>
    /// <returns>The identifier expression node.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Builds a plain member-access expression <c>source.member</c>.</summary>
    /// <param name="source">The object expression.</param>
    /// <param name="member">The member name.</param>
    /// <returns>The member-access expression node.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode source, string member) =>
        new(source, new IdentifierNode(member));

    /// <summary>Builds a string literal expression.</summary>
    /// <param name="value">The literal string value.</param>
    /// <returns>The string literal expression node.</returns>
    private static LiteralExpressionNode Str(string value) => new(value, LiteralKind.String);

    /// <summary>Builds a numeric literal expression.</summary>
    /// <param name="value">The literal integer value.</param>
    /// <returns>The numeric literal expression node.</returns>
    private static LiteralExpressionNode Num(int value) => new(value, LiteralKind.Number);
}
