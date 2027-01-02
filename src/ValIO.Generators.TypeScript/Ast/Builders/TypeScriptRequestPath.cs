using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>
/// Builds the request-URL expression for an operation by substituting <c>{name}</c> path placeholders with the
/// corresponding route-parameter access expressions from a <see cref="TypeScriptParameterModel"/>.
/// </summary>
/// <remarks>
/// All HTTP transports encode scalar values and array elements before applying simple, label or matrix delimiters.
/// The final path is checked after interpolation because adjacent values may form a dot segment together.
/// Placeholder matching uses <see cref="IrParameter.OriginalName"/> because sanitizing characters such
/// as dots or hyphens changes the TypeScript member name, while the path template remains an OpenAPI wire value.
/// Matching prefers exact OpenAPI parameter identity and replaces repeated occurrences. A unique case-insensitive
/// match supports documents whose path token casing differs from the parameter declaration. Ambiguous matches
/// remain literal so distinct wire names cannot be silently conflated.
/// </remarks>
/// <seealso cref="TypeScriptParameterModel"/>
public static class TypeScriptRequestPath
{
    /// <summary>
    /// Builds the URL expression for <paramref name="operation"/> using <paramref name="model"/> for route access.
    /// </summary>
    /// <param name="operation">The IR operation whose <see cref="IrOperation.Path"/> is templated.</param>
    /// <param name="model">The parameter model providing route-parameter access expressions.</param>
    /// <returns>
    /// A <see cref="LiteralExpressionNode"/> for a static path or a guarded template expression for a dynamic path.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="operation"/> or <paramref name="model"/> is <see langword="null"/>.</exception>
    public static ExpressionNode BuildUrl(IrOperation operation, TypeScriptParameterModel model)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(model);

        if (operation.PathParameters.Count == 0 || !model.HasRoute)
            return new LiteralExpressionNode(operation.Path, LiteralKind.String);

