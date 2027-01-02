using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Validation;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>
/// Builds HTTP endpoint parameter validation and the plain fetch transport implementation.
/// </summary>
public partial class TypeScriptAstBuilder
{
    private sealed class HttpParamSourcesContext
    {
        public List<StatementNode> LeadingStatements { get; } = new();
        public ExpressionNode? RouteSource { get; set; }
        public ExpressionNode? QuerySource { get; set; }
        public ExpressionNode? BodySource { get; set; }
        public ExpressionNode? HeadersSource { get; set; }
        public bool IsFlat { get; set; }

        /// <summary>
        /// Whether <see cref="QuerySource"/> may be <c>undefined</c> at runtime (drives optional chaining in the
        /// query-string build). Reset to <see langword="false"/> once the source is rebound to a validated
        /// <c>parsedQuery</c> local.
        /// </summary>
        public bool QueryMayBeUndefined { get; set; }
    }

    /// <summary>Prepares validated parameter groups and native multipart request data.</summary>
    /// <param name="operation">The operation whose request is generated.</param>
    /// <param name="diagnostics">Whether to mark the serialization boundary before constructing a form.</param>
    /// <returns>The parameter sources and statements needed by the endpoint.</returns>
    private HttpParamSourcesContext PrepareHttpParamSourcesWithOptionalZod(IrOperation operation, bool diagnostics = false)
    {
        var ctx = new HttpParamSourcesContext();

        // The flat/aggregate decision and per-group access are owned by TypeScriptParameterModel so the
        // fetch/axios bodies can never drift from the emitted params interface or the other transports. Route,
        // query and headers flatten to `params` when they are the sole group; the request body is always reached
        // via params.body / params.form (even in flat mode) — see TypeScriptParameterModel.BodyObject.
        var model = TypeScriptParameterModel.Create(operation);
        ctx.IsFlat = model.IsFlat;

        var rb = operation.RequestBody;
        var sources = TypeScriptParameterSources.Create(operation);
        if (_validation.IsEnabled)
            TypeScriptClientValidation.AddRequest(_validation, operation, _namingConverter.ToPascalCase(operation.MethodName),
                sources, ctx.LeadingStatements);
        if (diagnostics)
            ctx.LeadingStatements.Add(TypeScriptCallDiagnostics.Mark("serializing"));
        var bodySource = sources.BodySource;
        if (rb is { IsForm: true } && bodySource != null)
        {
            bodySource = TypeScriptFormBody.Build(rb, bodySource, ModelsByName, EnumNames, ctx.LeadingStatements);
            ctx.LeadingStatements.Add(CreateBlankLineStatement());
        }

        ctx.RouteSource = sources.RouteSource;
        ctx.QuerySource = sources.QuerySource;
        ctx.BodySource = bodySource;
        ctx.HeadersSource = sources.HeadersSource;
        ctx.QueryMayBeUndefined = sources.QuerySourceMayBeUndefined;
        return ctx;
    }

    /// <summary>
    /// Builds an identifier expression for TypeScript runtime globals and generated locals.
    /// </summary>
    /// <param name="name">The identifier name.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>
    /// Builds a member access expression for a generated TypeScript value.
    /// </summary>
    /// <param name="source">The object expression.</param>
    /// <param name="member">The member name.</param>
    /// <returns>The member access expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode source, string member) =>
        new(source, new IdentifierNode(member));

    /// <summary>
    /// Builds a TypeScript string literal expression.
    /// </summary>
    /// <param name="value">The literal value.</param>
    /// <returns>The string literal expression.</returns>
    private static LiteralExpressionNode Str(string value) => new(value, LiteralKind.String);

    /// <summary>Builds the Fetch or SolidStart operation with its optional per-call error boundary.</summary>
    /// <param name="operation">The operation whose request and response flow is generated.</param>
    /// <param name="transport">The transport reported by the generated diagnostic events.</param>
    /// <returns>The generated function body.</returns>
    private BlockNode BuildFetchFunctionBody(IrOperation operation, string transport)
    {
        var diagnostics = _options?.UsesTransportDiagnostics(transport) == true;
        var body = BuildFetchRequest(operation, diagnostics);
        return diagnostics ? TypeScriptCallDiagnostics.Guard(operation, transport, body) : body;
    }

