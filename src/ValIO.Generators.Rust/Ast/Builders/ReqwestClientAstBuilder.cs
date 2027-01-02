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
using ValIO.Generators.Rust.Ast.Nodes;

namespace ValIO.Generators.Rust.Ast.Builders;

/// <summary>
/// Builds one Rust async fn per IR operation, using <c>reqwest::Client</c>.
/// Each function returns <c>Result&lt;ReturnType, reqwest::Error&gt;</c>.
/// </summary>
/// <param name="namingConverter">The shared converter for source identifiers.</param>
/// <param name="typeMapper">The mapper for request and response types.</param>
public sealed class ReqwestClientAstBuilder(INamingConverter namingConverter, RustIrTypeMapper typeMapper)
{
    /// <summary>The crate module that exposes the opt-in diagnostic runtime.</summary>
    private const string DiagnosticsModule = "crate::valio_transport_diagnostics";

    /// <summary>Builds the API module and imports for its method signatures.</summary>
    /// <param name="client">The OpenAPI operation group.</param>
    /// <param name="context">The document's declarations and stable module names.</param>
    /// <returns>The typed AST of the generated module.</returns>
    /// <exception cref="NotSupportedException">An operation uses an unsupported path style or unresolved placeholder.</exception>
    public RustFileNode BuildFile(IrClient client, IrDocumentContext context) => BuildFile(client, context, false);

    /// <summary>Builds the API module with optional observer entry points.</summary>
    /// <param name="client">The OpenAPI operation group.</param>
    /// <param name="context">The document's declarations and stable module names.</param>
    /// <param name="transportDiagnostics">Whether to add per-operation observer entry points.</param>
    /// <returns>The typed AST of the generated module.</returns>
    /// <exception cref="NotSupportedException">An operation uses an unsupported path style or unresolved placeholder.</exception>
    public RustFileNode BuildFile(IrClient client, IrDocumentContext context, bool transportDiagnostics)
    {
        var operations = client.Operations.Select(operation => (Operation: operation, Plan: new ReqwestResponsePlan(operation))).ToArray();
        var functions = operations.Select(item => BuildOperationFunction(item.Operation, item.Plan)).ToList();
        if (transportDiagnostics)
        {
            var names = functions.Select(function => function.Name.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var (operation, plan) in operations)
            {
                var name = UniqueName(namingConverter.ToSnakeCase(operation.MethodName) + "_with_diagnostics", names);
                functions.Add(BuildOperationFunction(operation, plan, name));
            }
        }

        var types = operations.SelectMany(item => item.Operation.PathParameters.Concat(item.Operation.QueryParameters)
            .Select(parameter => parameter.Type)
            .Concat(item.Plan.Payload is { } payload ? [payload] : [])
            .Concat(item.Operation.RequestBody is { } request ? [request.Type] : []));
        IReadOnlyList<ImportNode> uses = [new([new("Client")], "reqwest"), .. RustImports.Models(context, namingConverter, types)];
        IReadOnlyList<DeclarationNode> declarations = client.Operations.Any(operation => operation.PathParameters.Count > 0)
            ? [new RustExternalModuleNode(new("__valio_path"), "../valio_path.rs"), .. functions]
            : functions;
        return new RustFileNode(declarations: declarations, uses: uses);
    }

