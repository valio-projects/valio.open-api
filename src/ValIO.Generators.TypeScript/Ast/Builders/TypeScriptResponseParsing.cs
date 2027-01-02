using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.Models;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Connects a transport's response boundary to the shared parse policy.</summary>
internal static class TypeScriptResponseParsing
{
    /// <summary>The output module that owns the public parse error and hook contracts.</summary>
    internal const string ModulePath = "runtime/response-parse-error";

    /// <summary>The opt-in Axios operation diagnostic module.</summary>
    internal const string AxiosDiagnosticsModule = "runtime/axios-diagnostics";

    /// <summary>Determines whether an operation can decode a response under the opt-in policy.</summary>
    /// <param name="operation">The endpoint contract.</param>
    /// <param name="options">The TypeScript generation settings.</param>
    /// <param name="axios">Whether the operation uses the Axios-specific diagnostic policy.</param>
    /// <returns>True when a body-bearing operation opts into diagnostics or strict errors.</returns>
    internal static bool Enabled(IrOperation operation, TypeScriptGenerationOptions? options, bool axios = false) =>
        (options is { ThrowOnResponseParseError: true } or { EmitResponseParseErrorHook: true } or { DetailedValidation: true }
            || options?.UsesTransportDiagnostics(axios ? TypeScriptOptionIds.Transport.Axios : TypeScriptOptionIds.Transport.Fetch) == true)
        && !operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
        && operation.Responses.Any(response => response.Type is not null);

    /// <summary>Builds a relative module specifier from the configured operation location.</summary>
    /// <param name="fileOrganization">The generated client layout.</param>
    /// <param name="modulePath">The runtime module path relative to the output root.</param>
    /// <returns>A portable TypeScript module specifier.</returns>
    internal static string RelativeModule(FileOrganization? fileOrganization, string modulePath)
    {
        var clientsPath = fileOrganization?.ClientsPath ?? "api";
        var module = Path.GetRelativePath(Path.Combine(clientsPath, "operation"), modulePath).Replace('\\', '/');
        return module.StartsWith('.') ? module : $"./{module}";
    }

    /// <summary>Collects the runtime and optional hook type imports for an operation.</summary>
    /// <param name="fileOrganization">The configured endpoint source layout.</param>
    /// <param name="axios">Whether the operation uses the Axios transport.</param>
    /// <param name="emitHook">Whether the signature exposes a hook.</param>
    /// <param name="readsAxiosText">Whether Axios returns text for subsequent decoding.</param>
    /// <returns>The imports relative to the generated endpoint module.</returns>
    internal static IEnumerable<ImportNode> Imports(FileOrganization? fileOrganization, bool axios, bool emitHook, bool readsAxiosText = false)
    {
        var module = RelativeModule(fileOrganization, ModulePath);
        var names = new List<string> { "createValioResponseParser", "wasValioResponseParseErrorHandled" };
        if (!axios)
            names.AddRange(["readValioJson", "isValioResponseParseFailure"]);
        if (readsAxiosText)
            names.Add("readValioAxiosJson");
        if (emitHook)
            names.Add("withoutValioResponseParseHook");
        yield return new ImportNode(names.Select(name => new IdentifierNode(name)).ToArray(), module, ImportKind.Named);
        if (emitHook)
            yield return new ImportNode([new IdentifierNode("ValioResponseParseOptions")], module, ImportKind.Named, isTypeOnly: true);
    }

    /// <summary>Extends native caller options with the hook for this transport.</summary>
    /// <param name="requestOptions">The standard transport options type.</param>
    /// <param name="axios">Whether the hook receives Axios request and response types.</param>
    /// <returns>The request options intersection.</returns>
    internal static TypeNode OptionsType(TypeNode requestOptions, bool axios) => new IntersectionTypeNode([
        requestOptions,
        new GenericTypeNode(new IdentifierNode("ValioResponseParseOptions"), [
            new SimpleTypeNode(new IdentifierNode(axios ? "AxiosRequestConfig" : "RequestInit")),
            new SimpleTypeNode(new IdentifierNode(axios ? "AxiosResponse" : "Response"))
        ])
    ]);

    /// <summary>Removes the per-call callbacks before the request options are sent to the transport.</summary>
    /// <param name="options">The supplied request options.</param>
    /// <param name="emitHook">Whether the options type carries a hook.</param>
    /// <param name="stripObserver">Whether to remove the diagnostic observer from native options.</param>
    /// <returns>The request options without locally handled callbacks.</returns>
    internal static ExpressionNode RequestOptions(ExpressionNode options, bool emitHook, bool stripObserver = false)
    {
        var request = emitHook ? Call(Id("withoutValioResponseParseHook"), options) : options;
        return stripObserver ? TypeScriptCallDiagnostics.StripObserver(request) : request;
    }

