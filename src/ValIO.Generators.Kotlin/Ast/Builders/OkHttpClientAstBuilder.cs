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
using ValIO.Generators.Kotlin.Ast.Nodes;

namespace ValIO.Generators.Kotlin.Ast.Builders;

/// <summary>
/// Builds an OkHttp + coroutines service class for one <see cref="IrClient"/>.
/// </summary>
/// <param name="namingConverter">The source identifier converter.</param>
/// <param name="typeMapper">The Kotlin type mapper.</param>
public sealed class OkHttpClientAstBuilder(INamingConverter namingConverter, KotlinIrTypeMapper typeMapper)
{
    /// <summary>Builds a caller-owned OkHttp service with coroutine-aware native request cancellation.</summary>
    /// <param name="client">The operation group.</param>
    /// <param name="apiPackage">The client declaration package.</param>
    /// <param name="modelsPackage">The generated model package.</param>
    /// <param name="knownModelNames">The finalized model and enum names.</param>
    /// <returns>The service and its cancellation adapter.</returns>
    /// <exception cref="NotSupportedException">The contract requires a request body forbidden by OkHttp.</exception>
    public KotlinFileNode BuildFile(
        IrClient client,
        string apiPackage,
        string modelsPackage,
        IReadOnlySet<string> knownModelNames) =>
        BuildFile(client, apiPackage, modelsPackage, knownModelNames, transportDiagnostics: false);

    /// <summary>Builds an OkHttp service with cancellation and optional transport observation.</summary>
    /// <param name="client">The operation group.</param>
    /// <param name="apiPackage">The client declaration package.</param>
    /// <param name="modelsPackage">The generated model package.</param>
    /// <param name="knownModelNames">The finalized model and enum names.</param>
    /// <param name="transportDiagnostics">Whether to generate the optional call observer.</param>
    /// <returns>The service and its cancellation adapter.</returns>
    /// <exception cref="NotSupportedException">The contract requires a request body forbidden by OkHttp.</exception>
    public KotlinFileNode BuildFile(
        IrClient client,
        string apiPackage,
        string modelsPackage,
        IReadOnlySet<string> knownModelNames,
        bool transportDiagnostics)
    {
        var className = ToClassName(client.Name);
        var importScan = new KotlinTypeImportScanner.Result();

        // Primary-constructor properties.
        var ctorProps = new List<KotlinPropertyNode>
        {
            new KotlinPropertyNode(
                new IdentifierNode("client"),
                new SimpleTypeNode(new IdentifierNode("OkHttpClient"), isPrimitive: true),
                visibility: "private",
                isReadOnly: true,
                isConstructorParameter: true),
            new KotlinPropertyNode(
                new IdentifierNode("baseUrl"),
                new SimpleTypeNode(new IdentifierNode("HttpUrl"), isPrimitive: true),
                visibility: "private",
                isReadOnly: true,
                isConstructorParameter: true),
            new KotlinPropertyNode(
                new IdentifierNode("json"),
                new SimpleTypeNode(new IdentifierNode("Json"), isPrimitive: true),
                visibility: "private",
                isReadOnly: true,
                isConstructorParameter: true),
        };

        if (transportDiagnostics)
        {
            var observer = new GenericTypeNode(new IdentifierNode("Function1"), [
                new SimpleTypeNode(new IdentifierNode($"{apiPackage}.ValioCallDiagnostic")),
                new SimpleTypeNode(new IdentifierNode("Unit")),
            ], isNullable: true);
            ctorProps.Add(new KotlinPropertyNode(new IdentifierNode("onValioDiagnostic"), observer,
                defaultValueLiteral: "null", visibility: "private"));
        }

        var methods = new List<DeclarationNode>();
        foreach (var op in client.Operations)
        {
            methods.Add(BuildOperationMethod(op, importScan, transportDiagnostics));
        }
        methods.Add(KotlinCancellableCallAstBuilder.Build(transportDiagnostics));

        var classNode = new KotlinClassDeclarationNode(
            new IdentifierNode(className),
            ctorProps,
            methods,
            annotations: null,
            visibility: null,
            documentation: new CommentNode($"HTTP client for {client.Name}.", CommentKind.MultiLine));

        // Standard imports: always OkHttp + coroutines + kotlinx.serialization.json.
        var imports = new List<KotlinImportNode>
        {
            new KotlinImportNode("kotlinx.coroutines.Dispatchers"),
            new KotlinImportNode("kotlinx.coroutines.withContext"),
            new KotlinImportNode("kotlinx.coroutines.CancellableContinuation"),
            new KotlinImportNode("kotlinx.coroutines.suspendCancellableCoroutine"),
            new KotlinImportNode("kotlin.coroutines.CoroutineContext"),
            new KotlinImportNode("kotlinx.serialization.json.Json"),
            new KotlinImportNode("java.io.IOException"),
            new KotlinImportNode("okhttp3.Call"),
            new KotlinImportNode("okhttp3.Callback"),
            new KotlinImportNode("okhttp3.Response"),
            new KotlinImportNode("okhttp3.ResponseBody.Companion.toResponseBody"),
            new KotlinImportNode("okhttp3.HttpUrl"),
            new KotlinImportNode("okhttp3.MediaType.Companion.toMediaType"),
            new KotlinImportNode("okhttp3.OkHttpClient"),
            new KotlinImportNode("okhttp3.Request"),
            new KotlinImportNode("okhttp3.RequestBody.Companion.toRequestBody"),
        };
        foreach (var stdImport in importScan.StandardImports)
            imports.Add(new KotlinImportNode(stdImport));
        foreach (var modelName in importScan.ModelReferences)
        {
            // modelName carries the affix and is matched against the affixed known names.
            if (!knownModelNames.Contains(modelName)) continue;
            // Kotlin imports resolve by fully-qualified CLASS name (package + affixed type name),
            // independent of the .kt file name — so the import uses the affixed identifier.
            imports.Add(new KotlinImportNode($"{modelsPackage}.{modelName}"));
        }

        return new KotlinFileNode(apiPackage, declarations: [classNode], imports: imports);
    }

