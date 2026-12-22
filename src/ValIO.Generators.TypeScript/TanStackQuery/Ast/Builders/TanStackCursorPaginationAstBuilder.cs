using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.TanStackQuery.Ast.Builders;

/// <summary>Builds opaque-cursor pagination AST from validated per-operation policy.</summary>
/// <remarks>Only the configured query cursor changes; route, body, header and filter values are retained.</remarks>
public sealed class TanStackCursorPaginationAstBuilder
{
    /// <summary>The original operation supplies the generated parameter names and group layout.</summary>
    private readonly IrOperation _operation;
    /// <summary>The validated configuration supplies cursor identity and response field paths.</summary>
    private readonly TypeScriptCursorPaginationOptions _policy;
    /// <summary>The shared parameter layout prevents flat and grouped request contracts from drifting.</summary>
    private readonly TypeScriptParameterModel _parameters;

    /// <summary>Creates a pagination builder after the pipeline has validated the operation policy.</summary>
    /// <param name="operation">The operation with an optional string query cursor.</param>
    /// <param name="policy">The explicit cursor and response field policy.</param>
    /// <exception cref="ArgumentNullException">The operation or policy is null.</exception>
    public TanStackCursorPaginationAstBuilder(IrOperation operation, TypeScriptCursorPaginationOptions policy)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(policy);
        _operation = operation;
        _policy = policy;
        _parameters = TypeScriptParameterModel.Create(operation);
    }

    /// <summary>Uses the original optional cursor for the first page and treats an empty token as omitted.</summary>
    /// <returns>A string-or-undefined expression without numeric coercion.</returns>
    public ExpressionNode BuildInitialPageParam() => new BinaryExpressionNode(
        TypeScriptRequestPath.BuildParameterAccess(_parameters.QueryObject()!, CursorName(), _parameters.QueryMayBeUndefined),
        BinaryOperator.LogicalOr, Id("undefined"));

    /// <summary>Copies the original parameters and binds the framework's current cursor to the correct group.</summary>
    /// <returns>A new parameter object preserving all non-cursor inputs.</returns>
    public ExpressionNode BuildPageParameters()
    {
        var cursor = new PropertyAssignmentNode(new IdentifierNode(CursorName()), new BinaryExpressionNode(
            Member(Id("context"), "pageParam"), BinaryOperator.LogicalOr, Id("undefined")));
        if (_parameters.IsFlat)
            return new ObjectLiteralExpressionNode([
                new PropertyAssignmentNode(new IdentifierNode("params"), Id("params"), isSpread: true), cursor
            ]);
        return new ObjectLiteralExpressionNode([
            new PropertyAssignmentNode(new IdentifierNode("params"), Id("params"), isSpread: true),
            new PropertyAssignmentNode(new IdentifierNode("query"), new ObjectLiteralExpressionNode([
                new PropertyAssignmentNode(new IdentifierNode("query"), _parameters.QueryObject()!, isSpread: true), cursor
            ]))
        ]);
    }

    /// <summary>Reads the next opaque cursor from a successful response and safely terminates observer pagination for repeated tokens.</summary>
    /// <param name="dataType">The envelope or projected body type of each page.</param>
    /// <param name="validate">Whether the callback runs inside the request boundary and rejects malformed or repeated cursors.</param>
    /// <param name="unwrapped">Whether the observer receives a successful body directly.</param>
    /// <returns>The framework's getNextPageParam callback with string-or-undefined page parameters.</returns>
    public ExpressionNode BuildNextPageParam(TypeNode dataType, bool validate = false, bool unwrapped = false)
    {
        var pageType = TanStackQueryTypeBuilder.Optional(TanStackQueryTypeBuilder.SimpleType("string", isPrimitive: true));
        ExpressionNode body = unwrapped ? Id("lastPage") : Member(Id("lastPage"), "body");
        var statements = new List<StatementNode>();
        if (!unwrapped)
            statements.Add(StopIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(Id("lastPage"), "isSuccessful"))));
        statements.Add(StopIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, body)));
        if (_policy.HasMorePath is { Length: > 0 })
            statements.Add(StopIf(new BinaryExpressionNode(Path(body, _policy.HasMorePath), BinaryOperator.NotEqual, Bool(true))));
        statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("cursor"), type: null, initializer: Path(body, _policy.NextCursorPath)));
        statements.Add(StopIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, Id("cursor"))));
        statements.Add(new IfStatementNode(
            new BinaryExpressionNode(new CallExpressionNode(Id("String"), [Id("cursor")]), BinaryOperator.NotEqual, Id("cursor")),
            new BlockNode([validate ? Throw("pagination_cursor_invalid") : new ReturnStatementNode(Id("undefined"))])));
        statements.Add(new IfStatementNode(
            new BinaryExpressionNode(
                new BinaryExpressionNode(Id("cursor"), BinaryOperator.Equal, Id("lastPageParam")),
                BinaryOperator.LogicalOr,
                new CallExpressionNode(Member(Id("allPageParams"), "includes"), [Id("cursor")])),
            new BlockNode([validate ? Throw("pagination_cursor_repeated") : new ReturnStatementNode(Id("undefined"))])));
        statements.Add(new ReturnStatementNode(Id("cursor")));
        return new ArrowFunctionExpressionNode([
            new ParameterDeclarationNode(new IdentifierNode("lastPage"), dataType, isRequired: true),
            new ParameterDeclarationNode(new IdentifierNode("_allPages"), new ArrayTypeNode(dataType), isRequired: true),
            new ParameterDeclarationNode(new IdentifierNode("lastPageParam"), pageType, isRequired: true),
            new ParameterDeclarationNode(new IdentifierNode("allPageParams"), new ArrayTypeNode(pageType), isRequired: true)
        ], new BlockNode(statements), returnType: pageType);
    }

    /// <summary>Rejects invalid pagination responses before the framework caches them or derives observer state.</summary>
    /// <param name="clientCall">The generated transport call returning one response page.</param>
    /// <param name="dataType">The generated response union type.</param>
    /// <returns>A promise retaining only a successfully validated page.</returns>
    /// <remarks>Refetch validates only parameters up to the current page; later cached pages must not turn a valid refetch into a false cycle.</remarks>
    public ExpressionNode BuildValidatedCall(ExpressionNode clientCall, TypeNode dataType)
    {
        var pageType = TanStackQueryTypeBuilder.Optional(TanStackQueryTypeBuilder.SimpleType("string", isPrimitive: true));
        var cached = new CallExpressionNode(Member(Member(Id("context"), "client"), "getQueryData"),
            [Member(Id("context"), "queryKey")],
            genericTypeArgument: TanStackQueryTypeBuilder.GenericType("InfiniteData", dataType, pageType));
        var previous = new BinaryExpressionNode(Member(cached, "pageParams", optional: true), BinaryOperator.NullishCoalescing, new ArrayLiteralExpressionNode([]));
        var current = Member(Id("context"), "pageParam");
        var visited = new ConditionalExpressionNode(
            new BinaryExpressionNode(Id("currentIndex"), BinaryOperator.LessThan, new LiteralExpressionNode(0, LiteralKind.Number)),
            Id("previous"), new CallExpressionNode(Member(Id("previous"), "slice"), [new LiteralExpressionNode(0, LiteralKind.Number),
                new BinaryExpressionNode(Id("currentIndex"), BinaryOperator.Add, new LiteralExpressionNode(1, LiteralKind.Number))]));
        var callback = new ArrowFunctionExpressionNode([new ParameterDeclarationNode(new IdentifierNode("response"), type: null)], new BlockNode([
            new VariableDeclarationStatementNode(new IdentifierNode("previous"), type: null, initializer: previous),
            new VariableDeclarationStatementNode(new IdentifierNode("currentIndex"), type: null, initializer: new CallExpressionNode(Member(Id("previous"), "indexOf"), [current])),
            new VariableDeclarationStatementNode(new IdentifierNode("readNext"), type: null, initializer: BuildNextPageParam(dataType, validate: true)),
            new ExpressionStatementNode(new CallExpressionNode(Id("readNext"), [Id("response"), new ArrayLiteralExpressionNode([]), current, visited])),
            new ReturnStatementNode(Id("response"))
        ]));
        return new CallExpressionNode(Member(clientCall, "then"), [callback]);
    }

    /// <summary>Finds the generated cursor property using the original query parameter identity.</summary>
    /// <returns>The exact sanitized TypeScript cursor field name.</returns>
    private string CursorName() => _operation.QueryParameters.Single(parameter => parameter.OriginalName == _policy.CursorParameter).Name;

    /// <summary>Builds a null-safe property path whose identifiers have already passed configuration validation.</summary>
    /// <param name="source">The successful response body expression.</param>
    /// <param name="path">The bounded dot-separated field path.</param>
    /// <returns>The optional-chain expression preserving the configured field order.</returns>
    private static ExpressionNode Path(ExpressionNode source, string path)
    {
        foreach (var part in path.Split('.'))
            source = Member(source, part, optional: true);
        return source;
    }

    /// <summary>Returns undefined when pagination has terminated.</summary>
    /// <param name="condition">The terminating condition.</param>
    /// <returns>A bounded early-return statement.</returns>
    private static IfStatementNode StopIf(ExpressionNode condition) => new(condition, new BlockNode([new ReturnStatementNode(Id("undefined"))]));

    /// <summary>Builds a fixed safe pagination error without retaining response data.</summary>
    /// <param name="code">The fixed diagnostic code.</param>
    /// <returns>The error throw statement.</returns>
    private static ThrowStatementNode Throw(string code) => new(new CallExpressionNode(Id("Error"), [new LiteralExpressionNode(code, LiteralKind.String)], isNewExpression: true));

    /// <summary>Creates an identifier expression without inserting raw generated source.</summary>
    /// <param name="name">The generated local identifier.</param>
    /// <returns>The identifier node.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Creates a member expression with optional chaining when requested.</summary>
    /// <param name="source">The containing expression.</param>
    /// <param name="name">The generated member identifier.</param>
    /// <param name="optional">Whether nullish sources terminate the chain.</param>
    /// <returns>The member expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode source, string name, bool optional = false) => new(source, new IdentifierNode(name), useOptionalChaining: optional);

    /// <summary>Creates a boolean literal used by strict response checks.</summary>
    /// <param name="value">The literal value.</param>
    /// <returns>The boolean expression.</returns>
    private static LiteralExpressionNode Bool(bool value) => new(value, LiteralKind.Boolean);
}