    /// <summary>Builds the declared function and its request body for one HTTP operation.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="plan">The success status and representation policy shared by all entry points.</param>
    /// <param name="diagnosticMethod">The name of the observer entry point, if this function takes an observer.</param>
    /// <returns>The typed function declaration.</returns>
    /// <exception cref="NotSupportedException">The operation uses an unsupported path style or unresolved placeholder.</exception>
    private RustFunctionNode BuildOperationFunction(IrOperation op, ReqwestResponsePlan plan, string? diagnosticMethod = null)
    {
        var methodName = RustReservedNames.Avoid(namingConverter.ToSnakeCase(op.MethodName));
        var parameters = new List<RustParameter>
        {
            new("client", new RustReferenceTypeNode(new SimpleTypeNode(new IdentifierNode("Client")))),
            new("base_url", new RustReferenceTypeNode(new SimpleTypeNode(new IdentifierNode("str"), isPrimitive: true))),
        };
        var names = new HashSet<string>(StringComparer.Ordinal) { "client", "base_url", "req", "url", "query" };
        if (op.RequestBody is not null)
            names.Add("body");
        var arguments = new Dictionary<IrParameter, string>(ReferenceEqualityComparer.Instance);
        foreach (var parameter in op.PathParameters.Concat(op.QueryParameters))
            arguments[parameter] = UniqueName(ParameterName(parameter), names);

        foreach (var p in op.PathParameters)
        {
            parameters.Add(new RustParameter(arguments[p], typeMapper.MapType(p.Type)));
        }

        if (op.RequestBody != null)
        {
            parameters.Add(new RustParameter(
                "body",
                typeMapper.MapType(op.RequestBody.Type)));
        }

        foreach (var p in op.QueryParameters)
        {
            var mapped = typeMapper.MapType(p.Type);
            if (!p.IsRequired)
                mapped = EnsureOption(mapped);
            parameters.Add(new RustParameter(arguments[p], mapped));
        }

        string? observerName = null;
        string? callName = null;
        if (diagnosticMethod is not null)
        {
            observerName = UniqueName("__valio_observer", names);
            callName = UniqueName("__valio_call", names);
            var observer = new RustReferenceTypeNode(new SimpleTypeNode(new IdentifierNode($"{DiagnosticsModule}::ValioDiagnosticObserver<'_>")));
            parameters.Add(new RustParameter(observerName, EnsureOption(observer)));
        }

        // HTTP absence and a present JSON null occupy independent Option layers.
        TypeNode returnInner = plan.Payload is null ? new RustUnitTypeNode() : typeMapper.MapType(plan.Payload);
        if (plan.Optional)
            returnInner = new GenericTypeNode(new("Option"), [returnInner]);
        var returnType = new GenericTypeNode(
            new IdentifierNode("Result"),
            ImmutableList.Create<TypeNode>(
                returnInner,
                new SimpleTypeNode(new IdentifierNode("reqwest::Error"), isPrimitive: true)));

        var (body, result) = BuildBody(op, arguments, plan, callName, observerName);

        return new RustFunctionNode(
            new IdentifierNode(diagnosticMethod ?? methodName),
            parameters,
            returnType,
            body,
            isAsync: true,
            visibility: "pub",
            documentation: BuildDocstring(op), tail: result);
    }

    /// <summary>Builds the typed request, response bindings, and function result.</summary>
    /// <param name="op">The source HTTP operation.</param>
    /// <param name="arguments">Unique argument names retained across the signature, path and query serialization.</param>
    /// <param name="plan">The status policy and selected body schema for this operation.</param>
    /// <param name="callName">The diagnostic context binding for an observer entry point.</param>
    /// <param name="observerName">The observer parameter for an observer entry point.</param>
    /// <returns>The body statements and the tail expression returned by the function.</returns>
    /// <exception cref="NotSupportedException">The operation uses an unsupported path style or unresolved placeholder.</exception>
    private static (BlockNode Body, ExpressionNode Result) BuildBody(
        IrOperation op, Dictionary<IrParameter, string> arguments,
        ReqwestResponsePlan plan, string? callName, string? observerName)
    {
        var method = op.HttpMethod.ToLowerInvariant();
        var client = Ref("client");
        var urlReference = new RustBorrowNode(Ref("url"));
        var createRequest = method is "get" or "post" or "put" or "delete" or "patch" or "head"
            ? Call(Member(client, method), urlReference)
            : Call(Member(client, "request"), Member(Ref("reqwest::Method"), op.HttpMethod.ToUpperInvariant(), scope: true), urlReference);
        var req = Ref("req");
        var diagnostic = callName is null ? null : Ref(callName);
        var statements = new List<StatementNode>();
        if (diagnostic is not null && observerName is not null)
        {
            var metadata = Call(Ref($"{DiagnosticsModule}::Call::new"), Text(op.OriginalMethodName),
                Text(op.HttpMethod.ToUpperInvariant()), Text(op.Path.Split(['?', '#'], 2)[0]), Ref(observerName));
            statements.Add(new RustLetNode(diagnostic.Identifier, metadata, null, true));
            createRequest = Call(Member(diagnostic, "validate_request"), createRequest);
        }

        var url = BuildUrl(op, arguments, statements);
        statements.Add(new RustLetNode(new("url"), url, null, false));
        statements.Add(new RustLetNode(new("req"), diagnostic is null ? createRequest : new RustTryNode(createRequest),
            null, op.QueryParameters.Count > 0 || op.RequestBody is not null));

        if (op.QueryParameters.Count > 0)
        {
            var query = Ref("query");
            statements.Add(new RustLetNode(new("query"), Call(Member(Ref("Vec"), "new", scope: true)), null, true));
            foreach (var parameter in op.QueryParameters)
            {
                var argument = Ref(arguments[parameter]);
                var value = parameter.IsRequired ? argument : Ref("v");
                var formatted = new InterpolatedStringExpressionNode([value]);
                var entry = new RustTupleNode([Text(parameter.OriginalName), formatted]);
                var push = new ExpressionStatementNode(Call(Member(query, "push"), entry));
                statements.Add(parameter.IsRequired ? push :
                    new RustIfSomeNode(new("v"), new RustBorrowNode(argument), new BlockNode([push])));
            }
            statements.Add(Assign(req, Call(Member(req, "query"), new RustBorrowNode(query))));
        }

        if (op.RequestBody is not null)
            statements.Add(Assign(req, Call(Member(req, "json"), new RustBorrowNode(Ref("body")))));

        var response = Ref("response");
        var send = diagnostic is null ? Call(Member(req, "send")) : Call(Member(diagnostic, "send"), req);
        var awaitResponse = new AwaitExpressionNode(send);
        statements.Add(new RustLetNode(response.Identifier, diagnostic is null ? TryWithoutUrl(awaitResponse) : new RustTryNode(awaitResponse), null, false));

        var checkedStatus = diagnostic is null
            ? TryWithoutUrl(Call(Member(response, "error_for_status")))
            : new RustTryNode(Call(Member(diagnostic, "check_status"), response));
        if (plan.Payload is null)
        {
            statements.Add(new ExpressionStatementNode(checkedStatus));
            return (new BlockNode(statements), Call(Ref("Ok"), new RustTupleNode([])));
        }

        statements.Add(new RustLetNode(new("checked_response"), checkedStatus, null, false));
        if (plan.Optional)
            AddEmptyResponseGuard(statements, plan);
        var isBinaryReturn = plan.Payload is IrPrimitiveType
        {
            PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File
        };
        var receive = Call(Member(Ref("checked_response"), isBinaryReturn ? "bytes" : "json"));
        if (diagnostic is not null)
            receive = Call(Member(diagnostic, "read"), receive, new LiteralExpressionNode(!isBinaryReturn, LiteralKind.Boolean));
        var decode = new AwaitExpressionNode(receive);
        var resultName = isBinaryReturn ? "bytes" : "parsed";
        statements.Add(new RustLetNode(new(resultName), diagnostic is null ? TryWithoutUrl(decode) : new RustTryNode(decode), null, false));
        ExpressionNode result = Ref(resultName);
        if (isBinaryReturn)
            result = Call(Member(result, "to_vec"));
        if (plan.Optional)
            result = Call(Ref("Some"), result);
        return (new BlockNode(statements), Call(Ref("Ok"), result));
    }

