using System.Collections.Immutable;
using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Php.Ast.Nodes;

namespace ValIO.Generators.Php.Ast.Builders;

/// <summary>
/// Строит <see cref="PhpSourceFileNode"/> с Guzzle-клиентом для одного IR-клиента (tag/group).
/// </summary>
public sealed class GuzzleClientAstBuilder
{
    private readonly INamingConverter _namingConverter;
    private readonly PhpIrTypeMapper _typeMapper;

    public GuzzleClientAstBuilder(INamingConverter namingConverter, PhpIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _typeMapper = typeMapper ?? throw new ArgumentNullException(nameof(typeMapper));
    }

    public PhpSourceFileNode BuildSourceFile(IrClient client, string @namespace)
    {
        var ns = NormalizeNamespace($"{@namespace}\\Api");
        var className = BuildClassName(client.Name);

        var uses = new List<PhpUseStatementNode>
        {
            new("GuzzleHttp\\ClientInterface"),
            new("Psr\\Http\\Message\\ResponseInterface"),
        };

        // Constructor promotion: private readonly ClientInterface $client.
        var ctorParam = new ParameterDeclarationNode(
            name: new IdentifierNode("client"),
            type: new SimpleTypeNode(new IdentifierNode("ClientInterface")),
            isRequired: true);
        var ctor = new PhpConstructorDeclarationNode(
            promotedParameters: new[]
            {
                new PhpPromotedParameter("private", true, ctorParam),
            });

        var methods = new List<DeclarationNode>();
        foreach (var op in client.Operations)
        {
            methods.Add(BuildOperationMethod(op));
        }

        var cls = new PhpClassDeclarationNode(
            name: new IdentifierNode(className),
            isFinal: true,
            constructor: ctor,
            members: methods,
            documentation: null);

        return new PhpSourceFileNode(
            @namespace: ns,
            uses: uses,
            declarations: new DeclarationNode[] { cls }.ToImmutableList());
    }