    /// <summary>Initializes the parser with the actual Axios request and response.</summary>
    /// <param name="operation">The current operation contract.</param>
    /// <param name="options">The configured parse policy.</param>
    /// <param name="statements">The generated operation statements.</param>
    internal static void AddAxiosParser(IrOperation operation, TypeScriptGenerationOptions options, List<StatementNode> statements)
    {
        var request = Id("valioRequest");
        statements.Add(Local("valioRequest", Coalesce(Member(Id("response"), "config"), Id("axiosConfig"))));
        AddParser(operation, options, statements, "axios", request,
            Coalesce(Member(request, "url"), Str(operation.Path)),
            Call(Member(Id("Reflect"), "get"), Id("responseHeaders"), Id("name")));
    }

    /// <summary>Initializes the parser with the Fetch or Next.js request and response.</summary>
    /// <param name="operation">The current operation contract.</param>
    /// <param name="options">The configured parse policy.</param>
    /// <param name="statements">The generated operation statements.</param>
    /// <param name="transport">The included fetch transport.</param>
    /// <param name="request">The effective request options.</param>
    internal static void AddFetchParser(IrOperation operation, TypeScriptGenerationOptions options,
        List<StatementNode> statements, string transport, ExpressionNode request) =>
        AddParser(operation, options, statements, transport, request, Id("requestUrl"),
            Call(Member(Member(Id("response"), "headers"), "get"), Id("name")));

    /// <summary>Runs a synchronous JSON or schema parser with the effective error policy.</summary>
    /// <param name="phase">The decoding phase.</param>
    /// <param name="body">The parser invocation.</param>
    /// <returns>The wrapped operation, preserving its static type.</returns>
    internal static ExpressionNode Parse(string phase, ExpressionNode body) =>
        Call(Id("parseResponse"), Str(phase), new ArrowFunctionExpressionNode([], body));

    /// <summary>Determines when an empty JSON representation would invalidate a documented success.</summary>
    /// <remarks>The surrounding decoder already handles text, binary and bodyless representations separately.</remarks>
    /// <param name="operation">The contract that reserves exact responses before the remaining successful range.</param>
    /// <param name="status">The received status expression.</param>
    /// <returns>A predicate that leaves missing HTTP failure and unmatched fallback bodies available to callers.</returns>
    private static ExpressionNode RequiresSuccessBody(IrOperation operation, ExpressionNode status)
    {
        ExpressionNode? required = null;
        foreach (var response in TypeScriptResponseBody.Variants(operation))
        {
            if (response.Type is null || !TypeScriptResponseBody.IsSuccess(response.StatusCode))
                continue;
            var matches = TypeScriptResponseBody.MatchRepresentation(operation, status, response.StatusCode);
            required = required is null ? matches : new BinaryExpressionNode(required, BinaryOperator.LogicalOr, matches);
        }
        return required ?? new LiteralExpressionNode(false, LiteralKind.Boolean);
    }

    /// <summary>Reads Fetch JSON before applying its schema, preserving response-stream failures.</summary>
    /// <param name="operation">The endpoint that declares the required successful response bodies.</param>
    /// <param name="response">The received Fetch response.</param>
    /// <param name="exactNumbers">Whether the response uses the exact-number codec.</param>
    /// <returns>The asynchronous decoder invocation.</returns>
    internal static ExpressionNode ReadFetchJson(IrOperation operation, ExpressionNode response, bool exactNumbers) =>
        new AwaitExpressionNode(Call(Id("readValioJson"), response,
            exactNumbers ? TypeScriptExactJson.Runtime("parse") : Member(Id("JSON"), "parse"), Id("parseResponse"),
            RequiresSuccessBody(operation, Member(response, "status"))));

    /// <summary>Decodes Axios data if the body contains an applicable JSON representation.</summary>
    /// <param name="operation">The endpoint that declares the required successful response bodies.</param>
    /// <param name="status">The status of the response whose data is decoded.</param>
    /// <param name="data">The native Axios response data.</param>
    /// <param name="contentType">The received Content-Type header.</param>
    /// <param name="exactNumbers">Whether the response uses the exact-number codec.</param>
    /// <returns>The synchronous decoder invocation.</returns>
    internal static ExpressionNode ReadAxiosJson(IrOperation operation, ExpressionNode status, ExpressionNode data,
        ExpressionNode contentType, bool exactNumbers) =>
        Call(Id("readValioAxiosJson"), data, contentType,
            exactNumbers ? TypeScriptExactJson.Runtime("parse") : Member(Id("JSON"), "parse"), Id("parseResponse"),
            RequiresSuccessBody(operation, status));

