using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Generators.Dart.Ast.Nodes;

namespace ValIO.Generators.Dart.Ast.Builders;

/// <summary>
/// Builds a Dart class per <see cref="IrClient"/> with one async method
/// per operation that delegates to a <c>Dio</c> instance.
/// </summary>
public sealed class DioClientAstBuilder
{
    private readonly INamingConverter _namingConverter;
    private readonly DartIrTypeMapper _typeMapper;

    public DioClientAstBuilder(INamingConverter namingConverter, DartIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _typeMapper = typeMapper;
    }

    /// <summary>Builds the service and imports for the models used by its operations.</summary>
    /// <param name="client">The source operation group.</param>
    /// <param name="context">The original model and enum names in the document.</param>
    public DartFileNode BuildFile(IrClient client, IrDocumentContext context)
    {
        var serviceName = _namingConverter.ToPascalCase(client.Name) + "Service";
        var dioField = new DartFieldNode(
            new IdentifierNode("_dio"),
            new SimpleTypeNode(new IdentifierNode("Dio")),
            isNullable: false,
            isFinal: true);

        var ctor = new DartMethodNode(
            new IdentifierNode(serviceName),
            returnType: null,
            parameters: new[]
            {
                new DartParameterNode(
                    new IdentifierNode("_dio"),
                    new SimpleTypeNode(new IdentifierNode("Dio")),
                    isRequired: true,
                    isNamed: false,
                    isFieldFormal: true),
            },
            isAsync: false,
            isStatic: false,
            isConstructor: true);

        var methods = new List<DartMethodNode> { ctor };
        foreach (var op in client.Operations)
            methods.Add(BuildMethod(op));

        var cls = new DartClassDeclarationNode(
            new IdentifierNode(serviceName),
            fields: new[] { dioField },
            methods: methods);

        var types = client.Operations.SelectMany(operation => operation.PathParameters.Concat(operation.QueryParameters)
            .Concat(operation.HeaderParameters).Select(parameter => parameter.Type)
            .Concat(operation.Responses.Select(response => response.Type).OfType<IrType>())
            .Concat(operation.RequestBody is { } request ? [request.Type] : []));
        IReadOnlyList<DartImportNode> imports =
            [new("package:dio/dio.dart"), .. DartImports.Build(context, _namingConverter, types, "../models/")];
        return new DartFileNode(declarations: new[] { cls }, imports: imports);
    }

    /// <summary>Builds a typed Dart operation declaration and its executable body.</summary>
    /// <param name="operation">The contract to lower.</param>
    /// <returns>The generated service method.</returns>
    private DartMethodNode BuildMethod(IrOperation operation)
    {
        var methodName = _namingConverter.ToCamelCase(operation.MethodName);
        var safeMethodName = DartReservedNames.Avoid(methodName);

        var parameters = new List<DartParameterNode>();
        foreach (var p in operation.PathParameters)
            parameters.Add(Param(p));
        foreach (var p in operation.QueryParameters)
            parameters.Add(Param(p));
        foreach (var p in operation.HeaderParameters)
            parameters.Add(Param(p));
        if (operation.RequestBody != null)
        {
            parameters.Add(new DartParameterNode(
                new IdentifierNode("body"),
                BuildParameterType(operation.RequestBody.Type, operation.RequestBody.IsRequired),
                isRequired: operation.RequestBody.IsRequired,
                isNamed: true));
        }

        var success = operation.Responses.FirstOrDefault(response => response.Type is not null &&
            response.StatusCode.StartsWith("2", StringComparison.Ordinal));
        var payloadType = success?.Type is { } type ? _typeMapper.MapType(type) : null;
        var returnType = new GenericTypeNode(new("Future"), [payloadType ?? Type("void")]);
        var body = BuildBody(operation, payloadType, safeMethodName);

        return new DartMethodNode(
            new IdentifierNode(safeMethodName),
            returnType: returnType,
            parameters: parameters,
            body: body,
            isAsync: true);
    }

