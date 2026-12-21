using System.Text;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.FSharp.Ast.Nodes;

namespace ValIO.Generators.FSharp.Ast.Builders;

/// <summary>
/// Builds an F# module of RestSharp-based functions (one let-binding per operation)
/// for one <see cref="IrClient"/>.
/// </summary>
/// <param name="namingConverter">The operation identifier converter.</param>
/// <param name="typeMapper">The F# type mapper.</param>
public sealed class RestSharpClientAstBuilder(INamingConverter namingConverter, FSharpIrTypeMapper typeMapper)
{

    /// <summary>Builds asynchronous functions using the caller-owned RestClient pipeline.</summary>
    /// <param name="client">The operations grouped into the generated API module.</param>
    /// <param name="moduleName">The fully qualified output module.</param>
    /// <returns>A client module with explicit model imports and cancellation-aware operations.</returns>
    public FSharpFileNode BuildFile(IrClient client, string moduleName)
    {
        var functions = new List<DeclarationNode>(client.Operations.Count);
        foreach (var op in client.Operations)
        {
            functions.Add(BuildFunction(op));
        }

        var apiNamespaceEnd = moduleName.LastIndexOf(".Api.", StringComparison.Ordinal);
        var modelsNamespace = apiNamespaceEnd < 0 ? "Generated.Models" : moduleName[..apiNamespaceEnd] + ".Models";
        var types = client.Operations.SelectMany(operation => operation.PathParameters
                .Concat(operation.QueryParameters).Concat(operation.HeaderParameters).Select(parameter => parameter.Type)
                .Concat(operation.Responses.Where(response => response.Type != null).Select(response => response.Type!))
                .Concat(operation.RequestBody is { } request ? [request.Type] : []));
        var opens = FSharpModelImports.Collect(types, modelsNamespace, moduleName)
            .Concat(["RestSharp", "System", "System.Threading", "System.Threading.Tasks"]).ToArray();
        return new FSharpFileNode(
            moduleName: moduleName,
            declarations: functions,
            opens: opens);
    }

    /// <summary>Builds a task-returning operation with a cancellation token for the actual HTTP request.</summary>
    /// <param name="op">The operation to generate.</param>
    /// <returns>The F# function declaration.</returns>
    private FSharpFunctionNode BuildFunction(IrOperation op)
    {
        var methodName = FSharpReservedNames.Avoid(namingConverter.ToCamelCase(op.MethodName));
        var parameters = new List<FSharpFunctionNode.Parameter>
        {
            // First parameter is always the RestSharp client instance.
            new("client", new SimpleTypeNode(new IdentifierNode("RestClient"))),
        };

        foreach (var p in op.PathParameters)
        {
            parameters.Add(new FSharpFunctionNode.Parameter(
                FSharpReservedNames.Avoid(namingConverter.ToCamelCase(p.Name)),
                typeMapper.MapType(p.Type)));
        }

        if (op.RequestBody != null)
        {
            parameters.Add(new FSharpFunctionNode.Parameter(
                "body",
                typeMapper.MapType(op.RequestBody.Type)));
        }

        foreach (var p in op.QueryParameters.Concat(op.HeaderParameters))
        {
            var mapped = typeMapper.MapType(p.Type);
            if (!p.IsRequired && mapped is not NullableTypeNode)
                mapped = new NullableTypeNode(mapped);
            parameters.Add(new FSharpFunctionNode.Parameter(
                FSharpReservedNames.Avoid(namingConverter.ToCamelCase(p.Name)),
                mapped));
        }

        parameters.Add(new FSharpFunctionNode.Parameter("cancellationToken", new SimpleTypeNode(new IdentifierNode("CancellationToken"))));
        var successResponse = op.Responses.FirstOrDefault(response =>
            (int.TryParse(response.StatusCode, out var code) && code is >= 200 and < 300 || response.StatusCode == "2XX") && response.Type != null);
        var payload = successResponse?.Type == null
            ? new SimpleTypeNode(new IdentifierNode("unit"))
            : typeMapper.MapType(successResponse.Type);
        TypeNode returnType = new GenericTypeNode(new IdentifierNode("Task"), [payload]);

        var resultType = successResponse?.Type is null ? null : payload;
        var body = BuildFunctionBody(op, methodName, resultType);

        return new FSharpFunctionNode(
            new IdentifierNode(methodName),
            parameters,
            returnType,
            body,
            documentation: BuildDocstring(op));
    }

