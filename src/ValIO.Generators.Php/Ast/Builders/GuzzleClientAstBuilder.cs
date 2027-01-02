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
/// Builds the PHP source tree for one Guzzle operation group.
/// </summary>
public sealed class GuzzleClientAstBuilder
{
    /// <summary>Converts operation names to PHP method names.</summary>
    private readonly INamingConverter _namingConverter;

    /// <summary>Maps operation arguments to PHP types.</summary>
    private readonly PhpIrTypeMapper _typeMapper;

    /// <summary>Initializes the AST builder's naming and type mappings.</summary>
    /// <param name="namingConverter">The naming conventions used by generated operations.</param>
    /// <param name="typeMapper">The mapping from IR types to PHP types.</param>
    /// <exception cref="ArgumentNullException">A required dependency is null.</exception>
    public GuzzleClientAstBuilder(INamingConverter namingConverter, PhpIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _typeMapper = typeMapper ?? throw new ArgumentNullException(nameof(typeMapper));
    }

    /// <summary>Builds a PHP client using the native Guzzle request path.</summary>
    /// <param name="client">The operation group.</param>
    /// <param name="namespace">The generated root namespace.</param>
    /// <returns>The generated client's source tree.</returns>
    /// <exception cref="NotSupportedException">A path parameter has an unsupported style or schema.</exception>
    public PhpSourceFileNode BuildSourceFile(IrClient client, string @namespace) =>
        BuildSourceFile(client, @namespace, false);