    /// <summary>Builds a Guzzle call with independent parameter checks before dispatch.</summary>
    /// <param name="op">The source operation and its schema constraints.</param>
    /// <returns>The generated method returning the original PSR response.</returns>
    private MethodDeclarationNode BuildOperationMethod(IrOperation op)
    {
        var methodName = _namingConverter.ToCamelCase(op.MethodName);
        var parameters = new List<ParameterDeclarationNode>();

        foreach (var p in op.PathParameters)
            parameters.Add(BuildParam(p));
        foreach (var p in op.QueryParameters)
            parameters.Add(BuildParam(p));
        foreach (var p in op.HeaderParameters)
            parameters.Add(BuildParam(p));
        if (op.RequestBody != null)
        {
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode("body"),
                type: _typeMapper.MapType(op.RequestBody.Type),
                isRequired: op.RequestBody.IsRequired));
        }

        // Body: return $this->client->request('METHOD', "/path");
        var pathExpr = OpenApiPathExpressionBuilder.Build(op,
            parameter => new IdentifierExpressionNode(new IdentifierNode("$" + parameter.Name)));
        var requestCall = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new MemberAccessExpressionNode(
                    @object: new IdentifierExpressionNode(new IdentifierNode("$this")),
                    member: new IdentifierNode("client")),
                member: new IdentifierNode("request")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode(op.HttpMethod.ToUpperInvariant(), LiteralKind.String),
                pathExpr,
            }.ToImmutableList());

        var body = new BlockNode([
            .. op.PathParameters.SelectMany(p => NumberChecks(methodName, "path", p)),
            .. op.QueryParameters.SelectMany(p => NumberChecks(methodName, "query", p)),
            .. op.HeaderParameters.SelectMany(p => NumberChecks(methodName, "header", p)),
            new ReturnStatementNode(requestCall)
        ]);

        var doc = BuildOperationDoc(op);

        return new MethodDeclarationNode(
            name: new IdentifierNode(methodName),
            returnType: new SimpleTypeNode(new IdentifierNode("ResponseInterface")),
            parameters: parameters,
            body: body,
            accessModifier: AccessModifier.Public,
            documentation: doc);
    }

    /// <summary>Emits one guard per numeric constraint and skips checks for absent optional values.</summary>
    /// <param name="method">The generated method name.</param>
    /// <param name="location">The parameter location in the HTTP request.</param>
    /// <param name="parameter">The parameter and its original wire name.</param>
    /// <returns>Standalone guards or a single presence check containing them.</returns>
    private static IReadOnlyList<StatementNode> NumberChecks(string method, string location, IrParameter parameter)
    {
        if (IrTypeQueries.UnwrapNullableOptional(parameter.Type) is not IrPrimitiveType
            { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number } number)
            return [];

        var checks = new List<StatementNode>();
        var value = new IdentifierExpressionNode(new("$" + parameter.Name));
        var label = $"{method}: {location} parameter '{parameter.OriginalName}'";
        if (number.PrimitiveKind == IrPrimitiveKind.Number)
        {
            var finite = new CallExpressionNode(new IdentifierExpressionNode(new(@"\is_finite")), [value]);
            checks.Add(Reject(new BinaryExpressionNode(finite, BinaryOperator.Equal,
                new LiteralExpressionNode(false, LiteralKind.Boolean)), $"{label} must be finite."));
        }
        var bounds = parameter.Constraints ?? parameter.Type.Constraints ?? number.Constraints;
        if (bounds?.Min is { } min)
            checks.Add(Reject(new BinaryExpressionNode(value, BinaryOperator.LessThan,
                new LiteralExpressionNode(min, LiteralKind.Number)), $"{label} is below its minimum."));
        if (bounds?.Max is { } max)
            checks.Add(Reject(new BinaryExpressionNode(value, BinaryOperator.GreaterThan,
                new LiteralExpressionNode(max, LiteralKind.Number)), $"{label} exceeds its maximum."));
        if (bounds?.ExclusiveMin is { } exclusiveMin)
            checks.Add(Reject(new BinaryExpressionNode(value, BinaryOperator.LessThanOrEqual,
                new LiteralExpressionNode(exclusiveMin, LiteralKind.Number)), $"{label} must exceed its exclusive minimum."));
        if (bounds?.ExclusiveMax is { } exclusiveMax)
            checks.Add(Reject(new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual,
                new LiteralExpressionNode(exclusiveMax, LiteralKind.Number)), $"{label} must be below its exclusive maximum."));

        if (checks.Count == 0 || (parameter.IsRequired && parameter.Type is not IrNullableType))
            return checks;
        var present = new BinaryExpressionNode(value, BinaryOperator.NotEqual, new LiteralExpressionNode(null, LiteralKind.Null));
        return [new IfStatementNode(present, new BlockNode(checks))];
    }

    /// <summary>Rejects an invalid argument with a static diagnostic and no runtime value.</summary>
    /// <param name="condition">The failing constraint.</param>
    /// <param name="message">The operation, parameter and reason for rejection.</param>
    /// <returns>The exception guard.</returns>
    private static IfStatementNode Reject(ExpressionNode condition, string message)
    {
        var exception = new CallExpressionNode(new IdentifierExpressionNode(new(@"\InvalidArgumentException")),
            [new LiteralExpressionNode(message, LiteralKind.String)], isNewExpression: true);
        return new IfStatementNode(condition, new BlockNode([new ThrowStatementNode(exception)]));
    }

    private ParameterDeclarationNode BuildParam(IrParameter p)
    {
        var typeNode = _typeMapper.MapType(p.Type);
        if (!p.IsRequired && typeNode is not NullableTypeNode)
            typeNode = new NullableTypeNode(typeNode);
        ExpressionNode? defaultValue = null;
        if (!p.IsRequired)
            defaultValue = new LiteralExpressionNode(null, LiteralKind.Null);
        return new ParameterDeclarationNode(
            name: new IdentifierNode(p.Name),
            type: typeNode,
            isRequired: p.IsRequired,
            defaultValue: defaultValue);
    }

    private static CommentNode? BuildOperationDoc(IrOperation op)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(op.Summary))
            lines.Add(op.Summary!);
        if (!string.IsNullOrWhiteSpace(op.Description))
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(op.Description!);
        }
        if (lines.Count == 0 && !string.IsNullOrWhiteSpace(op.MethodName))
            lines.Add($"@description {op.MethodName}");
        return lines.Count > 0
            ? new CommentNode(string.Join("\n", lines), CommentKind.MultiLine)
            : null;
    }

    private static string BuildClassName(string clientName)
    {
        if (string.IsNullOrWhiteSpace(clientName)) return "ApiClient";
        return clientName.EndsWith("Api", StringComparison.OrdinalIgnoreCase)
            ? clientName
            : clientName + "Api";
    }

    private static string NormalizeNamespace(string ns) => ns.Trim('\\').Replace('/', '\\');
}