    /// <summary>Converts a handled parse error into a non-successful result preserving the received status.</summary>
    /// <param name="statements">The operation including its full result dispatch.</param>
    /// <param name="bodyStart">The first statement of the body decoding and result dispatch.</param>
    /// <param name="includeHeaders">Whether the result exposes the native response headers.</param>
    /// <param name="detailedValidation">Whether to discard parser payloads and propagate structural diagnostics.</param>
    internal static void WrapResult(List<StatementNode> statements, int bodyStart, bool includeHeaders, bool detailedValidation)
    {
        var body = statements.GetRange(bodyStart, statements.Count - bodyStart);
        statements.RemoveRange(bodyStart, body.Count);
        var error = Id("error");
        var fallback = new ObjectLiteralExpressionNode([
            Property("status", Member(Id("response"), "status")), Property("body", Id("undefined")),
            Property("isSuccessful", new LiteralExpressionNode(false, LiteralKind.Boolean)),
            Property("isFailed", new LiteralExpressionNode(true, LiteralKind.Boolean))
        ]);
        statements.Add(new TryCatchStatementNode(new BlockNode(body), [
            new CatchClauseNode(new BlockNode([
                new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot,
                    Call(Id("wasValioResponseParseErrorHandled"), error)), new BlockNode([new ThrowStatementNode(
                        detailedValidation ? Call(Id("valioResponseFailure"), error) : error)])),
                new ReturnStatementNode(TypeScriptResponseHeaders.Attach(fallback, includeHeaders))
            ]), exceptionVariable: new IdentifierNode("error"))
        ]));
    }

    /// <summary>Emits one parser per received HTTP response and binds the caller's hook.</summary>
    /// <param name="operation">The current operation contract.</param>
    /// <param name="options">The configured parse policy.</param>
    /// <param name="statements">The generated operation statements.</param>
    /// <param name="transport">The transport name exposed to the hook.</param>
    /// <param name="request">The effective request object.</param>
    /// <param name="url">The client URL of the request.</param>
    /// <param name="readHeader">The generated lookup for a diagnostic response header.</param>
    private static void AddParser(IrOperation operation, TypeScriptGenerationOptions options, List<StatementNode> statements,
        string transport, ExpressionNode request, ExpressionNode url, ExpressionNode readHeader)
    {
        var method = Call(new MemberAccessExpressionNode(Member(request, "method"), new IdentifierNode("toUpperCase"), useOptionalChaining: true));
        var context = new ObjectLiteralExpressionNode([
            Property("transport", Str(transport)),
            Property("method", Coalesce(method, Str(operation.HttpMethod.ToUpperInvariant()))),
            Property("url", url), Property("request", request), Property("response", Id("response"))
        ]);
        var headerReader = new ArrowFunctionExpressionNode([new(new IdentifierNode("name"), type: null)], readHeader);
        var args = new List<ExpressionNode> { context, Str(operation.OriginalMethodName), headerReader,
            new LiteralExpressionNode(options.ThrowOnResponseParseError || options.DetailedValidation, LiteralKind.Boolean) };
        var hook = new MemberAccessExpressionNode(Id("options"), new IdentifierNode("onResponseParseError"), useOptionalChaining: true);
        if (options.UsesTransportDiagnostics(transport))
            args.Add(Call(Member(Id("valioCall"), "parseHook"), options.EmitResponseParseErrorHook ? hook : Id("undefined")));
        else if (options.EmitResponseParseErrorHook)
            args.Add(hook);
        statements.Add(Local("parseResponse", Call(Id("createValioResponseParser"), args.ToArray())));
    }

    /// <summary>Uses the fallback when the native transport did not supply a field.</summary>
    /// <param name="value">The optional native field.</param>
    /// <param name="fallback">The known request or operation field.</param>
    /// <returns>The nullish-coalescing expression.</returns>
    private static ExpressionNode Coalesce(ExpressionNode value, ExpressionNode fallback) =>
        new BinaryExpressionNode(value, BinaryOperator.NullishCoalescing, fallback);

    /// <summary>Builds a named generated local.</summary>
    /// <param name="name">The local identifier.</param>
    /// <param name="value">The initial value.</param>
    /// <returns>The local declaration.</returns>
    private static VariableDeclarationStatementNode Local(string name, ExpressionNode value) => new(new IdentifierNode(name), initializer: value);

    /// <summary>Builds a property of the generated context or result.</summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The assigned value.</param>
    /// <returns>The object property assignment.</returns>
    private static PropertyAssignmentNode Property(string name, ExpressionNode value) => new(new IdentifierNode(name), value);

    /// <summary>Builds a quoted string for the generated TypeScript source.</summary>
    /// <param name="value">The unescaped string value.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode Str(string value) => new(value, LiteralKind.String);
}