    /// <summary>Builds a public suspend operation preserving its source payload types.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="importScan">The recursive type imports for this client.</param>
    /// <param name="transportDiagnostics">Whether to observe this operation.</param>
    /// <returns>The operation declaration.</returns>
    /// <exception cref="NotSupportedException">The contract requires a request body forbidden by OkHttp.</exception>
    private KotlinFunctionDeclarationNode BuildOperationMethod(
        IrOperation op,
        KotlinTypeImportScanner.Result importScan,
        bool transportDiagnostics)
    {
        var methodName = KotlinReservedNames.Avoid(namingConverter.ToCamelCase(op.MethodName));
        var parameters = new List<KotlinParameterNode>();

        foreach (var p in op.PathParameters)
        {
            KotlinTypeImportScanner.Walk(p.Type, importScan);
            parameters.Add(new KotlinParameterNode(
                new IdentifierNode(ParameterName(p)),
                typeMapper.MapType(p.Type)));
        }

        if (op.RequestBody != null)
        {
            KotlinTypeImportScanner.Walk(op.RequestBody.Type, importScan);
            var bodyType = typeMapper.MapType(op.RequestBody.Type);
            if (op.RequestBody.IsJson && (TryGetSimpleModelName(op.RequestBody.Type) is null || bodyType is NullableTypeNode))
                importScan.StandardImports.Add("kotlinx.serialization.encodeToString");
            if (!op.RequestBody.IsJson && Unwrap(op.RequestBody.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.File })
                importScan.StandardImports.Add("okhttp3.RequestBody.Companion.asRequestBody");
            parameters.Add(new KotlinParameterNode(new IdentifierNode("body"),
                op.RequestBody.IsRequired ? bodyType : Nullable(bodyType), op.RequestBody.IsRequired ? null : "null"));
        }

        foreach (var p in op.QueryParameters.Concat(op.HeaderParameters))
        {
            KotlinTypeImportScanner.Walk(p.Type, importScan);
            var annotation = typeMapper.MapType(p.Type);
            string? defaultValue = null;
            if (!p.IsRequired)
            {
                annotation = Nullable(annotation);
                defaultValue = "null";
            }
            parameters.Add(new KotlinParameterNode(
                new IdentifierNode(ParameterName(p)),
                annotation,
                defaultValue));
        }

        var successes = op.Responses.Where(r => r.StatusCode.StartsWith('2')).ToArray();
        var successResponse = op.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? null :
            successes.FirstOrDefault(r => r.StatusCode is not ("204" or "205") && r.Type is not null);
        var range = successes.FirstOrDefault(r => r.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        var bodylessRange = range is { Type: null };
        var codes = successes.Where(r => (r.Type is not null && r.StatusCode is not ("204" or "205")) == bodylessRange)
            .Select(r => int.TryParse(r.StatusCode, out var status) ? status : 0).Where(status => status is >= 200 and < 300).ToList();
        if (range?.Type != null) codes.AddRange([204, 205]);
        var bodyless = codes.Distinct().ToArray();
        TypeNode returnType;
        string? responseModelName = null;
        string? responseModelNameForList = null;
        bool isVoidReturn = false;
        bool isBinaryReturn = false;
        if (successResponse?.Type != null)
        {
            KotlinTypeImportScanner.Walk(successResponse.Type, importScan);
            returnType = typeMapper.MapType(successResponse.Type);
            responseModelName = TryGetSimpleModelName(successResponse.Type);
            responseModelNameForList = TryGetArrayOfSimpleModelName(successResponse.Type);
            isBinaryReturn = Unwrap(successResponse.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File };
            if (isBinaryReturn) returnType = new SimpleTypeNode(new IdentifierNode("ByteArray"));
        }
        else
        {
            returnType = new SimpleTypeNode(new IdentifierNode("Unit"), isPrimitive: true);
            isVoidReturn = true;
        }

        var mediaTypes = successResponse?.ContentTypes.Select(value => value.Split(';', 2)[0].Trim()).ToArray() ?? [];
        var jsonResponse = mediaTypes.Any(value => value.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            value.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
        bool? preferText = null;
        if (jsonResponse && successResponse?.Type is { } schema &&
            Unwrap(schema) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String } &&
            mediaTypes.Any(value => value.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
            preferText = mediaTypes[0].StartsWith("text/", StringComparison.OrdinalIgnoreCase);
        string? observation = null;
        if (transportDiagnostics)
        {
            observation = "valioObservation";
            while (parameters.Any(parameter => parameter.Name.Name == observation)) observation += "_";
        }
        var response = BuildResponse(methodName, responseModelName, responseModelNameForList,
            isVoidReturn, isBinaryReturn, jsonResponse ? returnType : null, preferText, observation, bodyless, bodylessRange);
        if (!isVoidReturn && bodyless.Length > 0) returnType = Nullable(returnType);
        var body = BuildMethodBody(op, response, observation, isVoidReturn ? [] : bodyless, isVoidReturn || bodylessRange);

        return new KotlinFunctionDeclarationNode(
            new IdentifierNode(methodName),
            parameters,
            returnType,
            isSuspend: true,
            annotations: null,
            visibility: null,
            documentation: BuildOperationDocstring(op),
            expressionBody: body);
    }

    /// <summary>Preserves operation descriptions in generated Kotlin documentation.</summary>
    /// <param name="op">The source operation.</param>
    /// <returns>The operation comment.</returns>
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

    /// <summary>Builds a structured OkHttp request and decodes its response inside the cancellation-aware call.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="response">The validated response reader inside the resource scope.</param>
    /// <param name="observation">The optional local observation binding.</param>
    /// <param name="exceptions">Exact statuses with a body policy different from the default.</param>
    /// <param name="bodylessRange">Whether the native callback should skip reading the body by default.</param>
    /// <returns>The coroutine context expression with its nested response lambda.</returns>
    /// <exception cref="NotSupportedException">The contract requires a request body forbidden by OkHttp.</exception>
    private KotlinTrailingLambdaCallNode BuildMethodBody(IrOperation op, BlockNode response, string? observation,
        int[] exceptions, bool bodylessRange)
    {
        var urlBuilder = Ref("urlBuilder");
        var statements = new List<StatementNode>();
        var verb = op.HttpMethod.ToUpperInvariant();
        if (op.RequestBody is { } input && verb is "GET" or "HEAD")
        {
            var reason = $"{op.OriginalMethodName}: OkHttp does not support a request body for {verb}.";
            if (input.IsRequired)
                throw new NotSupportedException(reason);
            statements.Add(new IfStatementNode(new BinaryExpressionNode(Ref("body"), BinaryOperator.NotEqual, Null()),
                new BlockNode([new ThrowStatementNode(Call(Ref("IllegalArgumentException"), Text(reason)))])));
        }
        foreach (var parameter in op.PathParameters)
        {
            var argument = Ref(ParameterName(parameter));
            if (typeMapper.MapType(parameter.Type) is NullableTypeNode)
                statements.Add(Statement(Call(Ref("requireNotNull"), argument)));
        }
        if (op.RequestBody is { IsRequired: true, IsJson: false } requiredBody &&
            typeMapper.MapType(requiredBody.Type) is NullableTypeNode &&
            Unwrap(requiredBody.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File })
            statements.Add(Statement(Call(Ref("requireNotNull"), Ref("body"))));
        if (observation is not null)
            statements.Add(DiagnosticPhase(observation, "REQUEST_SERIALIZATION"));
        statements.Add(Let("urlBuilder", Call(Member(Ref("baseUrl"), "newBuilder"))));
        var arrays = new Dictionary<IrParameter, IdentifierExpressionNode>(ReferenceEqualityComparer.Instance);
        foreach (var path in op.PathParameters.Where(p => Unwrap(p.Type) is IrArrayType))
        {
            var name = ParameterName(path);
            var separator = path.Explode == true && PathPrefix(path) is { Length: > 0 } prefix ? prefix : ",";
            var item = EncodePathItem(Ref("valioItem"));
            if (separator == ".")
                item = Call(Member(item, "replace"), Text("."), Text("%2E"));
            var join = new KotlinTrailingLambdaCallNode(Call(Member(Ref(name), "joinToString"), Text(separator)),
                new BlockNode([Statement(item)]), new IdentifierNode("valioItem"));
            var local = Ref($"_encodedPath{arrays.Count}");
            arrays.Add(path, local);
            statements.Add(Let(local.Identifier.Name, join));
        }
        var index = 0;
        foreach (var segment in op.Path.TrimStart('/').Split('/'))
        {
            var parameters = op.PathParameters.Where(p => segment.Contains("{" + p.OriginalName + "}", StringComparison.Ordinal)).ToArray();
            var encoded = parameters.Any(p => Unwrap(p.Type) is IrArrayType || p.Style is IrParameterStyle.Label or IrParameterStyle.Matrix);
            ExpressionNode value = OpenApiPathExpressionBuilder.Build(new IrOperation(op) { Path = segment }, parameter =>
            {
                var name = ParameterName(parameter);
                ExpressionNode item = arrays.TryGetValue(parameter, out var array) ? array :
                    encoded ? EncodePathItem(Ref(name)) : Ref(name);
                return PathPrefix(parameter) is { Length: > 0 } prefix ?
                    new BinaryExpressionNode(Text(prefix), BinaryOperator.Add, item) : item;
            });
            if (encoded || parameters.Any(p => Unwrap(p.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String }))
            {
                var part = Ref($"_pathSegment{index++}");
                statements.Add(Let(part.Identifier.Name, value));
                // OkHttp normalizes a segment such as .%2E to its parent, even in an encoded path.
                ExpressionNode normalized = encoded ? Call(Member(part, "replace"), Text("%2E"), Text(".")) : part;
                var dot = new BinaryExpressionNode(new BinaryExpressionNode(normalized, BinaryOperator.Equal, Text(".")),
                    BinaryOperator.LogicalOr, new BinaryExpressionNode(normalized, BinaryOperator.Equal, Text("..")));
                var rejected = new List<StatementNode>();
                if (observation != null) rejected.Add(DiagnosticPhase(observation, "REQUEST_VALIDATION"));
                rejected.Add(new ThrowStatementNode(Call(Ref("IllegalArgumentException"), Text("Invalid path segment."))));
                statements.Add(new IfStatementNode(new BinaryExpressionNode(Call(Member(part, "isEmpty")), BinaryOperator.LogicalOr, dot),
                    new BlockNode(rejected)));
                value = part;
            }
            statements.Add(Statement(Call(Member(urlBuilder, encoded ? "addEncodedPathSegment" : "addPathSegment"), value)));
        }

        foreach (var parameter in op.QueryParameters)
        {
            var argument = Ref(ParameterName(parameter));
            var repeated = Unwrap(parameter.Type) is IrArrayType &&
                (parameter.Style is null or IrParameterStyle.Form) && parameter.Explode != false;
            var value = repeated ? Call(Member(Ref("valioItem"), "toString")) : WireValue(parameter, argument);
            StatementNode add = Statement(Call(Member(urlBuilder, "addQueryParameter"), Text(parameter.OriginalName), value));
            if (repeated)
                add = new ForEachStatementNode(new IdentifierNode("valioItem"), argument, new BlockNode([add]));
            statements.Add(WhenPresent(parameter, argument, add));
        }

        statements.Add(Let("url", Call(Member(urlBuilder, "build"))));
        var createRequest = Call(Member(Ref("Request"), "Builder"));
        statements.Add(Let("requestBuilder", Call(Member(createRequest, "url"), Ref("url"))));

        var requestBuilder = Ref("requestBuilder");
        ExpressionNode requestBody = Null();
        if (op.RequestBody is { } sourceBody && verb is not ("GET" or "HEAD"))
        {
            ExpressionNode encoded;
            if (sourceBody.IsJson)
            {
                var model = TryGetSimpleModelName(sourceBody.Type);
                var json = Member(Ref("json"), "encodeToString");
                var body = Ref("body");
                var encode = model is null || typeMapper.MapType(sourceBody.Type) is NullableTypeNode
                    ? Call(json, body) : Call(json, Serializer(model), body);
                encoded = ToRequestBody(encode, sourceBody.ContentType ?? "application/json");
            }
            else if (Unwrap(sourceBody.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.File })
            {
                var media = Call(Member(Text(sourceBody.ContentType ?? "application/octet-stream"), "toMediaType"));
                encoded = Call(Member(Ref("body"), "asRequestBody"), media);
            }
            else
            {
                var binary = Unwrap(sourceBody.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray };
                ExpressionNode plain = binary ? Ref("body") : Call(Member(Ref("body"), "toString"));
                encoded = ToRequestBody(plain, sourceBody.ContentType ?? "application/octet-stream");
            }
            if (!sourceBody.IsRequired)
                encoded = new ConditionalExpressionNode(new BinaryExpressionNode(Ref("body"), BinaryOperator.Equal, Null()),
                    verb is "POST" or "PUT" or "PATCH" ? Call(Member(Text(""), "toRequestBody")) : Null(), encoded);
            statements.Add(Let("requestBody", encoded));
            requestBody = Ref("requestBody");
        }
        else if (verb is "POST" or "PUT" or "PATCH" or "DELETE")
        {
            requestBody = ToRequestBody(Text(""), "application/json");
        }
        if (observation is not null)
            statements.Add(DiagnosticPhase(observation, "REQUEST_VALIDATION"));
        foreach (var header in op.HeaderParameters)
        {
            var argument = Ref(ParameterName(header));
            var add = Statement(Call(Member(requestBuilder, "header"), Text(header.OriginalName), WireValue(header, argument)));
            var sanitized = new ThrowStatementNode(Call(Ref("IllegalArgumentException"),
                Text($"Invalid header '{header.OriginalName}'.")));
            var guarded = new TryCatchStatementNode(new BlockNode([add]), [
                new CatchClauseNode(new BlockNode([sanitized]), new SimpleTypeNode(new IdentifierNode("IllegalArgumentException")),
                    new IdentifierNode("_"))
            ]);
            statements.Add(WhenPresent(header, argument, observation is null ? guarded : add));
        }
        statements.Add(Statement(Call(Member(requestBuilder, "method"), Text(verb), requestBody)));
        statements.Add(Let("request", Call(Member(requestBuilder, "build"))));

        if (observation is not null)
            statements.Add(DiagnosticPhase(observation, "TRANSPORT"));
        var arguments = new List<ExpressionNode> { Ref("request") };
        if (observation is not null) arguments.Add(Ref(observation));
        if (bodylessRange || exceptions.Any(code => code is not (204 or 205)))
        {
            arguments.Add(exceptions.Length == 0 ? Call(Ref("emptySet")) :
                Call(Ref("setOf"), [.. exceptions.Select(code => new LiteralExpressionNode(code, LiteralKind.Number))]));
            arguments.Add(new LiteralExpressionNode(bodylessRange, LiteralKind.Boolean));
        }
        var execute = new CallExpressionNode(Ref(KotlinCancellableCallAstBuilder.MethodName), arguments);
        var use = new KotlinTrailingLambdaCallNode(Call(Member(execute, "use")), response, new("response"));
        statements.Add(Statement(use));
        var run = new KotlinTrailingLambdaCallNode(Call(Ref("withContext"), Member(Ref("Dispatchers"), "IO")),
            new BlockNode(statements));
        if (observation is null) return run;

        var observe = Call(Ref("observeValioCall"), Text(op.OriginalMethodName), Text(verb),
            Text(op.Path.Split(['?', '#'], 2)[0]), Member(Ref("this"), "onValioDiagnostic"));
        return new KotlinTrailingLambdaCallNode(observe, new BlockNode([Statement(run)]), new IdentifierNode(observation));
    }

    /// <summary>Escapes an individual path value before inserting OpenAPI collection delimiters.</summary>
    /// <param name="value">One scalar or array element from the caller.</param>
    /// <returns>The percent-encoded value with RFC 3986 space and unreserved character handling.</returns>
    private static CallExpressionNode EncodePathItem(ExpressionNode value)
    {
        var encoded = Call(Member(Ref("java.net.URLEncoder"), "encode"), Call(Member(value, "toString")), Text("UTF-8"));
        encoded = Call(Member(encoded, "replace"), Text("+"), Text("%20"));
        encoded = Call(Member(encoded, "replace"), Text("%7E"), Text("~"));
        return Call(Member(encoded, "replace"), Text("*"), Text("%2A"));
    }

    /// <summary>Gets the wire prefix for a scalar or the first element in a path collection.</summary>
    /// <param name="parameter">The declared path parameter.</param>
    /// <returns>The label or matrix prefix, or an empty string for simple style.</returns>
    private static string PathPrefix(IrParameter parameter) => parameter.Style switch
    {
        IrParameterStyle.Label => ".",
        IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
        _ => ""
    };

    /// <summary>Checks the response and turns the received payload into the declared value.</summary>
    /// <param name="operation">The method identifier used instead of the server-provided reason phrase.</param>
    /// <param name="model">The direct response model, if present.</param>
    /// <param name="listModel">The response list element model, if present.</param>
    /// <param name="isVoidReturn">Whether completion itself is the result.</param>
    /// <param name="isBinaryReturn">Whether the caller receives raw bytes.</param>
    /// <param name="jsonType">The declared JSON type for scalar, nullable and generic responses.</param>
    /// <param name="preferText">The fallback for a text/JSON response without Content-Type, or null for a single reader.</param>
    /// <param name="observation">The optional local observation binding.</param>
    /// <param name="bodyless">Exact status codes that differ from the default success body policy.</param>
    /// <param name="bodylessRange">Whether all successful statuses except the listed ones are bodyless.</param>
    /// <returns>The statements and result inside the resource scope.</returns>
    private static BlockNode BuildResponse(string operation, string? model, string? listModel, bool isVoidReturn,
        bool isBinaryReturn, TypeNode? jsonType, bool? preferText, string? observation, int[] bodyless, bool bodylessRange)
    {
        var response = Ref("response");
        var failure = new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "isSuccessful"));
        var message = new InterpolatedStringExpressionNode([Text($"{operation}: HTTP "), Member(response, "code")]);
        var statements = new List<StatementNode>();
        var httpFailure = new List<StatementNode>();
        if (observation is not null)
        {
            statements.Add(DiagnosticCall(observation, "received"));
            httpFailure.Add(DiagnosticPhase(observation, "HTTP"));
        }
        httpFailure.Add(Statement(Call(Ref("error"), message)));
        statements.Add(new IfStatementNode(failure, new BlockNode(httpFailure)));
        var payloadStart = statements.Count;
        var responseBody = Member(response, "body");
        if (isVoidReturn)
        {
            statements.Add(Statement(Ref("Unit")));
        }
        else if (isBinaryReturn)
        {
            var fallback = Call(Ref("ByteArray"), new LiteralExpressionNode(0, LiteralKind.Number));
            statements.Add(Statement(Coalesce(Call(Member(responseBody, "bytes", safe: true)), fallback)));
        }
        else
        {
            statements.Add(Let("raw", Call(Member(responseBody, "string", safe: true))));
            var raw = Ref("raw");
            statements.Add(new IfStatementNode(new BinaryExpressionNode(raw, BinaryOperator.Equal, Null()),
                new BlockNode([Statement(Call(Ref("error"), Text($"{operation}: Missing response body.")))])));
            if (model is null && listModel is null && jsonType is null)
            {
                statements.Add(Statement(raw));
            }
            else
            {
                var blankJson = new List<StatementNode>();
                if (observation is not null)
                    blankJson.Add(DiagnosticPhase(observation, "RESPONSE_JSON"));
                blankJson.Add(Statement(Call(Ref("error"), Text($"{operation}: Empty JSON response body."))));
                var blank = new IfStatementNode(Call(Member(raw, "isBlank")), new BlockNode(blankJson));
                var reader = Member(Ref("json"), "decodeFromString");
                var decode = jsonType is NullableTypeNode || model is null && listModel is null
                    ? new CallExpressionNode(reader, [raw], genericTypeArgument: jsonType)
                    : Call(reader, model is not null ? Serializer(model) :
                        Call(Ref("kotlinx.serialization.builtins.ListSerializer"), Serializer(listModel!)), raw);
                // Serialization exceptions can quote the source JSON. Keep transport and cancellation failures intact.
                var decodeFailure = new List<StatementNode>();
                if (observation is not null)
                    decodeFailure.Add(DiagnosticCall(observation, "decodingFailed", Ref("json"), raw));
                decodeFailure.Add(new ThrowStatementNode(observation is null
                    ? Call(Ref("kotlinx.serialization.SerializationException"), Text($"{operation}: Invalid JSON response body."))
                    : Ref("decodingError")));
                var readJson = new TryCatchStatementNode(new BlockNode([Statement(decode)]), [
                    new CatchClauseNode(new BlockNode(decodeFailure),
                        new SimpleTypeNode(new IdentifierNode("IllegalArgumentException")),
                        new IdentifierNode(observation is null ? "_" : "decodingError"))
                ]);
                if (preferText is { } fallback)
                {
                    var media = Member(Call(Member(responseBody, "contentType", safe: true)), "type", safe: true);
                    ExpressionNode text = new BinaryExpressionNode(media, BinaryOperator.Equal, Text("text"));
                    if (fallback)
                        text = new BinaryExpressionNode(text, BinaryOperator.LogicalOr,
                            new BinaryExpressionNode(media, BinaryOperator.Equal, Null()));
                    statements.Add(new IfStatementNode(text, new BlockNode([Statement(raw)]), new BlockNode([blank, readJson])));
                }
                else
                    statements.AddRange([blank, readJson]);
            }
        }
        if (!isVoidReturn && bodyless.Length > 0)
        {
            var noBody = bodyless.Select(status => (ExpressionNode)new BinaryExpressionNode(Member(response, "code"),
                bodylessRange ? BinaryOperator.NotEqual : BinaryOperator.Equal, new LiteralExpressionNode(status, LiteralKind.Number)))
                .Aggregate((left, right) => new BinaryExpressionNode(left,
                    bodylessRange ? BinaryOperator.LogicalAnd : BinaryOperator.LogicalOr, right));
            return new BlockNode([.. statements.Take(payloadStart), new IfStatementNode(noBody,
                new BlockNode([Statement(Null())]), new BlockNode(statements.Skip(payloadStart).ToArray()))]);
        }
        return new BlockNode(statements);
    }

    /// <summary>Keeps request parameters distinct from generated local bindings.</summary>
    /// <param name="parameter">The declared path, query or header parameter.</param>
    /// <returns>The Kotlin argument name shared by the signature and its references.</returns>
    private string ParameterName(IrParameter parameter)
    {
        var name = namingConverter.ToCamelCase(parameter.Name);
        return name is "body" or "json" or "baseUrl" or "urlBuilder" or "url" or "requestBuilder" or "request" or
            "requestBody" or "response" or "raw" or "valioItem" ? name + "_" : KotlinReservedNames.Avoid(name);
    }

    /// <summary>Skips missing optional or nullable parameters instead of serializing null as text.</summary>
    /// <param name="parameter">The declared parameter.</param>
    /// <param name="value">The argument to test.</param>
    /// <param name="write">The builder action for present values.</param>
    /// <returns>The direct or guarded action.</returns>
    private StatementNode WhenPresent(IrParameter parameter, ExpressionNode value, StatementNode write) =>
        parameter.IsRequired && typeMapper.MapType(parameter.Type) is not NullableTypeNode ? write :
            new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.NotEqual, Null()), new BlockNode([write]));

    /// <summary>Serializes one scalar or a delimited array without collection debug formatting.</summary>
    /// <param name="parameter">The declared serialization style.</param>
    /// <param name="argument">The Kotlin value to project.</param>
    /// <returns>The text for one query or header value.</returns>
    private static ExpressionNode WireValue(IrParameter parameter, ExpressionNode argument) =>
        Unwrap(parameter.Type) is IrArrayType
            ? Call(Member(argument, "joinToString"), Text(parameter.Style switch
            {
                IrParameterStyle.SpaceDelimited => " ", IrParameterStyle.PipeDelimited => "|", _ => ",",
            }))
            : Call(Member(argument, "toString"));

    /// <summary>Finds the underlying wire type through optional wrappers.</summary>
    /// <param name="type">The declared schema type.</param>
    /// <returns>The unwrapped schema type.</returns>
    private static IrType Unwrap(IrType type) => type switch
    {
        IrOptionalType optional => Unwrap(optional.InnerType),
        IrNullableType nullable => Unwrap(nullable.InnerType),
        _ => type,
    };

    /// <summary>Adds Kotlin nullability once for an absent argument or bodyless success.</summary>
    /// <param name="type">The mapped Kotlin type.</param>
    /// <returns>A nullable Kotlin type.</returns>
    private static TypeNode Nullable(TypeNode type) => type is NullableTypeNode ? type : new NullableTypeNode(type);

    /// <summary>Updates the failure phase of an observed call.</summary>
    /// <param name="observation">The optional observation held by the operation.</param>
    /// <param name="phase">The runtime phase constant.</param>
    /// <returns>The null-safe phase update statement.</returns>
    private static StatementNode DiagnosticPhase(string observation, string phase) =>
        DiagnosticCall(observation, "enter", Member(Ref("ValioDiagnosticPhase"), phase));

    /// <summary>Calls a diagnostic hook for an instrumented operation.</summary>
    /// <param name="observation">The optional observation held by the operation.</param>
    /// <param name="method">The selected diagnostic hook.</param>
    /// <param name="arguments">The structured hook arguments.</param>
    /// <returns>The null-safe hook call statement.</returns>
    private static StatementNode DiagnosticCall(string observation, string method, params ExpressionNode[] arguments) =>
        Statement(Call(Member(Ref(observation), method, safe: true), arguments));

    /// <summary>Builds the serialization call on a known model type.</summary>
    /// <param name="model">The referenced Kotlin model.</param>
    /// <returns>The call returning a serializer.</returns>
    private static CallExpressionNode Serializer(string model) => Call(Member(Ref(model), "serializer"));

    /// <summary>Converts a string to an OkHttp body with the given media type.</summary>
    /// <param name="source">The body content.</param>
    /// <param name="mime">The wire media type.</param>
    /// <returns>The body conversion call.</returns>
    private static CallExpressionNode ToRequestBody(ExpressionNode source, string mime) =>
        Call(Member(source, "toRequestBody"), Call(Member(Text(mime), "toMediaType")));

    /// <summary>Builds a fallback for a null expression.</summary>
    /// <param name="value">The expression to evaluate first.</param>
    /// <param name="fallback">The expression evaluated for null.</param>
    /// <returns>The Kotlin Elvis operation.</returns>
    private static BinaryExpressionNode Coalesce(ExpressionNode value, ExpressionNode fallback) =>
        new(value, BinaryOperator.NullishCoalescing, fallback);

    /// <summary>Declares an immutable binding inside a Kotlin block.</summary>
    /// <param name="name">The binding identifier.</param>
    /// <param name="value">The initialization expression.</param>
    /// <returns>The declaration statement.</returns>
    private static VariableDeclarationStatementNode Let(string name, ExpressionNode value) => new(new(name), initializer: value);

    /// <summary>Evaluates a statement or the final value of a block.</summary>
    /// <param name="expression">The value to evaluate.</param>
    /// <returns>The statement that contains the expression.</returns>
    private static ExpressionStatementNode Statement(ExpressionNode expression) => new(expression);

    /// <summary>References an identifier or qualified Kotlin symbol.</summary>
    /// <param name="name">The emitted name.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Selects a Kotlin member with ordinary or null-safe access.</summary>
    /// <param name="target">The receiver.</param>
    /// <param name="name">The requested member.</param>
    /// <param name="safe">Whether to short-circuit for a null receiver.</param>
    /// <returns>The member expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode target, string name, bool safe = false) =>
        new(target, new(name), useOptionalChaining: safe);

    /// <summary>Invokes a selected method or constructor.</summary>
    /// <param name="target">The callable expression.</param>
    /// <param name="arguments">The positional arguments.</param>
    /// <returns>The invocation node.</returns>
    private static CallExpressionNode Call(ExpressionNode target, params ExpressionNode[] arguments) => new(target, arguments);

    /// <summary>Captures a wire value as data for the Kotlin printer.</summary>
    /// <param name="value">The original text.</param>
    /// <returns>A string literal expression.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Represents the Kotlin null literal.</summary>
    /// <returns>A null literal expression.</returns>
    private static LiteralExpressionNode Null() => new(null, LiteralKind.Null);

    /// <summary>Finds a model reference beneath nullable or optional wrappers.</summary>
    /// <param name="type">The response type.</param>
    /// <returns>The model name, or null for another value shape.</returns>
    private static string? TryGetSimpleModelName(IrType type) => type switch
    {
        IrModelReference r => r.ModelName,
        IrNullableType n   => TryGetSimpleModelName(n.InnerType),
        IrOptionalType o   => TryGetSimpleModelName(o.InnerType),
        _ => null,
    };

    /// <summary>Returns the inner model name when <paramref name="type"/> is <c>List&lt;Model&gt;</c>.</summary>
    /// <param name="type">The response type.</param>
    /// <returns>The model collection element name, or null.</returns>
    private static string? TryGetArrayOfSimpleModelName(IrType type) => type switch
    {
        IrArrayType a       => TryGetSimpleModelName(a.ElementType),
        IrNullableType n    => TryGetArrayOfSimpleModelName(n.InnerType),
        IrOptionalType o    => TryGetArrayOfSimpleModelName(o.InnerType),
        _ => null,
    };

    /// <summary>Derives the generated service class identifier.</summary>
    /// <param name="clientName">The source group name.</param>
    /// <returns>The Kotlin API class name.</returns>
    private string ToClassName(string clientName)
    {
        var pascal = namingConverter.ToPascalCase(clientName);
        return pascal.EndsWith("Api", StringComparison.Ordinal) ? pascal : pascal + "Api";
    }
}