    /// <summary>Builds request construction and typed asynchronous response handling.</summary>
    /// <param name="op">The operation whose parameters retain their original wire names.</param>
    /// <param name="methodName">The emitted operation name used in diagnostics.</param>
    /// <param name="responseType">The selected success type, or null for bodyless operations.</param>
    /// <returns>The AST for the RestSharp computation.</returns>
    private BlockNode BuildFunctionBody(IrOperation op, string methodName, TypeNode? responseType)
    {
        var cancellation = Ref("cancellationToken");
        var verifyCancellation = new ExpressionStatementNode(Call(Member(cancellation, "ThrowIfCancellationRequested")));
        var request = Ref("req");
        var route = Call(Ref("RestRequest"), Text(op.Path), Member(Ref("Method"), ToMethodCase(op.HttpMethod)));
        var statements = new List<StatementNode>
        {
            verifyCancellation,
            RequireArgument("client", "client", $"{methodName} requires a RestClient."),
        };
        foreach (var parameter in op.PathParameters.Concat(op.QueryParameters).Concat(op.HeaderParameters))
        {
            if (parameter.IsRequired && NeedsNullGuard(parameter.Type))
                statements.Add(RequireArgument(ParameterName(parameter), parameter.OriginalName,
                    $"{methodName} requires a non-null request parameter."));
        }
        if (op.RequestBody is { IsRequired: true } body && NeedsNullGuard(body.Type))
            statements.Add(RequireArgument("body", "body", $"{methodName} requires a non-null request body."));

        statements.Add(new VariableDeclarationStatementNode(new("req"), initializer: route));
        foreach (var parameter in op.PathParameters)
            statements.Add(WriteParameter("AddUrlSegment", parameter, Ref(ParameterName(parameter))));

        foreach (var parameter in op.QueryParameters)
            statements.Add(BindParameter("AddQueryParameter", parameter));

        foreach (var parameter in op.HeaderParameters)
            statements.Add(BindParameter("AddHeader", parameter));

        if (op.RequestBody is not null)
            statements.Add(Ignore(Call(Member(request, "AddJsonBody"), Ref("body"))));

        var send = new CallExpressionNode(Member(Ref("client"), "ExecuteAsync"), [request, cancellation], genericTypeArgument: responseType);
        statements.Add(new FSharpAwaitBindingNode(new("response"), send));
        statements.Add(verifyCancellation);

        var response = Ref("response");
        var status = Member(response, "StatusCode");
        var httpError = Ref("System.Net.Http.HttpRequestException");
        var statusCode = Apply("int", status);
        statements.Add(RejectIf(new BinaryExpressionNode(Member(response, "ResponseStatus"), BinaryOperator.Equal,
            Member(Ref("ResponseStatus"), "TimedOut")), Call(httpError, Text($"{methodName} timed out."))));
        statements.Add(RejectIf(new BinaryExpressionNode(statusCode, BinaryOperator.Equal, new LiteralExpressionNode(0, LiteralKind.Number)),
            Call(httpError, Text($"{methodName} failed before receiving an HTTP status."))));
        // RestSharp also marks a failed deserialization as unsuccessful. Preserve HTTP status without copying content or parser errors.
        var noInnerError = new LiteralExpressionNode(null, LiteralKind.Null);
        var knownStatus = Call(Ref("Nullable"), status);
        var message = new InterpolatedStringExpressionNode([Text($"{methodName} failed with HTTP "), statusCode, Text(".")]);
        statements.Add(RejectIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "IsSuccessStatusCode")),
            Call(httpError, message, noInnerError, knownStatus)));
        var processingError = Call(httpError, Text($"{methodName} could not process the HTTP response."), noInnerError, knownStatus);
        if (responseType is not null)
            statements.Add(RejectIf(new BinaryExpressionNode(Member(response, "ErrorException"), BinaryOperator.NotEqual, noInnerError),
                Call(httpError, Text($"{methodName} could not deserialize the response body."), noInnerError, knownStatus)));
        statements.Add(RejectIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "IsSuccessful")), processingError));

        if (responseType is null)
        {
            statements.Add(new ReturnStatementNode());
        }
        else
        {
            var data = Member(response, "Data");
            // RestSharp can return the default value of a scalar when it skips an empty response.
            statements.Add(RejectIf(Call(Ref("System.String.IsNullOrWhiteSpace"), Member(response, "Content")),
                Call(Ref("System.IO.InvalidDataException"), Text($"{methodName} expected a non-empty response body."))));
            if (responseType is not NullableTypeNode)
                statements.Add(RejectIf(Apply("isNull", Apply("box", data)),
                    Call(Ref("System.IO.InvalidDataException"), Text($"{methodName} received null for a non-nullable response."))));
            statements.Add(new ReturnStatementNode(data));
        }

        var task = new FSharpTaskExpressionNode(new BlockNode(statements));
        return new BlockNode([new ExpressionStatementNode(task)]);
    }

    /// <summary>Checks only reference values that cannot represent a valid JSON null or an F# option.</summary>
    /// <param name="type">The declared request type before F# mapping.</param>
    /// <returns>True if the argument needs a runtime null check.</returns>
    private static bool NeedsNullGuard(IrType type) => type is IrModelReference or IrArrayType or IrDictionaryType
        or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Uuid or IrPrimitiveKind.Binary
            or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File };

    /// <summary>Rejects a missing reference before its string conversion can turn null into an empty value.</summary>
    /// <param name="argument">The local parameter identifier.</param>
    /// <param name="name">The original public wire name.</param>
    /// <param name="reason">A description that never includes the argument value.</param>
    /// <returns>An argument-specific exception guard.</returns>
    private static IfStatementNode RequireArgument(string argument, string name, string reason) =>
        RejectIf(Apply("isNull", Apply("box", Ref(argument))), Call(Ref("System.ArgumentNullException"), Text(name), Text(reason)));

    /// <summary>Keeps each failure condition on a separately inspectable line in the generated computation.</summary>
    /// <param name="condition">The condition that prevents further processing.</param>
    /// <param name="exception">The exception constructed only for that failure.</param>
    /// <returns>A conditional raise statement.</returns>
    private static IfStatementNode RejectIf(ExpressionNode condition, ExpressionNode exception) =>
        new(condition, new BlockNode([new ThrowStatementNode(exception)]));

    /// <summary>Writes a required parameter or matches an optional parameter before writing.</summary>
    /// <param name="method">The request method that receives the wire value.</param>
    /// <param name="parameter">The declared header or query parameter.</param>
    /// <returns>The write or option match statement.</returns>
    private StatementNode BindParameter(string method, IrParameter parameter)
    {
        var argument = Ref(ParameterName(parameter));
        return parameter.IsRequired ? WriteParameter(method, parameter, argument) :
            new FSharpMatchOptionNode(argument, new("v"), WriteParameter(method, parameter, Ref("v")));
    }

    /// <summary>Passes the original wire name and stringified value to the request.</summary>
    /// <param name="method">The request mutator.</param>
    /// <param name="parameter">The source parameter.</param>
    /// <param name="argument">The supplied required or unwrapped value.</param>
    /// <returns>A statement discarding the RestSharp fluent return.</returns>
    private static ExpressionStatementNode WriteParameter(string method, IrParameter parameter, ExpressionNode argument) =>
        Ignore(Call(Member(Ref("req"), method), Text(parameter.OriginalName), Apply("string", argument)));

    /// <summary>Produces a local F# identifier for a request argument.</summary>
    /// <param name="parameter">The source parameter.</param>
    /// <returns>The same name emitted in the declaration.</returns>
    private string ParameterName(IrParameter parameter) => FSharpReservedNames.Avoid(namingConverter.ToCamelCase(parameter.Name));

    /// <summary>References an identifier or qualified symbol.</summary>
    /// <param name="name">The identifier in scope.</param>
    /// <returns>The symbol reference.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Selects a member of an F# value.</summary>
    /// <param name="target">The receiver.</param>
    /// <param name="name">The member name.</param>
    /// <returns>The member access expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode target, string name) => new(target, new(name));

    /// <summary>Invokes a method or constructor using a tuple of arguments.</summary>
    /// <param name="target">The method or constructor reference.</param>
    /// <param name="arguments">The positional arguments.</param>
    /// <returns>The call expression.</returns>
    private static CallExpressionNode Call(ExpressionNode target, params ExpressionNode[] arguments) => new(target, arguments);

    /// <summary>Applies an F# function to its argument.</summary>
    /// <param name="function">The name of the function.</param>
    /// <param name="argument">The input expression.</param>
    /// <returns>The application expression.</returns>
    private static FSharpApplicationNode Apply(string function, ExpressionNode argument) => new(Ref(function), argument);

    /// <summary>Discards a fluent method's return value.</summary>
    /// <param name="value">The expression that performs the mutation.</param>
    /// <returns>A statement that evaluates and discards the value.</returns>
    private static ExpressionStatementNode Ignore(ExpressionNode value) =>
        new(new BinaryExpressionNode(value, BinaryOperator.Pipe, Ref("ignore")));

    /// <summary>Captures string data so the renderer can escape it.</summary>
    /// <param name="value">The input text.</param>
    /// <returns>The literal expression.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Maps an HTTP verb to the corresponding RestSharp enumeration member.</summary>
    /// <param name="httpMethod">The source HTTP verb.</param>
    /// <returns>The RestSharp method member name.</returns>
    private static string ToMethodCase(string httpMethod) =>
        string.IsNullOrEmpty(httpMethod)
            ? "Get"
            : char.ToUpperInvariant(httpMethod[0]) + httpMethod.Substring(1).ToLowerInvariant();

    /// <summary>Preserves operation documentation and describes the injected transport boundary.</summary>
    /// <param name="op">The source operation.</param>
    /// <returns>The generated F# XML documentation.</returns>
    private static CommentNode? BuildDocstring(IrOperation op)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(op.Summary))
            sb.Append(op.Summary!.Trim());
        if (!string.IsNullOrWhiteSpace(op.Description))
        {
            if (sb.Length > 0) sb.AppendLine().AppendLine();
            sb.Append(op.Description!.Trim());
        }
        if (sb.Length == 0)
            sb.Append($"{op.HttpMethod} {op.Path}");
        sb.AppendLine().Append("Uses the caller-owned RestClient and its interceptors/authenticator. The cancellation token reaches the HTTP transport.");
        return new CommentNode(sb.ToString(), CommentKind.MultiLine);
    }
}
