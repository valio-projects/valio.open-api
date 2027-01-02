using System.Text;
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
using ValIO.Generators.Python.Ast.Nodes;
using ValIO.Generators.Python.Options;

namespace ValIO.Generators.Python.Ast.Builders;

/// <summary>
/// Builds HTTPX client facades that borrow the application's configured transport and authentication pipeline.
/// </summary>
/// <param name="documentContext">The finalized document context shared by the generation request.</param>
/// <param name="namingConverter">The converter for generated identifiers.</param>
/// <param name="typeMapper">The mapper for request and response annotations.</param>
public sealed class HttpxClientAstBuilder(IrDocumentContext documentContext, INamingConverter namingConverter, PythonIrTypeMapper typeMapper) : AstBuilderBase(documentContext)
{

    /// <summary>Builds a client module using runtime imports for request and response validation.</summary>
    /// <param name="client">The grouped operations to generate.</param>
    /// <param name="options">The Python client generation mode.</param>
    /// <returns>The generated module containing an injected HTTPX client facade.</returns>
    /// <exception cref="NotSupportedException">An operation declares incompatible success schemas or an unsupported path representation.</exception>
    public PythonModuleNode BuildModule(
        IrClient client,
        PythonGenerationOptions options)
    {
        var isAsync = options.HttpxMode == PythonOptionIds.HttpxMode.Async;
        var className = ToClassName(client.Name);

        var modelImports = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var datetimeImports = new SortedSet<string>(StringComparer.Ordinal);
        var uuidNeeded = false;
        var anyNeeded = false;

        var methods = new List<DeclarationNode>();
        foreach (var op in client.Operations)
        {
            var method = BuildOperationMethod(
                op,
                isAsync,
                options.TransportDiagnostics,
                modelImports,
                datetimeImports,
                ref uuidNeeded,
                ref anyNeeded);
            methods.Add(method);
        }

        var ctor = BuildConstructor(isAsync, options.TransportDiagnostics);
        methods.Insert(0, ctor);

        var imports = new List<PythonImportNode>();

        var typingNames = new List<string> { "get_type_hints" };
        if (anyNeeded) typingNames.Add("Any");
        if (typingNames.Count > 0)
            imports.Add(new PythonImportNode("typing", typingNames));

        if (datetimeImports.Count > 0)
            imports.Add(new PythonImportNode("datetime", datetimeImports.ToList()));

        if (uuidNeeded)
            imports.Add(new PythonImportNode("uuid", new[] { "UUID" }));

        imports.Add(new PythonImportNode("httpx", names: Array.Empty<string>()));
        imports.Add(new PythonImportNode("pydantic", new[] { "TypeAdapter" }));
        if (options.TransportDiagnostics)
            imports.Add(new PythonImportNode(".", ["transport_diagnostics"], alias: "_valio_diagnostics"));
        var helpers = new List<DeclarationNode>();
        var paths = client.Operations.SelectMany(operation => operation.PathParameters).ToArray();
        if (paths.Length > 0)
        {
            imports.Add(new PythonImportNode("urllib.parse", new[] { "quote" }));
            helpers.Add(BuildPathSegment());
            if (paths.Any(parameter => PathType(parameter.Type) is IrArrayType))
                helpers.Add(BuildPathList());
        }

        foreach (var kvp in modelImports)
            imports.Add(new PythonImportNode(kvp.Value, new[] { kvp.Key }));

        var typeCheckingImports = new List<PythonImportNode>();

        var classNode = new PythonClassDeclarationNode(
            new IdentifierNode(className),
            baseClasses: null,
            members: methods,
            documentation: BuildClientDocstring(client));

        return new PythonModuleNode(
            declarations: [.. helpers, classNode],
            imports: imports,
            typeCheckingImports: typeCheckingImports,
            futureImports: new[] { new PythonImportNode("__future__", new[] { "annotations" }) });
    }

    /// <summary>Documents the caller-owned HTTPX pipeline and cancellation behavior.</summary>
    /// <param name="client">The source client group.</param>
    /// <returns>The generated class documentation.</returns>
    private static CommentNode BuildClientDocstring(IrClient client) =>
        new CommentNode($"HTTP client for {client.Name}.\n\nBorrows the supplied HTTPX client; the caller owns its lifetime.\nConfigure headers, Auth, event_hooks, and timeouts on that client.\nAsync calls propagate asyncio cancellation through the HTTPX transport.", CommentKind.MultiLine);

    /// <summary>Builds a constructor borrowing an existing HTTPX client without closing it.</summary>
    /// <param name="isAsync">Whether the facade uses an asynchronous HTTPX client.</param>
    /// <param name="diagnostics">Whether the caller may register an observer.</param>
    /// <returns>The generated injected-client constructor.</returns>
    private static PythonFunctionDeclarationNode BuildConstructor(bool isAsync, bool diagnostics)
    {
        var clientAnnotation = new SimpleTypeNode(
            new IdentifierNode(isAsync ? "httpx.AsyncClient" : "httpx.Client"),
            isPrimitive: true);

        var parameters = new List<PythonParameterNode>
        {
            new PythonParameterNode(new IdentifierNode("self")),
            new PythonParameterNode(new IdentifierNode("client"), clientAnnotation),
        };
        var assignments = new List<StatementNode> { Assign(Member(Ref("self"), "_client"), Ref("client")) };
        if (diagnostics)
        {
            var annotation = AddNone(new SimpleTypeNode(new("_valio_diagnostics.ValioObserver")));
            parameters.Add(new PythonParameterNode(new("on_valio_diagnostic"), annotation, "None"));
            assignments.Add(Assign(Member(Ref("self"), "_on_valio_diagnostic"), Ref("on_valio_diagnostic")));
        }

        return new PythonFunctionDeclarationNode(
            new IdentifierNode("__init__"),
            parameters,
            returnType: new SimpleTypeNode(new IdentifierNode("None"), isPrimitive: true),
            body: new BlockNode(assignments));
    }

