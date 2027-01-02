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
using ValIO.Core.IR.Utilities;
using ValIO.Generators.FSharp.Ast.Nodes;

namespace ValIO.Generators.FSharp.Ast.Builders;

/// <summary>
/// Builds an F# module of RestSharp-based functions (one let-binding per operation)
/// for one <see cref="IrClient"/>.
/// </summary>
/// <param name="namingConverter">The operation identifier converter.</param>
/// <param name="typeMapper">The F# type mapper.</param>
public sealed partial class RestSharpClientAstBuilder(INamingConverter namingConverter, FSharpIrTypeMapper typeMapper)
{
    /// <summary>Identifies enum references whose generated union cases expose their original wire literals.</summary>
    /// <value>The enum type names in this document.</value>
    internal IReadOnlySet<string> EnumNames { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Builds asynchronous functions using the caller-owned RestClient pipeline.</summary>
    /// <param name="client">The operations grouped into the generated API module.</param>
    /// <param name="moduleName">The fully qualified output module.</param>
    /// <returns>A client module with explicit model imports and cancellation-aware operations.</returns>
    /// <exception cref="InvalidOperationException">A path parameter and its placeholder do not agree.</exception>
    /// <exception cref="NotSupportedException">The parameter style or combination of success payloads cannot be represented.</exception>
    public FSharpFileNode BuildFile(IrClient client, string moduleName) => BuildFile(client, moduleName, null);

    /// <summary>Builds operations and optionally instruments their request and response boundaries.</summary>
    /// <param name="client">The operations grouped into the generated API module.</param>
    /// <param name="moduleName">The fully qualified output module.</param>
    /// <param name="diagnosticsModule">The generated runtime module, or null when diagnostics are disabled.</param>
    /// <returns>A client module with a companion function per operation when diagnostics are enabled.</returns>
    /// <exception cref="InvalidOperationException">A path parameter and its placeholder do not agree.</exception>
    /// <exception cref="NotSupportedException">The parameter style or combination of success payloads cannot be represented.</exception>
    public FSharpFileNode BuildFile(IrClient client, string moduleName, string? diagnosticsModule)
    {
        var functions = new List<DeclarationNode>(client.Operations.Count);
        var boundNames = client.Operations.Select(operation => OperationName(operation)).ToHashSet(StringComparer.Ordinal);
        foreach (var op in client.Operations)
        {
            functions.AddRange(BuildFunctions(op, boundNames, diagnosticsModule));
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

    /// <summary>Builds the standard operation and an optional overload-style companion accepting call options.</summary>
    /// <param name="op">The operation to generate.</param>
    /// <param name="boundNames">The public operation and companion names reserved in the same module.</param>
    /// <param name="diagnosticsModule">The generated runtime module, or null when diagnostics are disabled.</param>
    /// <returns>The executable F# declarations in dependency order.</returns>
    /// <exception cref="InvalidOperationException">The operation has an invalid path template.</exception>
    /// <exception cref="NotSupportedException">A parameter style or success payload cannot be represented by this operation.</exception>
    private IEnumerable<FSharpFunctionNode> BuildFunctions(IrOperation op, HashSet<string> boundNames, string? diagnosticsModule)
    {
        var methodName = OperationName(op);
        var parameters = new List<FSharpFunctionNode.Parameter>
        {
            // First parameter is always the RestSharp client instance.
            new("client", new SimpleTypeNode(new IdentifierNode("RestClient"))),
        };
        var localNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "client", "cancellationToken", "req", "response", "__valioOptions", "__valioCall",
            "isNull", "box", "string", "ignore", "int", "not", "raise", "task", "__valioItem", "__valioDecoded", "__valioPath", "__valioLabel",
        };
        if (op.RequestBody is not null)
            localNames.Add("body");
        var bindings = new Dictionary<IrParameter, string>(ReferenceEqualityComparer.Instance);

        foreach (var p in op.PathParameters)
        {
            var name = BindName(p, localNames);
            bindings.Add(p, name);
            parameters.Add(new FSharpFunctionNode.Parameter(name, typeMapper.MapType(p.Type)));
        }

        if (op.RequestBody != null)
        {
            var bodyType = typeMapper.MapType(op.RequestBody.Type);
            if (!op.RequestBody.IsRequired && bodyType is not NullableTypeNode)
                bodyType = new NullableTypeNode(bodyType);
            parameters.Add(new FSharpFunctionNode.Parameter("body", bodyType));
        }

        foreach (var p in op.QueryParameters.Concat(op.HeaderParameters))
        {
            var name = BindName(p, localNames);
            bindings.Add(p, name);
            var mapped = typeMapper.MapType(p.Type);
            if (!p.IsRequired && mapped is not NullableTypeNode)
                mapped = new NullableTypeNode(mapped);
            parameters.Add(new FSharpFunctionNode.Parameter(name, mapped));
        }

        parameters.Add(new FSharpFunctionNode.Parameter("cancellationToken", new SimpleTypeNode(new IdentifierNode("CancellationToken"))));
        var (resultType, bodyless) = ResolveSuccessBody(op);
        var payload = resultType ?? new SimpleTypeNode(new IdentifierNode("unit"));
        if (bodyless is not null)
            payload = new NullableTypeNode(payload);
        TypeNode returnType = new GenericTypeNode(new IdentifierNode("Task"), [payload]);

        var body = BuildFunctionBody(op, methodName, resultType, bodyless, diagnosticsModule, bindings);
        if (diagnosticsModule is not null)
        {
            var companion = namingConverter.ToCamelCase(op.MethodName) + "WithDiagnostics";
            while (!boundNames.Add(companion))
                companion += "_";

            var optionsType = new SimpleTypeNode(new IdentifierNode($"{diagnosticsModule}.ValioCallOptions"));
            yield return new FSharpFunctionNode(new IdentifierNode(companion),
                [new("__valioOptions", optionsType), .. parameters], returnType, body,
                documentation: new CommentNode($"Executes {methodName} with a per-call diagnostic observer.", CommentKind.SingleLine));

            ExpressionNode call = new FSharpApplicationNode(Ref(companion), Ref($"{diagnosticsModule}.ValioCallOptions.Default"));
            foreach (var parameter in parameters)
                call = new FSharpApplicationNode(call, Ref(parameter.Name));
            body = new BlockNode([new ExpressionStatementNode(call)]);
        }

        yield return new FSharpFunctionNode(
            new IdentifierNode(methodName),
            parameters,
            returnType,
            body,
            documentation: BuildDocstring(op, bodyless is not null));
    }

    /// <summary>Determines the shared success type and selects bodyless responses before invoking a serializer.</summary>
    /// <param name="operation">The operation with exact statuses and optional 2XX fallback.</param>
    /// <returns>The payload type and a condition for returning None when only some statuses carry a body.</returns>
    /// <exception cref="NotSupportedException">Two different payload types would require an explicit result union.</exception>
    private (TypeNode? Type, ExpressionNode? Bodyless) ResolveSuccessBody(IrOperation operation)
    {
        if (operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return (null, null);

        var wildcard = operation.Responses.FirstOrDefault(response =>
            response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        var exact = operation.Responses.Where(response =>
            int.TryParse(response.StatusCode, out var status) && status is >= 200 and < 300).ToArray();
        var typed = exact.Where(HasSuccessBody).ToArray();
        var bodyType = typed.FirstOrDefault()?.Type ?? wildcard?.Type;
        if (bodyType is null)
            return (null, null);
        if (typed.Any(response => !IrTypeComparer.AreSemanticallyEqual(bodyType, response.Type, ignorePresence: false)) ||
            wildcard?.Type is { } family && !IrTypeComparer.AreSemanticallyEqual(bodyType, family, ignorePresence: false))
            throw new NotSupportedException($"F# operation '{operation.MethodName}' has different success body types and requires an explicit result union.");

        var emptyFamily = wildcard is { Type: null };
        var statuses = emptyFamily
            ? typed.Select(response => response.StatusCode)
            : exact.Where(response => !HasSuccessBody(response)).Select(response => response.StatusCode);
        if (wildcard?.Type is not null)
            statuses = statuses.Concat(["204", "205"]);

        var status = Apply("int", Member(Ref("response"), "StatusCode"));
        ExpressionNode? condition = null;
        foreach (var code in statuses.Distinct(StringComparer.Ordinal))
        {
            var matches = new BinaryExpressionNode(status, emptyFamily ? BinaryOperator.NotEqual : BinaryOperator.Equal,
                new LiteralExpressionNode(int.Parse(code, System.Globalization.CultureInfo.InvariantCulture), LiteralKind.Number));
            condition = condition is null ? matches :
                new BinaryExpressionNode(condition, emptyFamily ? BinaryOperator.LogicalAnd : BinaryOperator.LogicalOr, matches);
        }
        return (typeMapper.MapType(bodyType), condition);
    }

    /// <summary>Excludes statuses that always prohibit a body, even if a schema was supplied.</summary>
    /// <param name="response">An exact successful response declaration.</param>
    /// <returns>True when the contract supplies a response schema for a status that allows a payload.</returns>
    private static bool HasSuccessBody(IrResponse response) =>
        response.StatusCode is not ("204" or "205") && response.Type is not null;

    /// <summary>Builds request construction and typed asynchronous response handling.</summary>
    /// <param name="op">The operation whose parameters retain their original wire names.</param>
    /// <param name="methodName">The emitted operation name used in diagnostics.</param>
    /// <param name="responseType">The selected success type, or null for bodyless operations.</param>
    /// <param name="bodyless">The status predicate for an operation with both typed and bodyless successes.</param>
    /// <param name="diagnosticsModule">The runtime module that observes this computation, when enabled.</param>
    /// <param name="bindings">The unique local name bound to each source wire parameter.</param>
    /// <returns>The AST for the RestSharp computation.</returns>
    private BlockNode BuildFunctionBody(IrOperation op, string methodName, TypeNode? responseType, ExpressionNode? bodyless, string? diagnosticsModule,
        IReadOnlyDictionary<IrParameter, string> bindings)
    {
        var cancellation = Ref("cancellationToken");
        var verifyCancellation = new ExpressionStatementNode(Call(Member(cancellation, "ThrowIfCancellationRequested")));
        var request = Ref("req");
        var path = BuildPath(op, bindings);
        var statements = new List<StatementNode>
        {
            verifyCancellation,
            RequireArgument("client", "client", $"{methodName} requires a RestClient."),
        };
        foreach (var parameter in op.PathParameters.Concat(op.QueryParameters).Concat(op.HeaderParameters))
        {
            if (parameter.IsRequired && NeedsNullGuard(parameter.Type))
                statements.Add(RequireArgument(bindings[parameter], parameter.OriginalName,
                    $"{methodName} requires a non-null request parameter."));
        }
        if (op.RequestBody is { IsRequired: true } body && NeedsNullGuard(body.Type))
            statements.Add(RequireArgument("body", "body", $"{methodName} requires a non-null request body."));

        if (diagnosticsModule is not null)
            statements.Add(Observe("Serializing"));
        if (op.PathParameters.Count > 0)
        {
            // Validate the completed segment. Two adjacent placeholders can form a dot segment together.
            statements.Add(new VariableDeclarationStatementNode(new("__valioPath"), initializer: path));
            path = Ref("__valioPath");
            var invalid = Call(Ref("System.Text.RegularExpressions.Regex.IsMatch"), path,
                Text(@"(?:^|/)(?:[.]|%2[eE]){1,2}(?:/|$)"));
            statements.Add(RejectIf(invalid, Call(Ref("System.ArgumentException"),
                Text($"{methodName} cannot send a path with a dot segment."))));
        }
        var route = Call(Ref("RestRequest"), path, Member(Ref("Method"), ToMethodCase(op.HttpMethod)));
        statements.Add(new VariableDeclarationStatementNode(new("req"), initializer: route));
        foreach (var parameter in op.QueryParameters)
            statements.Add(BindParameter(parameter, bindings[parameter], query: true));

        foreach (var parameter in op.HeaderParameters)
            statements.Add(BindParameter(parameter, bindings[parameter], query: false));

        if (op.RequestBody is not null)
        {
            var required = op.RequestBody.IsRequired;
            var writeBody = Ignore(Call(Member(request, "AddJsonBody"), Ref(required ? "body" : "v")));
            statements.Add(required ? writeBody : new FSharpMatchOptionNode(Ref("body"), new("v"), writeBody));
        }

        if (diagnosticsModule is not null)
            statements.Add(Observe("Attach", request));
        var send = new CallExpressionNode(Member(Ref("client"), "ExecuteAsync"), [request, cancellation],
            genericTypeArgument: bodyless is null ? responseType : null);
        statements.Add(new FSharpAwaitBindingNode(new("response"), send));
        var response = Ref("response");
        if (diagnosticsModule is not null)
            statements.Add(Observe("Completed", response));
        statements.Add(verifyCancellation);

        var status = Member(response, "StatusCode");
        var httpError = Ref("System.Net.Http.HttpRequestException");
        var statusCode = Apply("int", status);
        var noStatus = new BinaryExpressionNode(statusCode, BinaryOperator.Equal, new LiteralExpressionNode(0, LiteralKind.Number));
        var noInnerError = new LiteralExpressionNode(null, LiteralKind.Null);
        var knownStatus = Call(Ref("Nullable"), status);
        var nativeError = Member(response, "ErrorException");
        ExpressionNode cause = diagnosticsModule is null ? noInnerError : nativeError;
        var timeoutMessage = Text($"{methodName} timed out.");
        var noStatusMessage = Text($"{methodName} failed before receiving an HTTP status.");
        // FSI 10 can emit invalid IL for a conditional constructor inside a task's raise expression.
        var timeoutError = diagnosticsModule is null
            ? Call(httpError, timeoutMessage)
            : Call(httpError, timeoutMessage, cause, Member(Ref("__valioCall"), "StatusCode"));
        var noStatusError = diagnosticsModule is null ? Call(httpError, noStatusMessage) : Call(httpError, noStatusMessage, cause);
        statements.Add(RejectIf(new BinaryExpressionNode(Member(response, "ResponseStatus"), BinaryOperator.Equal,
            Member(Ref("ResponseStatus"), "TimedOut")), timeoutError));
        statements.Add(RejectIf(noStatus, noStatusError));
        // HTTP status and decoding failures are distinct. The opt-in wrapper retains the cause for programmatic inspection.
        var message = new InterpolatedStringExpressionNode([Text($"{methodName} failed with HTTP "), statusCode, Text(".")]);
        statements.Add(RejectIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "IsSuccessStatusCode")),
            Call(httpError, message, cause, knownStatus)));
        if (responseType is null || bodyless is not null)
            statements.Add(RejectIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "IsSuccessful")),
                Call(httpError, Text($"{methodName} could not process the HTTP response."), cause, knownStatus)));
        if (responseType is null)
        {
            statements.Add(new ReturnStatementNode());
        }
        else
        {
            var typed = new List<StatementNode>();
            var decoded = bodyless is null ? response : Ref("__valioDecoded");
            if (bodyless is not null)
            {
                var deserialize = new CallExpressionNode(Member(Ref("client"), "Deserialize"), [response, cancellation],
                    genericTypeArgument: responseType);
                typed.Add(new FSharpAwaitBindingNode(decoded.Identifier, deserialize));
                if (diagnosticsModule is not null)
                    typed.Add(Observe("Completed", decoded));
                typed.Add(verifyCancellation);
            }
            var decodeError = Member(decoded, "ErrorException");
            ExpressionNode decodeCause = diagnosticsModule is null ? noInnerError : decodeError;
            typed.Add(RejectIf(new BinaryExpressionNode(decodeError, BinaryOperator.NotEqual, noInnerError),
                Call(httpError, Text($"{methodName} could not deserialize the response body."), decodeCause, knownStatus)));
            typed.Add(RejectIf(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(decoded, "IsSuccessful")),
                Call(httpError, Text($"{methodName} could not process the HTTP response."), decodeCause, knownStatus)));
            var data = Member(decoded, "Data");
            if (diagnosticsModule is not null)
                typed.Add(Observe("ValidatingResponse"));
            // RestSharp can return the default value of a scalar when it skips an empty response.
            typed.Add(RejectIf(Call(Ref("System.String.IsNullOrWhiteSpace"), Member(decoded, "Content")),
                Call(Ref("System.IO.InvalidDataException"), Text($"{methodName} expected a non-empty response body."))));
            if (responseType is not NullableTypeNode)
                typed.Add(RejectIf(Apply("isNull", Apply("box", data)),
                    Call(Ref("System.IO.InvalidDataException"), Text($"{methodName} received null for a non-nullable response."))));
            typed.Add(new ReturnStatementNode(bodyless is null ? data : Apply("Some", data)));
            if (bodyless is null)
                statements.AddRange(typed);
            else
                statements.Add(new IfStatementNode(bodyless, new BlockNode([new ReturnStatementNode(Ref("None"))]), new BlockNode(typed)));
        }

        var task = new FSharpTaskExpressionNode(new BlockNode(statements));
        if (diagnosticsModule is null)
            return new BlockNode([new ExpressionStatementNode(task)]);

        var start = Call(Ref($"{diagnosticsModule}.RestSharpCall"), Text(op.OriginalMethodName),
            Text(op.HttpMethod.ToUpperInvariant()), Text(op.Path), Ref("__valioOptions"), cancellation);
        return new BlockNode([
            new VariableDeclarationStatementNode(new("__valioCall"), initializer: start),
            Observe("Run", task),
        ]);
    }

    /// <summary>Produces a local F# identifier for an operation declaration.</summary>
    /// <param name="operation">The source operation.</param>
    /// <returns>The normalized F# name, escaping a keyword when required.</returns>
    private string OperationName(IrOperation operation) => FSharpReservedNames.Avoid(namingConverter.ToCamelCase(operation.MethodName));

    /// <summary>Emits an observation or the diagnostic wrapper around the actual RestSharp task.</summary>
    /// <param name="member">The member of the per-call diagnostic state.</param>
    /// <param name="arguments">The values visible at this boundary.</param>
    /// <returns>The executable call as a statement.</returns>
    private static ExpressionStatementNode Observe(string member, params ExpressionNode[] arguments) =>
        new(Call(Member(Ref("__valioCall"), member), arguments));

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

    /// <summary>Builds a required write or skips an omitted query parameter or header.</summary>
    /// <param name="parameter">The declared parameter and serialization style.</param>
    /// <param name="name">The unique local identifier used by the function declaration.</param>
    /// <param name="query">Whether the destination is the URL query instead of a request header.</param>
    /// <returns>A write statement or a match on the optional argument.</returns>
    private StatementNode BindParameter(IrParameter parameter, string name, bool query)
    {
        var optional = !parameter.IsRequired;
        var argument = Ref(optional ? "v" : name);
        var type = optional ? UnwrapOption(parameter.Type) : parameter.Type;
        var write = WriteParameter(parameter, argument, type, query);
        return optional ? new FSharpMatchOptionNode(Ref(name), new("v"), write) : write;
    }

    /// <summary>Reserves a distinct F# identifier for a wire parameter that may collide with another local.</summary>
    /// <param name="parameter">The source parameter.</param>
    /// <param name="localNames">The identifiers already allocated within the operation.</param>
    /// <returns>The same unique name for the declaration, guard, and request serialization.</returns>
    private string BindName(IrParameter parameter, HashSet<string> localNames)
    {
        var name = namingConverter.ToCamelCase(parameter.Name);
        while (!localNames.Add(name))
            name += "_";
        return FSharpReservedNames.Avoid(name);
    }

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
    /// <param name="mixed">Whether the operation may succeed without its declared payload.</param>
    /// <returns>The generated F# XML documentation.</returns>
    private static CommentNode? BuildDocstring(IrOperation op, bool mixed)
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
        if (mixed)
            sb.AppendLine().Append("Returns None for a bodyless status and Some for a decoded success body.");
        return new CommentNode(sb.ToString(), CommentKind.MultiLine);
    }
}