    /// <summary>Returns None for a documented empty response before selecting the JSON or byte reader.</summary>
    /// <param name="statements">The operation body after Reqwest's native status check.</param>
    /// <param name="plan">The explicit status codes overriding the declared success range.</param>
    private static void AddEmptyResponseGuard(List<StatementNode> statements, ReqwestResponsePlan plan)
    {
        var responseStatus = Call(Member(Ref("checked_response"), "status"));
        var status = Ref("status");
        statements.Add(new RustLetNode(status.Identifier, Call(Member(responseStatus, "as_u16")), null, false));
        var comparison = plan.EmptyRange ? BinaryOperator.NotEqual : BinaryOperator.Equal;
        var combine = plan.EmptyRange ? BinaryOperator.LogicalAnd : BinaryOperator.LogicalOr;
        ExpressionNode? guard = plan.EmptyRange ? Call(Member(responseStatus, "is_success")) : null;
        foreach (var code in plan.Overrides)
        {
            var matches = new BinaryExpressionNode(status, comparison, new LiteralExpressionNode(code, LiteralKind.Number));
            guard = guard is null ? matches : new BinaryExpressionNode(guard, combine, matches);
        }
        statements.Add(new IfStatementNode(guard!, new BlockNode([new ReturnStatementNode(Call(Ref("Ok"), Ref("None")))])));
    }

    /// <summary>Builds the request URL from static path fragments and individually escaped argument bindings.</summary>
    /// <param name="operation">The unexpanded OpenAPI route.</param>
    /// <param name="arguments">The names chosen for this operation's formal parameters.</param>
    /// <param name="statements">The body that owns reusable escaped path segments.</param>
    /// <returns>The URL expression used by the Reqwest builder.</returns>
    /// <exception cref="NotSupportedException">The route contains an unsupported serialization style or unresolved placeholder.</exception>
    private static ExpressionNode BuildUrl(IrOperation operation, Dictionary<IrParameter, string> arguments,
        List<StatementNode> statements)
    {
        var names = arguments.Values.ToHashSet(StringComparer.Ordinal);
        var segments = new Dictionary<string, IdentifierExpressionNode>(StringComparer.Ordinal);
        var path = OpenApiPathExpressionBuilder.Build(operation, parameter =>
        {
            if (segments.TryGetValue(parameter.OriginalName, out var existing))
                return existing;

            var prefix = parameter.Style switch
            {
                null or IrParameterStyle.Simple => string.Empty,
                IrParameterStyle.Label => ".",
                IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
                _ => throw new NotSupportedException("Rust path parameters require simple, label or matrix style.")
            };
            var array = parameter.Type is IrArrayType;
            var separator = array && parameter.Explode == true && prefix.Length > 0 ? prefix : ",";
            var argument = new RustBorrowNode(Ref(arguments[parameter]));
            ExpressionNode values = array ? argument : Call(Ref("std::iter::once"), argument);
            var encode = Call(Ref("__valio_path::segment"), values, Text(prefix), Text(separator));
            var segment = Ref(UniqueName("__valio_segment" + segments.Count, names));
            statements.Add(new RustLetNode(segment.Identifier, encode, null, false));
            segments.Add(parameter.OriginalName, segment);
            return segment;
        });
        var parts = path.Parts.ToList();
        if (parts.OfType<LiteralExpressionNode>().Any(part => part.Value is string text && (text.Contains('{') || text.Contains('}'))))
            throw new NotSupportedException("Rust path templates require a declaration for each placeholder.");
        if (parts.Count > 0 && parts[0] is LiteralExpressionNode { Value: string leading })
            parts[0] = Text(leading.TrimStart('/'));

        return segments.Count == 0
            ? new InterpolatedStringExpressionNode([Ref("base_url"), Text("/"), .. parts])
            : Call(Ref("__valio_path::url"), Ref("base_url"), new InterpolatedStringExpressionNode(parts));
    }