    /// <summary>Builds request serialization, native Fetch invocation and status-specific result dispatch.</summary>
    /// <param name="operation">The operation contract.</param>
    /// <param name="diagnostics">Whether the operation reports diagnostic events.</param>
    /// <returns>The native request and response statements inside the optional error boundary.</returns>
    private BlockNode BuildFetchRequest(IrOperation operation, bool diagnostics)
    {
        var statements = new List<StatementNode>();
        var ctx = PrepareHttpParamSourcesWithOptionalZod(operation, diagnostics);
        statements.AddRange(ctx.LeadingStatements);

        var pathUrlExpr = TypeScriptRequestPath.BuildUrl(operation, ctx.RouteSource);
        // The URLSearchParams builder shared with Next.js skips absent optional params and handles encoding.
        var requestUrlExpr = TypeScriptQueryString.AppendQueryToUrl(
            operation, pathUrlExpr, ctx.QuerySource, ctx.QueryMayBeUndefined, statements);

        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("requestUrl"),
            type: null,
            initializer: requestUrlExpr));
        statements.Add(CreateBlankLineStatement());

        var methodUpper = operation.HttpMethod.ToUpperInvariant();
        var methodLiteral = new LiteralExpressionNode(methodUpper, LiteralKind.String);

        var parameterModel = TypeScriptParameterModel.Create(operation);
        var exactJsonNumbers = _options?.ExactJsonNumbers == true;

        var initProps = new List<PropertyAssignmentNode>
        {
            new(new IdentifierNode("method"), methodLiteral)
        };

        ExpressionNode? normalizedHeaders = null;
        if (ctx.HeadersSource != null || TypeScriptWireParameterObject.DefaultContentType(operation.RequestBody, includeJson: true) != null)
        {
            normalizedHeaders = TypeScriptFetchHeaders.Build(
                operation, ctx.HeadersSource, parameterModel.HeadersMayBeUndefined,
                new MemberAccessExpressionNode(Id("options"), new IdentifierNode("headers"), useOptionalChaining: true), statements);
        }

        if (operation.RequestBody != null && operation.RequestBody.IsJson && ctx.BodySource != null)
        {
            var jsonStringify = new CallExpressionNode(
                exactJsonNumbers
                    ? TypeScriptExactJson.Runtime("stringify")
                    : Member(Id("JSON"), "stringify"),
                new[] { ctx.BodySource }.ToImmutableList());
            initProps.Add(new PropertyAssignmentNode(new IdentifierNode("body"), jsonStringify));
        }
        else if (operation.RequestBody != null && ctx.BodySource != null)
        {
            // A typed non-JSON body source does not implement BodyInit directly. Cast through unknown because the
            // runtime caller supplies the concrete FormData, Blob, stream, or url-encoded body.
            var bodyCast = new CastExpressionNode(
                new SimpleTypeNode(new IdentifierNode("BodyInit"), isPrimitive: false),
                new CastExpressionNode(
                    new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: true),
                    TypeScriptRawBody.Encode(operation.RequestBody, ctx.BodySource),
                    useAsOperator: true),
                useAsOperator: true);
            initProps.Add(new PropertyAssignmentNode(new IdentifierNode("body"), bodyCast));
        }

        var signalRef = new IdentifierExpressionNode(new IdentifierNode("signal"));
        var signalSpread = new ConditionalExpressionNode(
            signalRef,
            new ObjectLiteralExpressionNode(new[]
            {
                new PropertyAssignmentNode(new IdentifierNode("signal"), signalRef)
            }.ToImmutableList()),
            new ObjectLiteralExpressionNode(ImmutableList<PropertyAssignmentNode>.Empty));

        var baseInit = new ObjectLiteralExpressionNode(initProps.ToImmutableList(), type: null, metadata: null, preferMultilineFormat: true);
        var optionsRef = new IdentifierExpressionNode(new IdentifierNode("options"));
        var emptyObj = new ObjectLiteralExpressionNode(ImmutableList<PropertyAssignmentNode>.Empty);
        var parsingPolicy = TypeScriptResponseParsing.Enabled(operation, _options);
        var emitHook = parsingPolicy && _options!.EmitResponseParseErrorHook;
        var optionsSpread = new BinaryExpressionNode(TypeScriptResponseParsing.RequestOptions(optionsRef, emitHook, diagnostics),
            BinaryOperator.NullishCoalescing, emptyObj);
        var placeholder = new IdentifierNode("_");
        var mergedProps = new List<PropertyAssignmentNode>
        {
            new PropertyAssignmentNode(placeholder, new IdentifierExpressionNode(new IdentifierNode("baseInit")), isSpread: true),
            new PropertyAssignmentNode(placeholder, optionsSpread, isSpread: true),
        };
        if (normalizedHeaders != null)
            mergedProps.Add(new PropertyAssignmentNode(new IdentifierNode("headers"), normalizedHeaders));
        mergedProps.Add(new PropertyAssignmentNode(placeholder, signalSpread, isSpread: true));
        var mergedInit = new ObjectLiteralExpressionNode(mergedProps.ToImmutableList(), type: null, metadata: null, preferMultilineFormat: true);

        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("baseInit"),
            type: new SimpleTypeNode(new IdentifierNode("RequestInit"), isPrimitive: false),
            initializer: baseInit));

        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("init"),
            type: new SimpleTypeNode(new IdentifierNode("RequestInit"), isPrimitive: false),
            initializer: mergedInit));

        var fetchName = GetFetchImplementationName();
        statements.Add(TypeScriptHttpClientInjection.Declaration(fetchName));
        var useResultType = operation.Responses.Any(response => response.Type != null);
        var operationReturnType = useResultType
            ? new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: false)
            : ExtractReturnType(operation.Responses);
        var isVoid = !useResultType && operationReturnType is SimpleTypeNode { Name.Name: "void" };
        AddFetchExchange(statements, Id("init"), diagnostics, isVoid);
        if (isVoid)
            return new BlockNode(statements.ToImmutableList());

        statements.Add(CreateBlankLineStatement());

        var responseRef = Id("response");
        var includeResponseHeaders = _options?.IncludeResponseHeaders == true;
        if (parsingPolicy)
        {
            if (includeResponseHeaders)
                statements.AddRange(TypeScriptResponseHeaders.ReadFetch(Member(responseRef, "headers")));
            TypeScriptResponseParsing.AddFetchParser(operation, _options!, statements, "fetch", Id("init"));
        }
        var bodyStart = statements.Count;
        var preserveFailureMetadata = includeResponseHeaders || parsingPolicy;
        var decodeBody = parsingPolicy
            ? TypeScriptResponseParsing.ReadFetchJson(operation, responseRef, exactJsonNumbers)
            : exactJsonNumbers ? TypeScriptExactJson.DecodeFetchResponse(responseRef)
                : new AwaitExpressionNode(new CallExpressionNode(Member(responseRef, "json"), []));

        TypeScriptResponseMedia.AddContentTypeGuards(operation, responseRef,
            new CallExpressionNode(Member(Member(responseRef, "headers"), "get"), [Str("content-type")]), statements, preserveFailureMetadata);
        var failureFallback = preserveFailureMetadata ? TypeScriptResponseBody.AddFetchFailureFallback(operation, responseRef, statements) : null;
        if (diagnostics)
            statements.Add(TypeScriptCallDiagnostics.Mark("reading"));
        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("responseData"), type: null,
            initializer: TypeScriptResponseBody.ReadFetch(operation, responseRef, decodeBody, failureFallback, Member(Id("init"), "signal"),
                preserveFailureMetadata, preserveParseErrors: parsingPolicy, diagnostics: diagnostics)));
        if (diagnostics)
            statements.Add(TypeScriptCallDiagnostics.Mark("decoded", Id("responseData")));
        statements.Add(CreateBlankLineStatement());

        if (useResultType)
        {
            if (includeResponseHeaders && !parsingPolicy)
                statements.AddRange(TypeScriptResponseHeaders.ReadFetch(Member(Id("response"), "headers")));

            statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("responseStatus"),
                initializer: Member(Id("response"), "status")));
            var responseStatusRef = Id("responseStatus");
            var responseDataRef = new IdentifierExpressionNode(new IdentifierNode("responseData"));
            var hasResponseData = TypeScriptResponseBody.AddResponseDataAvailability(operation, responseDataRef,
                statements, preserveFailureMetadata);
            var resultType = TypeScriptResultsAstBuilder.ComposeResultTypeName(
                _namingConverter, operation.MethodName, _options?.ResultTypePrefix, _options?.ResultTypeSuffix);
            foreach (var resp in TypeScriptResponseBody.Variants(operation))
            {
                var isSuccessful = TypeScriptResponseBody.IsSuccess(resp.StatusCode);
                var parseCall = TypeScriptResponseMedia.SelectBody(operation, resp, variant => BuildStatusResultBody(operation, variant, responseDataRef));
                var responseBranch = new List<StatementNode>();
                if (_validation.IsEnabled && resp.Type != null && !ReferenceEquals(parseCall, responseDataRef))
                {
                    if (diagnostics && resp.Type != null)
                        responseBranch.Add(TypeScriptCallDiagnostics.Mark("validating"));
                    if (parsingPolicy)
                        parseCall = TypeScriptResponseParsing.Parse("schema", parseCall);
                    else if (includeResponseHeaders)
                        parseCall = TypeScriptResponseBody.ValidateFailure(resp, parseCall);
                }
                parseCall = TypeScriptResponseBody.BindResultBody(parseCall, responseBranch);

                var returnObj = new ObjectLiteralExpressionNode(new[]
                {
                    new PropertyAssignmentNode(new IdentifierNode("status"),
                        TypeScriptResponseBody.ResultStatus(resp, responseStatusRef)),
                    new PropertyAssignmentNode(new IdentifierNode("body"), parseCall),
                    new PropertyAssignmentNode(new IdentifierNode("isSuccessful"),
                        new LiteralExpressionNode(isSuccessful, LiteralKind.Boolean)),
                    new PropertyAssignmentNode(new IdentifierNode("isFailed"),
                        new LiteralExpressionNode(!isSuccessful, LiteralKind.Boolean))
                }.ToImmutableList());

                var condition = TypeScriptResponseBody.MatchStatus(resp, responseStatusRef, hasResponseData);

                responseBranch.Add(new ReturnStatementNode(TypeScriptResponseBody.Result(resp,
                    TypeScriptResponseHeaders.Attach(returnObj, includeResponseHeaders), resultType)));
                statements.Add(new IfStatementNode(
                    condition,
                    new BlockNode(responseBranch),
                    null));
            }

            statements.Add(new ReturnStatementNode(
                TypeScriptResponseHeaders.Attach(new ObjectLiteralExpressionNode(new[]
                {
                    new PropertyAssignmentNode(new IdentifierNode("status"), responseStatusRef),
                    new PropertyAssignmentNode(new IdentifierNode("body"), responseDataRef),
                    // The catch-all is typed as a literal failure to keep the union discriminable.
                    new PropertyAssignmentNode(new IdentifierNode("isSuccessful"),
                        new LiteralExpressionNode(false, LiteralKind.Boolean)),
                    new PropertyAssignmentNode(new IdentifierNode("isFailed"),
                        new LiteralExpressionNode(true, LiteralKind.Boolean))
                }.ToImmutableList()), includeResponseHeaders)));
            if (parsingPolicy)
                TypeScriptResponseParsing.WrapResult(statements, bodyStart, includeResponseHeaders, _validation.DetailedValidation);
        }
        else if (operationReturnType is not SimpleTypeNode { Name.Name: "void" })
        {
            if (_validation.IsEnabled)
            {
                var successResponse = operation.Responses.FirstOrDefault(r =>
                    int.TryParse(r.StatusCode, out var code) && code >= 200 && code < 300);
                if (successResponse?.Type is IrModelReference responseModelRef)
                {
                    var parseCall = CreateParseCall($"{responseModelRef.ModelName}Schema",
                        new IdentifierExpressionNode(new IdentifierNode("responseData")));
                    statements.Add(new VariableDeclarationStatementNode(
                        new IdentifierNode("parsedResponse"),
                        type: null,
                        initializer: parseCall));
                    statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("parsedResponse"))));
                }
                else
                {
                    statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("responseData"))));
                }
            }
            else
            {
                statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("responseData"))));
            }
        }

        return new BlockNode(statements.ToImmutableList());
    }

    /// <summary>Emits one native request for Fetch, SolidStart or Next.js, preserving the void HTTP error contract.</summary>
    /// <param name="statements">The operation statements receiving the native exchange.</param>
    /// <param name="init">The effective request options after caller overrides and cancellation.</param>
    /// <param name="diagnostics">Whether to observe the request and its response headers.</param>
    /// <param name="isVoid">Whether to complete the operation without reading a response body.</param>
    internal static void AddFetchExchange(List<StatementNode> statements, ExpressionNode init, bool diagnostics, bool isVoid)
    {
        if (diagnostics)
            statements.Add(TypeScriptCallDiagnostics.Mark("sending", Member(init, "headers"), Member(init, "signal")));
        var fetchCall = new CallExpressionNode(Id("httpClient"), [Id("requestUrl"), init]);
        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("response"), type: null, initializer: new AwaitExpressionNode(fetchCall)));
        var response = Id("response");
        var status = Member(response, "status");
        if (diagnostics)
            statements.Add(TypeScriptCallDiagnostics.Mark("received", status, Member(response, "headers")));
        if (!isVoid)
            return;

        if (diagnostics)
            statements.Add(TypeScriptCallDiagnostics.Mark("decoded"));
        var message = new TemplateLiteralExpressionNode([new TemplateLiteralPart("HTTP "), new TemplateLiteralPart(status)]);
        statements.Add(new IfStatementNode(
            new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "ok")),
            new BlockNode([new ThrowStatementNode(new CallExpressionNode(Id("Error"), [message], isNewExpression: true))])));
    }

    private string GetFetchImplementationName() => "fetch";
}