    /// <summary>Builds a PHP client with optional per-call diagnostics.</summary>
    /// <param name="client">The operation group.</param>
    /// <param name="namespace">The generated root namespace.</param>
    /// <param name="diagnostics">Whether to emit the diagnostic observer and call phases.</param>
    /// <returns>The generated client's source tree.</returns>
    /// <exception cref="NotSupportedException">A path parameter has an unsupported style or schema.</exception>
    public PhpSourceFileNode BuildSourceFile(IrClient client, string @namespace, bool diagnostics)
    {
        var ns = NormalizeNamespace($"{@namespace}\\Api");
        var className = BuildClassName(client.Name);
        var typeMapper = _typeMapper.WithModelNamespace(NormalizeNamespace($"{@namespace}\\Models"));
        var runtimeNamespace = diagnostics ? BuildRuntimeNamespace(@namespace) : null;

        var uses = new List<PhpUseStatementNode>
        {
            new("GuzzleHttp\\ClientInterface"),
            new("Psr\\Http\\Message\\ResponseInterface"),
        };

        var clientParameter = new ParameterDeclarationNode(
            name: new IdentifierNode("client"),
            type: new SimpleTypeNode(new IdentifierNode("ClientInterface")),
            isRequired: true);
        var promoted = new List<PhpPromotedParameter> { new("private", true, clientParameter) };
        if (diagnostics)
        {
            var observer = new ParameterDeclarationNode(
                name: new IdentifierNode("onValioDiagnostic"),
                type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode(@"\Closure"))),
                isRequired: false,
                defaultValue: new LiteralExpressionNode(null, LiteralKind.Null));
            promoted.Add(new PhpPromotedParameter("private", true, observer, "(\\Closure(array<string, int|string>): void)|null"));
        }
        var ctor = new PhpConstructorDeclarationNode(promotedParameters: promoted);

        var methods = new List<DeclarationNode>();
        foreach (var op in client.Operations)
        {
            methods.Add(BuildOperationMethod(op, typeMapper, runtimeNamespace));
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
    /// <param name="typeMapper">The PHP type mapper for references emitted from this client.</param>
    /// <param name="runtimeNamespace">The diagnostics helper namespace when diagnostics are enabled.</param>
    /// <returns>The generated method returning the original PSR response.</returns>
    /// <exception cref="NotSupportedException">A path parameter has an unsupported style or schema.</exception>
    private MethodDeclarationNode BuildOperationMethod(IrOperation op, PhpIrTypeMapper typeMapper, string? runtimeNamespace)
    {
        var methodName = _namingConverter.ToCamelCase(op.MethodName);
        var parameters = new List<ParameterDeclarationNode>();

        foreach (var p in op.PathParameters)
            parameters.Add(BuildParam(p, typeMapper));
        foreach (var p in op.QueryParameters)
            parameters.Add(BuildParam(p, typeMapper));
        foreach (var p in op.HeaderParameters)
            parameters.Add(BuildParam(p, typeMapper));
        var occupied = parameters.Select(parameter => parameter.Name.Name).ToHashSet(StringComparer.Ordinal);
        string? bodyName = null;
        if (op.RequestBody != null)
        {
            bodyName = AllocateLocal("body", occupied).Name;
            var type = typeMapper.MapType(op.RequestBody.Type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode(bodyName),
                type: op.RequestBody.IsRequired || type is NullableTypeNode ? type : new NullableTypeNode(type),
                isRequired: op.RequestBody.IsRequired,
                defaultValue: op.RequestBody.IsRequired ? null : new LiteralExpressionNode(null, LiteralKind.Null)));
        }
        parameters = parameters.OrderBy(parameter => parameter.DefaultValue is not null).ToList();

        var pathPreparation = new List<StatementNode>();
        var pathExpr = OpenApiPathExpressionBuilder.Build(op,
            parameter => GuzzleRequestAstBuilder.BuildPathValue(parameter, typeMapper, occupied, pathPreparation));
        var method = new LiteralExpressionNode(op.HttpMethod.ToUpperInvariant(), LiteralKind.String);
        StatementNode[] guards =
        [
            .. op.PathParameters.SelectMany(p => NumberChecks(methodName, "path", p, typeMapper)),
            .. op.QueryParameters.SelectMany(p => NumberChecks(methodName, "query", p, typeMapper)),
            .. op.HeaderParameters.SelectMany(p => NumberChecks(methodName, "header", p, typeMapper))
        ];
        var optionsName = AllocateLocal("valioOptions", occupied);
        var bodyPosition = parameters.FindIndex(parameter => parameter.Name.Name == bodyName) + 1;
        var optionsPreparation = GuzzleRequestAstBuilder.BuildOptions(op, typeMapper, optionsName, bodyName, bodyPosition);
        var options = optionsPreparation.Count == 0 ? null : GuzzleRequestAstBuilder.Variable(optionsName.Name);
        var body = runtimeNamespace is null
            ? new BlockNode([.. guards, .. pathPreparation, .. optionsPreparation, new ReturnStatementNode(BuildRequest(method, pathExpr, options))])
            : GuzzleDiagnosticsAstBuilder.BuildBody(op, runtimeNamespace, occupied, guards, method, pathPreparation, pathExpr, optionsPreparation, options);

        var doc = BuildOperationDoc(op);

        return new MethodDeclarationNode(
            name: new IdentifierNode(methodName),
            returnType: new SimpleTypeNode(new IdentifierNode("ResponseInterface")),
            parameters: parameters,
            body: body,
            accessModifier: AccessModifier.Public,
            documentation: doc);
    }

    /// <summary>Creates the native Guzzle request expression, with transfer options when supplied.</summary>
    /// <param name="method">The HTTP method literal.</param>
    /// <param name="path">The serialized OpenAPI path.</param>
    /// <param name="options">The optional request options expression.</param>
    /// <returns>The call to the existing Guzzle client instance.</returns>
    internal static CallExpressionNode BuildRequest(ExpressionNode method, ExpressionNode path, ExpressionNode? options = null)
    {
        var client = new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("$this")), new IdentifierNode("client"));
        var request = new MemberAccessExpressionNode(client, new IdentifierNode("request"));
        return new CallExpressionNode(request, options is null ? [method, path] : [method, path, options]);
    }

    /// <summary>Resolves the namespace used to emit and reference the Guzzle diagnostics helper.</summary>
    /// <param name="namespace">The generated root namespace.</param>
    /// <returns>The runtime namespace without a leading backslash.</returns>
    internal static string BuildRuntimeNamespace(string @namespace) => NormalizeNamespace($"{@namespace}\\Runtime");

    /// <summary>Allocates a generated variable that cannot shadow a method parameter.</summary>
    /// <param name="preferredName">The preferred local identifier.</param>
    /// <param name="names">The identifiers already allocated in the enclosing operation.</param>
    /// <returns>A unique identifier suitable for both declarations and references.</returns>
    internal static IdentifierNode AllocateLocal(string preferredName, HashSet<string> names)
    {
        while (!names.Add(preferredName))
            preferredName += "_";
        return new IdentifierNode(preferredName);
    }

    /// <summary>Emits one guard per numeric constraint and skips checks for absent optional values.</summary>
    /// <param name="method">The generated method name.</param>
    /// <param name="location">The parameter location in the HTTP request.</param>
    /// <param name="parameter">The parameter and its original wire name.</param>
    /// <param name="typeMapper">The resolver of named numeric constraints.</param>
    /// <returns>Standalone guards or a single presence check containing them.</returns>
    private static IReadOnlyList<StatementNode> NumberChecks(
        string method, string location, IrParameter parameter, PhpIrTypeMapper typeMapper)
    {
        if (typeMapper.ResolveWireType(parameter.Type) is not IrPrimitiveType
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

        if (checks.Count == 0 || (parameter.IsRequired && parameter.Type is not IrOptionalType &&
            !GuzzleRequestAstBuilder.CanCarryNull(typeMapper.MapType(parameter.Type))))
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

    /// <summary>Builds a PHP argument with an optional null default when the parameter can be omitted.</summary>
    /// <param name="p">The operation parameter.</param>
    /// <param name="typeMapper">The PHP type mapper for references emitted from this client.</param>
    /// <returns>The parameter declaration and default.</returns>
    private static ParameterDeclarationNode BuildParam(IrParameter p, PhpIrTypeMapper typeMapper)
    {
        var optional = !p.IsRequired || p.Type is IrOptionalType;
        var typeNode = typeMapper.MapType(p.Type);
        if (optional && typeNode is not NullableTypeNode)
            typeNode = new NullableTypeNode(typeNode);
        ExpressionNode? defaultValue = null;
        if (optional)
            defaultValue = new LiteralExpressionNode(null, LiteralKind.Null);
        return new ParameterDeclarationNode(
            name: new IdentifierNode(p.Name),
            type: typeNode,
            isRequired: !optional,
            defaultValue: defaultValue);
    }

    /// <summary>Combines the operation summary and description into a PHPDoc block when present.</summary>
    /// <param name="op">The source operation.</param>
    /// <returns>A comment for the emitted method, or null when the operation has no usable text.</returns>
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

    /// <summary>Names the generated operation group with the API suffix expected by its source file.</summary>
    /// <param name="clientName">The IR group name.</param>
    /// <returns>The PHP client class name.</returns>
    private static string BuildClassName(string clientName)
    {
        if (string.IsNullOrWhiteSpace(clientName)) return "ApiClient";
        return clientName.EndsWith("Api", StringComparison.OrdinalIgnoreCase)
            ? clientName
            : clientName + "Api";
    }

    /// <summary>Converts a configured namespace to PHP namespace syntax.</summary>
    /// <param name="ns">The configured namespace with any generated suffix.</param>
    /// <returns>The normalized namespace.</returns>
    private static string NormalizeNamespace(string ns) => ns.Trim('\\').Replace('/', '\\');
}