    /// <summary>Reserves a helper name without shadowing a generated operation or parameter.</summary>
    /// <param name="candidate">The preferred helper name.</param>
    /// <param name="usedNames">The names already reserved in this scope.</param>
    /// <returns>The name reserved for the helper.</returns>
    private static string UniqueName(string candidate, HashSet<string> usedNames)
    {
        while (!usedNames.Add(candidate))
            candidate += "_";
        return candidate;
    }

    /// <summary>Propagates the original reqwest error without its potentially sensitive request URL.</summary>
    /// <param name="result">The fallible send, status check or payload read.</param>
    /// <returns>A try expression that strips the URL before returning an error to the caller.</returns>
    private static RustTryNode TryWithoutUrl(ExpressionNode result) =>
        new(Call(Member(result, "map_err"), Member(Ref("reqwest::Error"), "without_url", scope: true)));

    /// <summary>Assigns a value to a mutable binding.</summary>
    /// <param name="target">The binding being changed.</param>
    /// <param name="value">The new value of the binding.</param>
    /// <returns>The assignment statement.</returns>
    private static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new(new BinaryExpressionNode(target, BinaryOperator.Assign, value));

    /// <summary>Produces the emitted name shared by a formal parameter and its references.</summary>
    /// <param name="parameter">The parameter declared in OpenAPI.</param>
    /// <returns>The Rust identifier.</returns>
    private string ParameterName(IrParameter parameter) => RustReservedNames.Avoid(namingConverter.ToSnakeCase(parameter.Name));

    /// <summary>Creates a name reference.</summary>
    /// <param name="name">The Rust symbol name.</param>
    /// <returns>The reference expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Selects an instance member or a scoped associated member.</summary>
    /// <param name="target">The receiver or type.</param>
    /// <param name="name">The selected identifier.</param>
    /// <param name="scope">Whether to use Rust's scope operator.</param>
    /// <returns>The member expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode target, string name, bool scope = false) =>
        new(target, new(name), useScopeOperator: scope);

    /// <summary>Creates a call to the selected expression.</summary>
    /// <param name="target">The function to call.</param>
    /// <param name="arguments">The positional arguments.</param>
    /// <returns>The invocation expression.</returns>
    private static CallExpressionNode Call(ExpressionNode target, params ExpressionNode[] arguments) => new(target, arguments);

    /// <summary>Records the wire value as a string literal node.</summary>
    /// <param name="value">The original wire text.</param>
    /// <returns>The literal expression.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Combines the operation summary and description into Rust API documentation.</summary>
    /// <param name="op">The source operation.</param>
    /// <returns>The documentation node, using the HTTP method and route when the summary is missing.</returns>
    private static CommentNode? BuildDocstring(IrOperation op)
    {
        var text = !string.IsNullOrWhiteSpace(op.Summary)
            ? op.Summary!.Trim()
            : $"{op.HttpMethod} {op.Path}";
        if (!string.IsNullOrWhiteSpace(op.Description))
            text += "\n\n" + op.Description!.Trim();
        return new CommentNode(text, CommentKind.MultiLine);
    }

    /// <summary>Wraps a parameter type in a single optional layer.</summary>
    /// <param name="type">The input type, which may already be optional.</param>
    /// <returns>The corresponding option type.</returns>
    private static TypeNode EnsureOption(TypeNode type) =>
        type is GenericTypeNode g && g.Name.Name == "Option"
            ? type
            : new GenericTypeNode(new IdentifierNode("Option"), ImmutableList.Create<TypeNode>(type));

}