        return BuildUrlWithAccess(operation, parameter => model.RouteAccess(parameter.Name));
    }

    /// <summary>
    /// Builds the URL expression from an explicit <paramref name="routeSource"/> object expression rather than the
    /// parameter model, so a transport that has rebound its route source (e.g. to a validated <c>parsedRoute</c>)
    /// templates the path against that rebound source.
    /// </summary>
    /// <param name="operation">The IR operation whose <see cref="IrOperation.Path"/> is templated.</param>
    /// <param name="routeSource">
    /// The route object the placeholders resolve against (e.g. <c>params.route</c>, <c>params</c>, or a validated
    /// <c>parsedRoute</c>), or <see langword="null"/> when the operation has no route source.
    /// </param>
    /// <returns>
    /// A <see cref="LiteralExpressionNode"/> when the path has no substitutable placeholders (or no route source),
    /// otherwise a guarded template interleaving literal fragments with per-parameter
    /// access built by <see cref="BuildParameterAccess"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="operation"/> is <see langword="null"/>.</exception>
    /// <seealso cref="BuildParameterAccess"/>
    public static ExpressionNode BuildUrl(IrOperation operation, ExpressionNode? routeSource)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (operation.PathParameters.Count == 0 || routeSource == null)
            return new LiteralExpressionNode(operation.Path, LiteralKind.String);

        return BuildUrlWithAccess(operation, parameter => BuildParameterAccess(routeSource, parameter.Name, mayBeUndefined: false));
    }

    /// <summary>Substitutes encoded path tokens in template order through a shared value-access strategy.</summary>
    /// <param name="operation">The operation with original wire parameter names.</param>
    /// <param name="access">Creates the expression for each matching token.</param>
    /// <returns>A path literal or guarded template that preserves unmatched text and repeated tokens.</returns>
    /// <exception cref="ArgumentNullException">The operation or value-access strategy is null.</exception>
    public static ExpressionNode BuildUrlWithAccess(IrOperation operation, Func<IrParameter, ExpressionNode> access)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(access);
        var parts = new List<TemplateLiteralPart>();
        var literalStart = 0;
        var cursor = 0;
        while (cursor < operation.Path.Length)
        {
            var open = operation.Path.IndexOf('{', cursor);
            if (open < 0)
                break;
            var close = operation.Path.IndexOf('}', open + 1);
            if (close < 0)
                break;
            cursor = close + 1;
            var name = operation.Path[(open + 1)..close];
            var parameter = ResolveParameter(operation.PathParameters, name);
            if (parameter == null)
                continue;
            if (open > literalStart)
                parts.Add(new TemplateLiteralPart(operation.Path[literalStart..open]));
            var prefix = PathPrefix(parameter);
            if (prefix.Length != 0)
                parts.Add(new TemplateLiteralPart(prefix));
            parts.Add(new TemplateLiteralPart(EncodeParameter(parameter, access(parameter), prefix)));
            literalStart = cursor;
        }

        if (parts.Count == 0)
            return new LiteralExpressionNode(operation.Path, LiteralKind.String);
        if (literalStart < operation.Path.Length)
            parts.Add(new TemplateLiteralPart(operation.Path[literalStart..]));
        return GuardPath(new TemplateLiteralExpressionNode(parts));
    }

    /// <summary>Builds the structural prefix of a path argument, independent of the application property name.</summary>
    /// <param name="parameter">The parameter with its original wire name and OpenAPI serialization style.</param>
    /// <returns>An empty string, a label dot or the encoded matrix key.</returns>
    /// <exception cref="NotSupportedException">The declaration uses a query or header style in a path.</exception>
    private static string PathPrefix(IrParameter parameter) => parameter.Style switch
    {
        null or IrParameterStyle.Simple => "",
        IrParameterStyle.Label => ".",
        IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
        _ => throw new NotSupportedException(
            $"TypeScript path parameter '{parameter.OriginalName}' requires simple, label or matrix style.")
    };

    /// <summary>Encodes leaves before inserting collection delimiters and repeating exploded matrix keys.</summary>
    /// <param name="parameter">The declaration stating whether the parameter is an exploded array.</param>
    /// <param name="value">The caller's raw or validated route value.</param>
    /// <param name="prefix">The static prefix already written at the start of this argument.</param>
    /// <returns>The encoded scalar or the string of encoded items joined according to the wire style.</returns>
    private static CallExpressionNode EncodeParameter(IrParameter parameter, ExpressionNode value, string prefix)
    {
        if (IrTypeQueries.UnwrapNullableOptional(parameter.Type) is not IrArrayType)
            return EncodeItem(value);

        var delimiter = parameter.Explode == true && prefix.Length != 0 ? prefix : ",";
        var item = EncodeItem(Id("item"));
        if (delimiter == ".")
        {
            // encodeURIComponent leaves a dot unescaped. Only dots between exploded labels are structural.
            var segments = Call(Member(item, "split"), new LiteralExpressionNode(".", LiteralKind.String));
            item = Call(Member(segments, "join"), new LiteralExpressionNode("%2E", LiteralKind.String));
        }

        var encode = new ArrowFunctionExpressionNode([new(new("item"), type: null)], item);
        var items = Call(Member(value, "map"), encode);
        return Call(Member(items, "join"), new LiteralExpressionNode(delimiter, LiteralKind.String));
    }

    /// <summary>Encodes a scalar without interpreting any caller-supplied percent escapes.</summary>
    /// <param name="value">One route value or collection element.</param>
    /// <returns>The standard component encoder applied once to the string representation.</returns>
    private static CallExpressionNode EncodeItem(ExpressionNode value) => Call(Id("encodeURIComponent"), Call(Id("String"), value));

    /// <summary>Rejects complete dot segments before a URL parser can silently change the addressed resource.</summary>
    /// <remarks>
    /// Browsers normalize both dots and encoded dots in the path. A literal percent in a caller value has already
    /// become %25, so a caller's %2E remains data. The anchored prefix excludes the query and fragment.
    /// </remarks>
    /// <param name="template">The fully interpolated path, including any fixed query and fragment.</param>
    /// <returns>An expression evaluating the template once and preserving its exact encoding.</returns>
    private static CallExpressionNode GuardPath(TemplateLiteralExpressionNode template)
    {
        var path = Id("path");
        var dotSegment = new CallExpressionNode(Id("RegExp"),
            [new LiteralExpressionNode("^(?:[^?#]*/)?(?:[.]|%2[eE]){1,2}(?:[/?#]|$)", LiteralKind.String)], isNewExpression: true);
        var error = new CallExpressionNode(Id("TypeError"),
            [new LiteralExpressionNode("Invalid path segment.", LiteralKind.String)], isNewExpression: true);
        var guard = new ArrowFunctionExpressionNode([new(new("path"), new SimpleTypeNode(new("string"), isPrimitive: true))],
            new BlockNode([
                new IfStatementNode(Call(Member(dotSegment, "test"), path), new BlockNode([new ThrowStatementNode(error)])),
                new ReturnStatementNode(path)
            ]));
        return Call(guard, template);
    }

    /// <summary>Resolves a wire token exactly before accepting an unambiguous casing-compatible declaration.</summary>
    /// <param name="parameters">The operation's path parameter declarations.</param>
    /// <param name="wireName">The original path token without braces.</param>
    /// <returns>The matching declaration, or null when no unique declaration exists.</returns>
    internal static IrParameter? ResolveParameter(IReadOnlyList<IrParameter> parameters, string wireName)
    {
        var exact = parameters.FirstOrDefault(parameter => string.Equals(parameter.OriginalName, wireName, StringComparison.Ordinal));
        if (exact != null)
            return exact;

        IrParameter? compatible = null;
        foreach (var parameter in parameters)
        {
            if (!string.Equals(parameter.OriginalName, wireName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (compatible != null)
                return null;
            compatible = parameter;
        }

        return compatible;
    }

    /// <summary>
    /// Builds a per-field member-access expression <c>source.name</c> (optionally with optional chaining) for
    /// reaching a single route/query/header value off its group object — the access the transport clients use
    /// when folding query params into a query string or headers into a header object.
    /// </summary>
    /// <param name="source">The group object expression (e.g. <c>params.query</c>, or a validated <c>parsedQuery</c>).</param>
    /// <param name="name">The (sanitized) parameter name.</param>
    /// <param name="mayBeUndefined">
    /// Whether the group object may be <c>undefined</c> at runtime; when <see langword="true"/> the access uses
    /// optional chaining (<c>source?.name</c>).
    /// </param>
    /// <returns>
    /// The member-access expression, or <paramref name="source"/> unchanged when it is the literal
    /// <c>undefined</c> identifier (a validated source that resolved to nothing).
    /// </returns>
    public static ExpressionNode BuildParameterAccess(ExpressionNode source, string name, bool mayBeUndefined) =>
        source is IdentifierExpressionNode { Identifier.Name: "undefined" }
            ? source
            : new MemberAccessExpressionNode(source, new IdentifierNode(name), useOptionalChaining: mayBeUndefined);
}