    /// <summary>Builds a typed operation whose transport calls use the borrowed HTTPX pipeline.</summary>
    /// <param name="op">The operation to generate.</param>
    /// <param name="isAsync">Whether transport calls are awaited.</param>
    /// <param name="diagnostics">Whether to generate the per-call observer context.</param>
    /// <param name="modelImports">The runtime declaration imports collected for the module.</param>
    /// <param name="datetimeImports">The required standard date and time imports.</param>
    /// <param name="uuidNeeded">Whether UUID annotations require an import.</param>
    /// <param name="anyNeeded">Whether unconstrained annotations require an import.</param>
    /// <returns>The generated Python operation declaration.</returns>
    /// <exception cref="NotSupportedException">Successful responses have incompatible types or the path cannot be encoded.</exception>
    private PythonFunctionDeclarationNode BuildOperationMethod(
        IrOperation op,
        bool isAsync,
        bool diagnostics,
        SortedDictionary<string, string> modelImports,
        SortedSet<string> datetimeImports,
        ref bool uuidNeeded,
        ref bool anyNeeded)
    {
        var methodName = namingConverter.ToSnakeCase(op.MethodName);
        methodName = PythonKeywords.Avoid(methodName);

        var parameters = new List<PythonParameterNode>
        {
            new PythonParameterNode(new IdentifierNode("self"))
        };

        foreach (var p in op.PathParameters)
        {
            var wireType = PathType(p.Type);
            var annotation = typeMapper.MapType(wireType);
            if (AllowsNull(p.Type))
                annotation = AddNone(annotation);
            ScanForImports(wireType, modelImports,
                datetimeImports, ref uuidNeeded, ref anyNeeded);
            parameters.Add(new PythonParameterNode(
                new IdentifierNode(PythonKeywords.Avoid(namingConverter.ToSnakeCase(p.Name))),
                annotation));
        }

        if (op.RequestBody is { IsRequired: true })
        {
            var annotation = RequestBodyType(op.RequestBody);
            ScanForImports(op.RequestBody.Type, modelImports,
                datetimeImports, ref uuidNeeded, ref anyNeeded);
            parameters.Add(new PythonParameterNode(
                new IdentifierNode("body"),
                annotation));
        }

        foreach (var p in op.QueryParameters.Concat(op.HeaderParameters).OrderBy(parameter => !parameter.IsRequired))
        {
            var annotation = typeMapper.MapType(p.Type);
            ScanForImports(p.Type, modelImports,
                datetimeImports, ref uuidNeeded, ref anyNeeded);
            string? defaultValue = null;
            if (!p.IsRequired)
            {
                annotation = AddNone(annotation);
                defaultValue = "None";
            }
            parameters.Add(new PythonParameterNode(
                new IdentifierNode(PythonKeywords.Avoid(namingConverter.ToSnakeCase(p.Name))),
                annotation,
                defaultValue));
        }

        if (op.RequestBody is { IsRequired: false } optionalBody)
        {
            var annotation = AddNone(RequestBodyType(optionalBody));
            ScanForImports(optionalBody.Type, modelImports,
                datetimeImports, ref uuidNeeded, ref anyNeeded);
            parameters.Add(new PythonParameterNode(new IdentifierNode("body"), annotation, "None"));
        }

        var successfulResponses = op.Responses.Where(response => response.StatusCode.StartsWith('2')).ToArray();
        var representations = successfulResponses.Where(item => HasBody(op, item)).ToArray();
        var successResponse = representations.FirstOrDefault();
        if (successResponse?.Type is { } selectedType && representations.Any(response =>
                response.Type is not null && !IrTypeComparer.AreSemanticallyEqual(selectedType, response.Type, ignorePresence: false)))
            throw new NotSupportedException($"Python operation '{op.MethodName}' declares incompatible successful response bodies.");
        var payloads = representations.SelectMany(Payloads).ToArray();
        var types = new List<IrType>();
        foreach (var payload in payloads)
        {
            if (types.Any(type => IrTypeComparer.AreSemanticallyEqual(type, payload.Type, ignorePresence: false)))
                continue;
            types.Add(payload.Type);
            ScanForImports(payload.Type, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
        }
        TypeNode returnType = types.Count switch
        {
            0 => new SimpleTypeNode(new("None"), isPrimitive: true),
            1 => typeMapper.MapType(types[0]),
            _ => new UnionTypeNode([.. types.Select(typeMapper.MapType)])
        };
        var bodyless = representations.Length != successfulResponses.Length ||
                       representations.Any(item => item.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        if (bodyless && types.Count > 0)
            returnType = AddNone(returnType);

        var body = BuildMethodBody(op, isAsync, payloads, bodyless || types.Count > 1, methodName, diagnostics);

        return new PythonFunctionDeclarationNode(
            new IdentifierNode(methodName),
            parameters,
            returnType: returnType,
            body: diagnostics ? ObserveFailures(op, body) : body,
            isAsync: isAsync,
            documentation: BuildOperationDocstring(op));
    }

    /// <summary>Combines source documentation into a generated operation docstring.</summary>
    /// <param name="op">The operation containing the source summary and description.</param>
    /// <returns>The operation documentation, falling back to its HTTP method and path.</returns>
    private static CommentNode? BuildOperationDocstring(IrOperation op)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(op.Summary)) sb.Append(op.Summary!.Trim());
        if (!string.IsNullOrWhiteSpace(op.Description))
        {
            if (sb.Length > 0) sb.AppendLine().AppendLine();
            sb.Append(op.Description!.Trim());
        }
        if (sb.Length == 0) sb.Append($"{op.HttpMethod} {op.Path}");
        return new CommentNode(sb.ToString(), CommentKind.MultiLine);
    }