    /// <summary>Declares a formal parameter using the same name as its references in the body.</summary>
    /// <param name="p">The operation parameter.</param>
    /// <returns>The typed Dart parameter.</returns>
    private DartParameterNode Param(IrParameter p)
    {
        var safe = ParameterName(p);
        return new DartParameterNode(
            new IdentifierNode(safe),
            BuildParameterType(p.Type, p.IsRequired),
            isRequired: p.IsRequired,
            isNamed: true);
    }

    /// <summary>Maps an omittable Dart argument to a type that can hold its implicit null default.</summary>
    /// <param name="wireType">The declared OpenAPI type.</param>
    /// <param name="required">Whether the argument must be provided.</param>
    private TypeNode BuildParameterType(IrType wireType, bool required)
    {
        var type = _typeMapper.MapType(wireType);
        return required || type is NullableTypeNode ? type : new NullableTypeNode(type);
    }

    /// <summary>Builds the Dio invocation and its result handling from the operation.</summary>
    /// <param name="operation">The HTTP operation.</param>
    /// <param name="payloadType">The expected Dio data type, if a response body is declared.</param>
    /// <param name="methodName">The emitted method name used in diagnostics.</param>
    /// <returns>The typed method body.</returns>
    private BlockNode BuildBody(IrOperation operation, TypeNode? payloadType, string methodName)
    {
        var statements = new List<StatementNode>();
        foreach (var parameter in operation.PathParameters)
            AddLengthChecks(statements, parameter, $"{methodName}.path");
        foreach (var parameter in operation.QueryParameters)
            AddLengthChecks(statements, parameter, $"{methodName}.query");
        var arguments = new List<ExpressionNode> { OpenApiPathExpressionBuilder.Build(operation, parameter => Ref(ParameterName(parameter))) };
        var method = operation.HttpMethod.ToLowerInvariant();

        var member = method;
        var acceptsBody = method is "post" or "put" or "patch";
        if (!acceptsBody && method is not ("get" or "delete" or "head"))
        {
            member = "request";
            acceptsBody = method != "options";
            var options = new CallExpressionNode(Ref("Options"),
                [new DartNamedArgumentNode(new("method"), Text(operation.HttpMethod.ToUpperInvariant()))]);
            arguments.Add(new DartNamedArgumentNode(new("options"), options));
        }
        if (acceptsBody && operation.RequestBody is not null)
            arguments.Add(new DartNamedArgumentNode(new("data"), Ref("body")));

        if (operation.QueryParameters.Count > 0)
        {
            var entries = operation.QueryParameters.Select(parameter =>
                ((ExpressionNode)Text(parameter.OriginalName), (ExpressionNode)Ref(ParameterName(parameter)))).ToArray();
            var query = new DartMapLiteralNode(Type("String"), Type("dynamic"), entries);
            statements.Add(new VariableDeclarationStatementNode(new("query"), initializer: query));
            arguments.Add(new DartNamedArgumentNode(new("queryParameters"), Ref("query")));
        }

        var target = new MemberAccessExpressionNode(Ref("_dio"), new(member));
        var awaitResponse = new AwaitExpressionNode(new CallExpressionNode(target, arguments, genericTypeArgument: Type("dynamic")));
        if (payloadType is null or SimpleTypeNode { Name.Name: "void" })
        {
            statements.Add(new ExpressionStatementNode(awaitResponse));
        }
        else
        {
            statements.Add(new VariableDeclarationStatementNode(new("response"), initializer: awaitResponse));
            var data = new MemberAccessExpressionNode(Ref("response"), new("data"));
            AddResponseChecks(statements, data, payloadType, $"{methodName}.response.body");
            statements.Add(new ReturnStatementNode(data));
        }

        return new BlockNode(statements);
    }

    /// <summary>Checks each declared string length bound using Unicode code points.</summary>
    /// <param name="statements">The operation body before the request is sent.</param>
    /// <param name="parameter">The constrained path or query argument.</param>
    /// <param name="location">The method and parameter location.</param>
    private void AddLengthChecks(List<StatementNode> statements, IrParameter parameter, string location)
    {
        if (parameter.Constraints is not { } constraints)
            return;
        var type = BuildParameterType(parameter.Type, parameter.IsRequired);
        var inner = type is NullableTypeNode nullable ? nullable.InnerType : type;
        if (inner is not SimpleTypeNode { Name.Name: "String" })
            return;

        var value = Ref(ParameterName(parameter));
        var length = new MemberAccessExpressionNode(new MemberAccessExpressionNode(value, new("runes")), new("length"));
        var path = $"{location}.{parameter.OriginalName}";
        var checks = new List<StatementNode>();
        if (constraints.MinLength is > 0 and var minimum)
            checks.Add(new IfStatementNode(new BinaryExpressionNode(length, BinaryOperator.LessThan,
                new LiteralExpressionNode(minimum, LiteralKind.Number)),
                Error("ArgumentError", Text($"{path} requires at least {minimum} characters"))));
        if (constraints.MaxLength is { } maximum)
            checks.Add(new IfStatementNode(new BinaryExpressionNode(length, BinaryOperator.GreaterThan,
                new LiteralExpressionNode(maximum, LiteralKind.Number)),
                Error("ArgumentError", Text($"{path} allows at most {maximum} characters"))));

        if (checks.Count == 0)
            return;
        if (type is NullableTypeNode)
            statements.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.NotEqual,
                new LiteralExpressionNode(null, LiteralKind.Null)), new BlockNode(checks)));
        else
            statements.AddRange(checks);
    }

    /// <summary>Separates missing data from incompatible data without embedding the response in an error.</summary>
    /// <param name="statements">The statements following the Dio request.</param>
    /// <param name="data">The response payload.</param>
    /// <param name="payloadType">The type accepted by the operation.</param>
    /// <param name="path">The emitted method and response location.</param>
    private static void AddResponseChecks(List<StatementNode> statements, ExpressionNode data, TypeNode payloadType, string path)
    {
        var expected = payloadType is NullableTypeNode nullable ? nullable.InnerType : payloadType;
        if (expected is SimpleTypeNode { Name.Name: "dynamic" })
            return;

        if (expected is not SimpleTypeNode { Name.Name: "Null" })
        {
            var nil = new LiteralExpressionNode(null, LiteralKind.Null);
            var onNull = payloadType is NullableTypeNode
                ? new BlockNode([new ReturnStatementNode(nil)])
                : Error("FormatException", Text($"{path} is required"));
            statements.Add(new IfStatementNode(new BinaryExpressionNode(data, BinaryOperator.Equal, nil), onNull));
        }

        var type = new DartTypeExpressionNode(expected);
        var message = new InterpolatedStringExpressionNode([Text($"{path} expected "), type]);
        statements.Add(new IfStatementNode(new BinaryExpressionNode(data, BinaryOperator.IsNot, type),
            Error("FormatException", message)));
    }

    /// <summary>Creates a single diagnostic exit without attaching request or response data.</summary>
    /// <param name="exception">The Dart exception type.</param>
    /// <param name="message">The contract diagnostic.</param>
    /// <returns>A block containing one throw statement.</returns>
    private static BlockNode Error(string exception, ExpressionNode message) =>
        new([new ThrowStatementNode(new CallExpressionNode(Ref(exception), [message]))]);

    /// <summary>Gets the same Dart identifier for a declaration and its references.</summary>
    /// <param name="parameter">The operation parameter.</param>
    /// <returns>The normalized identifier.</returns>
    private string ParameterName(IrParameter parameter) =>
        DartReservedNames.Avoid(_namingConverter.ToCamelCase(parameter.Name));

    /// <summary>Creates an identifier reference.</summary>
    /// <param name="name">The name in scope.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Captures a wire string for Dart literal escaping.</summary>
    /// <param name="value">The original wire value.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>References a Dart built-in type by name.</summary>
    /// <param name="name">The type name.</param>
    /// <returns>The type reference.</returns>
    private static SimpleTypeNode Type(string name) => new(new(name));
}