    /// <summary>Builds HTTPX wire calls and validates successful typed response bodies.</summary>
    /// <param name="op">The operation with source wire names and transport metadata.</param>
    /// <param name="isAsync">Whether to await the HTTPX operation.</param>
    /// <param name="payloads">The declared successful representations ordered by status and media preference.</param>
    /// <param name="narrowType">Whether each reader must validate a narrower schema than the method's return annotation.</param>
    /// <param name="methodName">The generated method whose annotations supply adapter types.</param>
    /// <param name="diagnostics">Whether to track request and response stages around the native calls.</param>
    /// <returns>The function statements in execution order.</returns>
    /// <exception cref="NotSupportedException">A path parameter cannot be represented by the supported scalar and array styles.</exception>
    private BlockNode BuildMethodBody(IrOperation op, bool isAsync, IReadOnlyList<ResponsePayload> payloads,
        bool narrowType, string methodName, bool diagnostics)
    {
        var statements = new List<StatementNode>();
        foreach (var (parameters, location) in new[] { (op.PathParameters, "path"), (op.QueryParameters, "query"), (op.HeaderParameters, "header") })
        {
            foreach (var parameter in parameters)
            {
                if (parameter.IsRequired && !AllowsNull(parameter.Type))
                    statements.Add(RequireValue(ParameterName(parameter), methodName, $"{location} parameter '{parameter.OriginalName}'"));
            }
        }
        if (op.RequestBody is { IsRequired: true } requiredBody && !AllowsNull(requiredBody.Type))
            statements.Add(RequireValue("body", methodName, "request body"));

        if (diagnostics)
            statements.Add(Observe("serializing"));

        var path = OpenApiPathExpressionBuilder.Build(op, PathParameter);
        if (diagnostics)
            statements.Add(Local("_valio_path", path));
        var arguments = new List<ExpressionNode> { diagnostics ? Ref("_valio_path") : path };
        if (op.QueryParameters.Count > 0)
        {
            statements.AddRange(WriteWireParameters("params", op.QueryParameters, toString: false));
            arguments.Add(Keyword("params", Ref("params")));
        }
        var explicitNull = op.RequestBody is { IsRequired: true, IsJson: true } nullable && AllowsNull(nullable.Type);
        var rawBody = op.RequestBody is { IsForm: false, IsJson: false };
        var hasHeaders = op.HeaderParameters.Count > 0 || rawBody || explicitNull;
        if (hasHeaders)
        {
            statements.AddRange(WriteWireParameters("headers", op.HeaderParameters, toString: true));
            if ((rawBody || explicitNull) && !op.HeaderParameters.Any(parameter =>
                    parameter.OriginalName.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            {
                var media = Assign(new IndexAccessExpressionNode(Ref("headers"), Text("Content-Type")),
                    Text(op.RequestBody!.ContentType ?? "application/json"));
                statements.Add(op.RequestBody.IsRequired ? media : new IfStatementNode(Present(Ref("body")), new BlockNode([media])));
            }
            arguments.Add(Keyword("headers", Ref("headers")));
        }

        if (op.RequestBody is { } requestBody)
        {
            var body = Ref("body");
            if (requestBody.IsJson || requestBody.ContentType is null)
            {
                var adapter = TypeAdapter(methodName, "body");
                var encoded = Call(Member(adapter, "dump_python"), body, Keyword("mode", Text("json")),
                    Keyword("by_alias", Boolean(true)), Keyword("exclude_unset", Boolean(true)));
                if (requestBody.IsRequired && !explicitNull)
                {
                    if (diagnostics)
                        statements.Add(Local("_valio_body", encoded));
                    arguments.Add(Keyword("json", diagnostics ? Ref("_valio_body") : encoded));
                }
                else
                {
                    // HTTPX interprets json=None as no body, so send required JSON null explicitly.
                    var optional = new ConditionalExpressionNode(Present(body),
                        new PythonDictionaryExpressionNode([(Text("json"), encoded)]),
                        new PythonDictionaryExpressionNode(explicitNull ? [(Text("content"), Text("null"))] : []));
                    statements.Add(Local("body_args", optional));
                    arguments.Add(new PythonKeywordUnpackNode(Ref("body_args")));
                }
            }
            else
            {
                var argument = requestBody.IsFormUrlEncoded ? "data" : requestBody.IsMultipartFormData ? "files" : "content";
                arguments.Add(Keyword(argument, body));
            }
        }

        var client = Member(Ref("self"), "_client");
        if (diagnostics)
            statements.Add(Observe("sending", client, hasHeaders ? Ref("headers") : None()));
        // Preserve the borrowed client's verb overrides, authentication, retries and event hooks.
        var verb = op.HttpMethod.ToLowerInvariant();
        if (verb is "trace" or "connect" || op.RequestBody != null && verb is "get" or "options" or "head" or "delete")
        {
            arguments.Insert(0, Text(op.HttpMethod.ToUpperInvariant()));
            verb = "request";
        }
        var send = new CallExpressionNode(Member(client, verb), arguments);
        statements.Add(Local("response", isAsync ? new AwaitExpressionNode(send) : send));
        var response = Ref("response");
        if (diagnostics)
            statements.Add(Observe("received", response));
        statements.Add(new ExpressionStatementNode(Call(Member(response, "raise_for_status"))));

        var status = Member(response, "status_code");
        var request = Member(response, "request");
        AddResponseGuards(op, statements, diagnostics);
        if (payloads.Count == 0)
        {
            statements.Add(new ReturnStatementNode(None()));
            return new BlockNode(statements);
        }
        statements.Add(ReturnNoneIf(Equal(status, Number(204))));
        statements.Add(ReturnNoneIf(Equal(status, Number(205))));
        statements.Add(ReturnNoneIf(Equal(Member(request, "method"), Text("HEAD"))));
        if (payloads.Any(payload => !payload.Primary))
        {
            var header = Call(Member(Member(response, "headers"), "get"), Text("content-type"), Text(""));
            var media = new IndexAccessExpressionNode(Call(Member(header, "split"), Text(";"), Number(1)), Number(0));
            statements.Add(Local("_valio_media", Call(Member(Call(Member(media, "strip")), "lower"))));
        }
        // Check the negotiated alternatives first. A missing Content-Type keeps the original first representation.
        foreach (var item in payloads.Where(payload => !payload.Primary))
        {
            if (SuccessCondition(op, item.Response) is not { } statusMatch) continue;
            var isMedia = Equal(Ref("_valio_media"), Text(item.Media));
            statements.Add(new IfStatementNode(new BinaryExpressionNode(statusMatch, BinaryOperator.LogicalAnd, isMedia),
                ReadPayload(item, methodName, diagnostics, narrowType)));
        }
        var primary = payloads[0];
        foreach (var item in payloads.Where(payload => payload.Primary && payload.IsText != primary.IsText))
            if (SuccessCondition(op, item.Response) is { } matches)
                statements.Add(new IfStatementNode(matches, ReadPayload(item, methodName, diagnostics, narrowType)));
        statements.AddRange(ReadPayload(primary, methodName, diagnostics, narrowType).Statements);
        return new BlockNode(statements);
    }

    /// <summary>Pairs a response status with the media and schema used by its HTTPX reader.</summary>
    /// <param name="Response">The status declaration for exact or wildcard selection.</param>
    /// <param name="Media">The normalized media type without parameters.</param>
    /// <param name="Type">The payload schema independent of other representations.</param>
    /// <param name="Primary">Whether this is the first declared representation for the status.</param>
    private sealed record ResponsePayload(IrResponse Response, string Media, IrType Type, bool Primary)
    {
        /// <summary>Gets whether HTTPX provides the input to validation as decoded text.</summary>
        /// <value>True for text media, including text/plain with a declared scalar schema.</value>
        public bool IsText => Media.StartsWith("text/", StringComparison.Ordinal);
    }

    /// <summary>Retains the primary representation and any typed alternatives supplied by the reader.</summary>
    /// <param name="response">A successful response known to have a body schema.</param>
    /// <returns>One reader specification per declared representation with a known schema.</returns>
    private static IEnumerable<ResponsePayload> Payloads(IrResponse response)
    {
        var media = response.ContentTypes.FirstOrDefault() ?? "";
        yield return CreatePayload(response, media, response.Type!, true);
        foreach (var item in response.MediaTypes.Skip(1))
            if (item.Type is { } type)
                yield return CreatePayload(response, item.Name, type, false);
    }

    /// <summary>Keeps the declared and validated Python types consistent with the HTTPX wire reader.</summary>
    /// <param name="response">The enclosing success status.</param>
    /// <param name="media">The declared media type, including any optional parameters.</param>
    /// <param name="type">The schema provided by the reader.</param>
    /// <param name="primary">Whether this is the default representation for the status.</param>
    /// <returns>The normalized representation, always using bytes for raw octet streams.</returns>
    private static ResponsePayload CreatePayload(IrResponse response, string media, IrType type, bool primary) =>
        new(response, media.Split(';', 2)[0].Trim().ToLowerInvariant(),
            IsOctetStream(media) ? new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary } : type, primary);

    /// <summary>Decodes a single response representation and validates text and JSON against its schema.</summary>
    /// <param name="item">The selected successful representation.</param>
    /// <param name="methodName">The generated operation used for type hints and decoder diagnostics.</param>
    /// <param name="diagnostics">Whether to emit parsing and validation phases.</param>
    /// <param name="narrowType">Whether to validate against the specific representation's annotation.</param>
    /// <returns>Statements that return the typed value or propagate the native decoder error.</returns>
    private BlockNode ReadPayload(ResponsePayload item, string methodName, bool diagnostics, bool narrowType)
    {
        var response = Ref("response");
        if (item.Type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null or IrPrimitiveKind.Void })
            return new BlockNode([new ReturnStatementNode(None())]);
        if (IrTypeQueries.UnwrapNullableOptional(item.Type) is IrPrimitiveType
            { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File })
            return new BlockNode([new ReturnStatementNode(Member(response, "content"))]);

        var statements = new List<StatementNode>();
        if (item.IsText)
            statements.Add(Local("payload", Member(response, "text")));
        else
        {
            if (diagnostics)
                statements.Add(Observe("parsing"));
            // Python 3.10 lacks exception notes. Keep the original decoder exception type in both modes.
            var note = Call(Member(Ref("error"), "add_note"), Text($"{methodName}: expected a valid JSON response body."));
            var annotate = new IfStatementNode(Call(Ref("hasattr"), Ref("error"), Text("add_note")),
                new BlockNode([new ExpressionStatementNode(note)]));
            statements.Add(new TryCatchStatementNode(
                new BlockNode([Local("payload", Call(Member(response, "json")))]),
                [new CatchClauseNode(new BlockNode([annotate, new ThrowStatementNode()]),
                    new SimpleTypeNode(new("ValueError")), new("error"))]));
        }
        var payload = Ref("payload");
        if (diagnostics)
            statements.Add(Observe("validating", payload));
        var referencedName = TryGetSimpleModelName(item.Type);
        var responseModelName = referencedName is not null && ModelsByName.ContainsKey(referencedName) ? referencedName : null;
        if (responseModelName is not null && item.Type is IrNullableType or IrOptionalType)
            statements.Add(ReturnNoneIf(new BinaryExpressionNode(payload, BinaryOperator.Is, None())));
        var payloadType = narrowType ? typeMapper.MapType(item.Type) : null;
        var validate = responseModelName is not null
            ? Member(Ref(responseModelName), "model_validate")
            : Member(TypeAdapter(methodName, "return", hideInput: true, payloadType), "validate_python");
        statements.Add(new ReturnStatementNode(Call(validate, payload)));
        return new BlockNode(statements);
    }

    /// <summary>Recognizes a raw binary representation, including optional media parameters.</summary>
    /// <param name="media">The content type from the OpenAPI contract.</param>
    /// <returns>Whether HTTPX should expose the original bytes.</returns>
    private static bool IsOctetStream(string? media) =>
        string.Equals(media?.Split(';', 2)[0].Trim(), "application/octet-stream", StringComparison.OrdinalIgnoreCase);

    /// <summary>Keeps raw octet streams binary even when their schema omits the binary format.</summary>
    /// <param name="body">The selected request representation.</param>
    /// <returns>The annotation accepted by the HTTPX content argument or the generated model serializer.</returns>
    private TypeNode RequestBodyType(IrRequestBody body) => IsOctetStream(body.ContentType)
        ? new SimpleTypeNode(new("bytes"), isPrimitive: true)
        : typeMapper.MapType(body.Type);

    /// <summary>Determines whether an operation can consume a declared response payload.</summary>
    /// <param name="operation">The operation whose HTTP method governs payload handling.</param>
    /// <param name="response">The declared response, including its status code.</param>
    /// <returns>False for HEAD, content-free statuses and responses without a body schema.</returns>
    private static bool HasBody(IrOperation operation, IrResponse response) =>
        !operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase) &&
        response.StatusCode is not ("204" or "205") &&
        response.Type is not (null or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void });

    /// <summary>Matches a successful response, giving exact statuses precedence over the 2XX range.</summary>
    /// <param name="operation">The operation declaring the available status codes.</param>
    /// <param name="response">The exact or range response to match.</param>
    /// <returns>The HTTPX status test, or null for a response outside the success range.</returns>
    private static ExpressionNode? SuccessCondition(IrOperation operation, IrResponse response)
    {
        var status = Member(Ref("response"), "status_code");
        if (int.TryParse(response.StatusCode, out var code) && code is >= 200 and < 300)
            return Equal(status, Number(code));
        if (!response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase))
            return null;

        ExpressionNode range = Member(Ref("response"), "is_success");
        foreach (var other in operation.Responses)
        {
            if (int.TryParse(other.StatusCode, out var exact) && exact is >= 200 and < 300)
                range = new BinaryExpressionNode(range, BinaryOperator.LogicalAnd,
                    new BinaryExpressionNode(status, BinaryOperator.NotEqual, Number(exact)));
        }
        return range;
    }

    /// <summary>Checks mandatory response headers before skipping explicitly bodyless success cases.</summary>
    /// <param name="operation">The contract that owns the response declarations.</param>
    /// <param name="statements">The operation body immediately after HTTP status handling.</param>
    /// <param name="diagnostics">Whether to identify missing headers as contract failures.</param>
    private static void AddResponseGuards(IrOperation operation, List<StatementNode> statements, bool diagnostics)
    {
        var response = Ref("response");
        foreach (var item in operation.Responses)
        {
            if (SuccessCondition(operation, item) is not { } matches) continue;
            var guards = new List<StatementNode>();
            foreach (var header in item.Headers.Where(header => header.IsRequired))
            {
                var value = Call(Member(Member(response, "headers"), "get"), Text(header.Name));
                var failure = new ThrowStatementNode(Call(Ref("ValueError"), Text($"Required response header '{header.Name}' is missing.")));
                guards.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.Is, None()),
                    new BlockNode(diagnostics ? [Observe("validating", None()), failure] : [failure])));
            }
            if (!HasBody(operation, item) && item.StatusCode is not ("204" or "205") &&
                operation.Responses.Any(other => other.StatusCode.StartsWith('2') && HasBody(operation, other)))
                guards.Add(new ReturnStatementNode(None()));
            if (guards.Count > 0)
                statements.Add(new IfStatementNode(matches, new BlockNode(guards)));
        }
    }

    /// <summary>Tracks a single invocation and rethrows native errors, including asynchronous cancellation.</summary>
    /// <param name="op">The source operation with its original identifier and unexpanded path.</param>
    /// <param name="body">The generated operation including every early return.</param>
    /// <returns>The local observer context and guarded operation.</returns>
    private static BlockNode ObserveFailures(IrOperation op, BlockNode body)
    {
        var call = Member(Ref("_valio_diagnostics"), "ValioCall");
        var context = Local("_valio_call", Call(call, Text(op.OriginalMethodName), Text(op.HttpMethod.ToUpperInvariant()),
            Text(op.Path.Split('?', '#')[0]), Member(Ref("self"), "_on_valio_diagnostic")));
        var handler = new CatchClauseNode(
            new BlockNode([Observe("failure", Ref("_valio_error")), new ThrowStatementNode()]),
            new SimpleTypeNode(new("BaseException")), new("_valio_error"));
        return new BlockNode([context, new TryCatchStatementNode(body, [handler])]);
    }

    /// <summary>Marks an observed transition at its corresponding HTTPX or Pydantic call site.</summary>
    /// <param name="method">The diagnostics runtime method.</param>
    /// <param name="arguments">The values available at this stage.</param>
    /// <returns>An invocation statement on the local call context.</returns>
    private static ExpressionStatementNode Observe(string method, params ExpressionNode[] arguments) =>
        new(Call(Member(Ref("_valio_call"), method), arguments));

    /// <summary>Recognizes explicit nullability independently from required argument presence.</summary>
    /// <param name="type">The declared parameter or body schema.</param>
    /// <returns>Whether Python None is an allowed value.</returns>
    private static bool AllowsNull(IrType type) => type switch
    {
        IrNullableType => true,
        IrOptionalType optional => AllowsNull(optional.InnerType),
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null or IrPrimitiveKind.Any } => true,
        IrUnionType union => union.Types.Any(AllowsNull),
        IrIntersectionType intersection => intersection.Types.All(AllowsNull),
        _ => false
    };

    /// <summary>Rejects None before string conversion or HTTPX omission can hide a missing value.</summary>
    /// <param name="argument">The generated Python argument identifier.</param>
    /// <param name="method">The operation identifier used in the diagnostic.</param>
    /// <param name="source">The location and wire name, independent of the supplied value.</param>
    /// <returns>A standalone guard with a value-free exception message.</returns>
    private static IfStatementNode RequireValue(string argument, string method, string source) =>
        new(new BinaryExpressionNode(Ref(argument), BinaryOperator.Is, None()),
            new BlockNode([new ThrowStatementNode(Call(Ref("ValueError"), Text($"{method}: {source} is required.")))]));

    /// <summary>Terminates one bodyless case before JSON parsing.</summary>
    /// <param name="condition">The status, method or null-payload test.</param>
    /// <returns>A guard with its own return statement.</returns>
    private static IfStatementNode ReturnNoneIf(ExpressionNode condition) =>
        new(condition, new BlockNode([new ReturnStatementNode(None())]));

    /// <summary>Places present arguments in a wire dictionary, retaining their original names.</summary>
    /// <param name="dictionary">The local dictionary identifier.</param>
    /// <param name="parameters">The query or header parameter declarations.</param>
    /// <param name="toString">Whether transport values must be strings.</param>
    /// <returns>The declaration followed by the assignments for supplied values.</returns>
    private IEnumerable<StatementNode> WriteWireParameters(string dictionary, IEnumerable<IrParameter> parameters, bool toString)
    {
        yield return Local(dictionary, new PythonDictionaryExpressionNode([]));
        foreach (var parameter in parameters)
        {
            var argument = Ref(ParameterName(parameter));
            var target = new IndexAccessExpressionNode(Ref(dictionary), Text(parameter.OriginalName));
            ExpressionNode value = toString ? Call(Ref("str"), argument) : argument;
            if (IrTypeQueries.UnwrapNullableOptional(parameter.Type) is IrArrayType array &&
                (toString || parameter.Explode == false || parameter.Style is IrParameterStyle.SpaceDelimited or IrParameterStyle.PipeDelimited))
            {
                var separator = parameter.Style switch
                {
                    IrParameterStyle.SpaceDelimited => " ",
                    IrParameterStyle.PipeDelimited => "|",
                    _ => ","
                };
                var strings = Call(Ref("map"), Ref("str"), argument);
                if (IrTypeQueries.UnwrapNullableOptional(array.ElementType) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean })
                    strings = Call(Ref("map"), Member(Ref("str"), "lower"), strings);
                value = Call(Member(Text(separator), "join"), strings);
            }
            var assignment = Assign(target, value);
            yield return parameter.IsRequired ? assignment : new IfStatementNode(Present(argument), new BlockNode([assignment]));
        }
    }

    /// <summary>Encodes each scalar once and protects standalone dot segments from HTTPX path normalization.</summary>
    /// <returns>The private helper shared by scalar and array substitutions in this module.</returns>
    private static PythonFunctionDeclarationNode BuildPathSegment()
    {
        var value = Ref("value");
        var encoded = Ref("encoded");
        var dotSegment = new BinaryExpressionNode(Equal(encoded, Text(".")), BinaryOperator.LogicalOr, Equal(encoded, Text("..")));
        return new PythonFunctionDeclarationNode(new("_valio_path_segment"),
            [new PythonParameterNode(new("value"), new SimpleTypeNode(new("object"), isPrimitive: true))],
            new SimpleTypeNode(new("str"), isPrimitive: true),
            new BlockNode([
                new IfStatementNode(Call(Ref("isinstance"), value, Ref("bool")), new BlockNode([
                    new ReturnStatementNode(Call(Member(Call(Ref("str"), value), "lower")))
                ])),
                Local("encoded", Call(Ref("quote"), Call(Ref("str"), value), Keyword("safe", Text("")))),
                new IfStatementNode(dotSegment, new BlockNode([
                    new ReturnStatementNode(Call(Member(encoded, "replace"), Text("."), Text("%2E")))
                ])),
                new ReturnStatementNode(encoded)
            ]));
    }

    /// <summary>Encodes array items before adding the style delimiter, keeping literal dots distinct from label separators.</summary>
    /// <returns>A module-level function independent of operation parameters that may shadow Python builtins.</returns>
    private static PythonFunctionDeclarationNode BuildPathList()
    {
        var separator = Ref("separator");
        var item = Ref("item");
        var encoded = Call(Ref("_valio_path_segment"), item);
        var parts = Ref("parts");
        var text = new SimpleTypeNode(new("str"), isPrimitive: true);
        return new PythonFunctionDeclarationNode(new("_valio_path_list"),
            [new(new("values"), new SimpleTypeNode(new("list"), isPrimitive: true)), new(new("separator"), text)],
            text, new BlockNode([
                Local("parts", Call(Ref("list"))),
                new ForEachStatementNode(item.Identifier, Ref("values"), new BlockNode([
                    Local("encoded", encoded),
                    new IfStatementNode(Equal(separator, Text(".")), new BlockNode([
                        Assign(Ref("encoded"), Call(Member(Ref("encoded"), "replace"), Text("."), Text("%2E")))
                    ])),
                    new ExpressionStatementNode(Call(Member(parts, "append"), Ref("encoded")))
                ])),
                new ReturnStatementNode(Call(Member(separator, "join"), parts))
            ]));
    }

    /// <summary>Resolves named scalar and collection parameters before selecting their path formatter.</summary>
    /// <param name="type">The declared path value.</param>
    /// <returns>The wire type underlying any named alias.</returns>
    /// <exception cref="NotSupportedException">The named value chain is recursive.</exception>
    private IrType PathType(IrType type)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (IrTypeQueries.UnwrapNullableOptional(type) is IrModelReference reference &&
               ModelsByName.GetValueOrDefault(reference.ModelName)?.ScalarType is { } alias)
        {
            if (!visited.Add(reference.ModelName))
                throw new NotSupportedException($"Recursive Python path parameter alias '{reference.ModelName}'.");
            type = alias;
        }
        return IrTypeQueries.UnwrapNullableOptional(type);
    }

    /// <summary>Separates simple, label and matrix path delimiters from escaped scalar and array values.</summary>
    /// <param name="parameter">The operation parameter referenced by the path.</param>
    /// <returns>The formatted argument expression.</returns>
    /// <exception cref="NotSupportedException">The declaration is not a supported path style or contains an object.</exception>
    private ExpressionNode PathParameter(IrParameter parameter)
    {
        var prefix = parameter.Style switch
        {
            null or IrParameterStyle.Simple => "",
            IrParameterStyle.Label => ".",
            IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
            _ => throw new NotSupportedException($"Unsupported path style '{parameter.Style}' for '{parameter.OriginalName}'.")
        };
        var type = PathType(parameter.Type);
        var element = type is IrArrayType array ? PathType(array.ElementType) : type;
        if (element is IrArrayType or IrDictionaryType ||
            element is IrModelReference model && ModelsByName.ContainsKey(model.ModelName))
            throw new NotSupportedException($"Path parameter '{parameter.OriginalName}' requires a scalar or an array of scalars.");
        var value = Ref(ParameterName(parameter));
        var separator = parameter.Explode == true && prefix.Length > 0 ? prefix : ",";
        var encoded = type is IrArrayType
            ? Call(Ref("_valio_path_list"), value, Text(separator))
            : Call(Ref("_valio_path_segment"), value);
        return prefix.Length == 0 ? encoded : new BinaryExpressionNode(Text(prefix), BinaryOperator.Add, encoded);
    }

    /// <summary>Uses the operation annotation as the Pydantic adapter's exact expected type.</summary>
    /// <param name="method">The generated operation identifier.</param>
    /// <param name="annotation">The annotation key to use.</param>
    /// <param name="hideInput">Whether to suppress rejected values in response adapter messages.</param>
    /// <param name="payloadType">An explicit payload type when the return annotation also includes bodyless outcomes.</param>
    /// <returns>The adapter constructor call.</returns>
    private static CallExpressionNode TypeAdapter(string method, string annotation, bool hideInput = false, TypeNode? payloadType = null)
    {
        var hints = Call(Ref("get_type_hints"), Member(Ref("self"), method));
        ExpressionNode expected = payloadType is null
            ? new IndexAccessExpressionNode(hints, Text(annotation))
            : new PythonTypeExpressionNode(payloadType);
        if (!hideInput)
            return Call(Ref("TypeAdapter"), expected);
        var config = new PythonDictionaryExpressionNode([(Text("hide_input_in_errors"), Boolean(true))]);
        return Call(Ref("TypeAdapter"), expected, Keyword("config", config));
    }

    /// <summary>Gets the generated identifier shared by a formal parameter and its references.</summary>
    /// <param name="parameter">The wire parameter.</param>
    /// <returns>The valid Python name.</returns>
    private string ParameterName(IrParameter parameter) => PythonKeywords.Avoid(namingConverter.ToSnakeCase(parameter.Name));

    /// <summary>Creates a local binding for the supplied value.</summary>
    /// <param name="name">The local variable name.</param>
    /// <param name="initializer">The expression assigned to the variable.</param>
    /// <returns>The local declaration.</returns>
    private static VariableDeclarationStatementNode Local(string name, ExpressionNode initializer) =>
        new(new(name), initializer: initializer);

    /// <summary>Assigns a Python expression to a destination.</summary>
    /// <param name="target">The variable, field or subscript.</param>
    /// <param name="value">The expression written to it.</param>
    /// <returns>The assignment statement.</returns>
    private static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new(new BinaryExpressionNode(target, BinaryOperator.Assign, value));

    /// <summary>Binds a named argument at a call site.</summary>
    /// <param name="name">The argument name.</param>
    /// <param name="value">The supplied value.</param>
    /// <returns>The keyword argument expression.</returns>
    private static BinaryExpressionNode Keyword(string name, ExpressionNode value) =>
        new(Ref(name), BinaryOperator.Assign, value, isNamedArgument: true);

    /// <summary>Tests whether a value is distinct from None.</summary>
    /// <param name="value">The optional value.</param>
    /// <returns>The presence test expression.</returns>
    private static BinaryExpressionNode Present(ExpressionNode value) => new(value, BinaryOperator.IsNot, None());

    /// <summary>Compares two Python values for equality.</summary>
    /// <param name="left">The observed value.</param>
    /// <param name="right">The expected value.</param>
    /// <returns>The equality expression.</returns>
    private static BinaryExpressionNode Equal(ExpressionNode left, ExpressionNode right) => new(left, BinaryOperator.Equal, right);

    /// <summary>References a Python identifier.</summary>
    /// <param name="name">The identifier in scope.</param>
    /// <returns>The reference expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Selects a member of a Python expression.</summary>
    /// <param name="expression">The receiver.</param>
    /// <param name="name">The member name.</param>
    /// <returns>The selected member.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode expression, string name) => new(expression, new(name));

    /// <summary>Invokes a Python expression with positional and keyword arguments.</summary>
    /// <param name="target">The callable expression.</param>
    /// <param name="arguments">The call arguments.</param>
    /// <returns>The invocation expression.</returns>
    private static CallExpressionNode Call(ExpressionNode target, params ExpressionNode[] arguments) => new(target, arguments);

    /// <summary>Captures a wire string for literal escaping.</summary>
    /// <param name="value">The original wire value.</param>
    /// <returns>A string literal expression.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Captures an HTTP status as a number.</summary>
    /// <param name="value">The numeric HTTP status.</param>
    /// <returns>The number literal expression.</returns>
    private static LiteralExpressionNode Number(int value) => new(value, LiteralKind.Number);

    /// <summary>Represents a constant boolean value.</summary>
    /// <param name="value">The flag value.</param>
    /// <returns>The boolean literal expression.</returns>
    private static LiteralExpressionNode Boolean(bool value) => new(value, LiteralKind.Boolean);

    /// <summary>Represents the Python None singleton.</summary>
    /// <returns>The null literal expression.</returns>
    private static LiteralExpressionNode None() => new(null, LiteralKind.Null);

    /// <summary>Finds a direct declaration reference beneath presence wrappers.</summary>
    /// <param name="type">The response type to inspect.</param>
    /// <returns>The referenced generated declaration name, or null for container and primitive types.</returns>
    private static string? TryGetSimpleModelName(IrType type) => type switch
    {
        IrModelReference r => r.ModelName,
        IrNullableType n => TryGetSimpleModelName(n.InnerType),
        IrOptionalType o => TryGetSimpleModelName(o.InnerType),
        _ => null
    };

    /// <summary>Adds nullability without repeating an existing None union arm.</summary>
    /// <param name="inner">The original type annotation.</param>
    /// <returns>The annotation accepting both its original values and None.</returns>
    private static TypeNode AddNone(TypeNode inner)
    {
        if (inner is UnionTypeNode u && u.Types.Any(t => t is SimpleTypeNode s && s.Name.Name == "None"))
            return inner;
        if (inner is UnionTypeNode existing)
            return new UnionTypeNode(existing.Types.Concat(new[] { (TypeNode)new SimpleTypeNode(new IdentifierNode("None"), isPrimitive: true) }).ToList());
        return new UnionTypeNode(new[] { inner, (TypeNode)new SimpleTypeNode(new IdentifierNode("None"), isPrimitive: true) });
    }

    /// <summary>Collects runtime and standard-library imports needed by request and response annotations.</summary>
    /// <param name="type">The schema type graph to traverse.</param>
    /// <param name="modelImports">The generated declaration imports receiving discovered references.</param>
    /// <param name="datetimeImports">The standard date and time imports.</param>
    /// <param name="uuidNeeded">Whether UUID annotations require an import.</param>
    /// <param name="anyNeeded">Whether unconstrained annotations require typing.Any.</param>
    private void ScanForImports(
        IrType type,
        SortedDictionary<string, string> modelImports,
        SortedSet<string> datetimeImports,
        ref bool uuidNeeded,
        ref bool anyNeeded)
    {
        switch (type)
        {
            case IrPrimitiveType p:
                switch (p.PrimitiveKind)
                {
                    case IrPrimitiveKind.Date: datetimeImports.Add("date"); break;
                    case IrPrimitiveKind.DateTime: datetimeImports.Add("datetime"); break;
                    case IrPrimitiveKind.Time: datetimeImports.Add("time"); break;
                    case IrPrimitiveKind.Uuid: uuidNeeded = true; break;
                    case IrPrimitiveKind.Any: anyNeeded = true; break;
                }
                break;
            case IrModelReference r:
                if (PythonDeclarationImports.TryGetModulePath(DocumentContext, namingConverter, r.ModelName, "..models.", out var module))
                    modelImports[r.ModelName] = module;
                break;
            case IrArrayType a:
                ScanForImports(a.ElementType, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
                break;
            case IrDictionaryType d:
                ScanForImports(d.KeyType, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
                ScanForImports(d.ValueType, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
                break;
            case IrNullableType n:
                ScanForImports(n.InnerType, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
                break;
            case IrOptionalType o:
                ScanForImports(o.InnerType, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
                break;
            case IrUnionType u:
                foreach (var t in u.Types) ScanForImports(t, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
                break;
            case IrIntersectionType i:
                foreach (var t in i.Types) ScanForImports(t, modelImports, datetimeImports, ref uuidNeeded, ref anyNeeded);
                break;
        }
    }

    /// <summary>Converts a grouped client name into a Python API class identifier.</summary>
    /// <param name="clientName">The source client group name.</param>
    /// <returns>A PascalCase identifier ending in Api.</returns>
    private string ToClassName(string clientName)
    {
        var pascal = namingConverter.ToPascalCase(clientName);
        return pascal.EndsWith("Api", StringComparison.Ordinal) ? pascal : pascal + "Api";
    }
}
