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
using ValIO.Generators.Java.Ast.Nodes;

namespace ValIO.Generators.Java.Ast.Builders;

/// <summary>
/// Builds a typed OkHttp client using caller-owned HTTP and JSON pipelines.
/// </summary>
public sealed class OkHttpClientAstBuilder
{
    /// <summary>Converts operation and parameter identifiers to Java naming conventions.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Maps shared IR payloads to Java types.</summary>
    private readonly JavaIrTypeMapper _typeMapper;

    /// <summary>Creates a client builder with shared naming and type mapping services.</summary>
    /// <param name="namingConverter">The Java identifier converter.</param>
    /// <param name="typeMapper">The Java type mapper.</param>
    public OkHttpClientAstBuilder(INamingConverter namingConverter, JavaIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _typeMapper = typeMapper ?? throw new ArgumentNullException(nameof(typeMapper));
    }

    /// <summary>Builds a client whose injected OkHttpClient retains interceptors, authentication and connection pooling.</summary>
    /// <param name="client">The operation group.</param>
    /// <param name="rootPackage">The root Java package.</param>
    /// <returns>The generated source AST.</returns>
    /// <exception cref="NotSupportedException">OkHttp cannot send a required body or Jackson cannot describe a response type.</exception>
    public JavaSourceFileNode BuildSourceFile(IrClient client, string rootPackage) =>
        BuildSourceFile(client, rootPackage, transportDiagnostics: false);

    /// <summary>Builds the client and optionally wires the observer into each native call.</summary>
    /// <param name="client">The operation group.</param>
    /// <param name="rootPackage">The root Java package.</param>
    /// <param name="transportDiagnostics">Whether to generate the diagnostic constructor and per-call state.</param>
    /// <returns>The generated source AST.</returns>
    /// <exception cref="NotSupportedException">OkHttp cannot send a required body or Jackson cannot describe a response type.</exception>
    public JavaSourceFileNode BuildSourceFile(IrClient client, string rootPackage, bool transportDiagnostics)
    {
        var pkg = ApiPackage(rootPackage);
        var className = BuildClassName(client.Name);

        var importTargets = new SortedSet<string>(StringComparer.Ordinal)
        {
            "com.fasterxml.jackson.databind.ObjectMapper",
            "okhttp3.HttpUrl",
            "okhttp3.OkHttpClient",
            "okhttp3.Request",
            "okhttp3.Response",
            "java.io.IOException",
            "java.util.function.Consumer",
            "okhttp3.Call",
        };
        var modelsPackage = NormalizePackage($"{rootPackage}.models");

        // Fields.
        var clientField = new PropertyDeclarationNode(
            name: new IdentifierNode("client"),
            type: new SimpleTypeNode(new IdentifierNode("OkHttpClient")),
            isReadOnly: true);
        var baseUrlField = new PropertyDeclarationNode(
            name: new IdentifierNode("baseUrl"),
            type: new SimpleTypeNode(new IdentifierNode("HttpUrl")),
            isReadOnly: true);
        var mapperField = new PropertyDeclarationNode(
            name: new IdentifierNode("mapper"),
            type: new SimpleTypeNode(new IdentifierNode("ObjectMapper")),
            isReadOnly: true);

        // Constructor.
        var ctorParams = new[]
        {
            new ParameterDeclarationNode(new IdentifierNode("client"),  new SimpleTypeNode(new IdentifierNode("OkHttpClient"))),
            new ParameterDeclarationNode(new IdentifierNode("baseUrl"), new SimpleTypeNode(new IdentifierNode("HttpUrl"))),
            new ParameterDeclarationNode(new IdentifierNode("mapper"),  new SimpleTypeNode(new IdentifierNode("ObjectMapper"))),
        };
        var ctorBody = new BlockNode(
        [
            new ExpressionStatementNode(AssignThis("client",  "client")),
            new ExpressionStatementNode(AssignThis("baseUrl", "baseUrl")),
            new ExpressionStatementNode(AssignThis("mapper",  "mapper")),
        ]);
        var fields = new List<PropertyDeclarationNode> { clientField, baseUrlField, mapperField };
        var methods = new List<DeclarationNode>();
        if (transportDiagnostics)
        {
            var observer = new IdentifierNode("onValioDiagnostic");
            var observerType = new GenericTypeNode(new IdentifierNode("Consumer"),
                [new SimpleTypeNode(new IdentifierNode("ValioCallDiagnostic"))]);
            fields.Add(new PropertyDeclarationNode(observer, observerType, isReadOnly: true));
            methods.Add(new MethodDeclarationNode(
                name: new IdentifierNode(className),
                parameters: [.. ctorParams, new ParameterDeclarationNode(observer, observerType)],
                body: new BlockNode([.. ctorBody.Statements, new ExpressionStatementNode(AssignThis(observer.Name, observer.Name))]),
                documentation: new CommentNode("The optional observer receives immutable metadata for each operation.", CommentKind.MultiLine)));
            ctorBody = new BlockNode([new ExpressionStatementNode(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("this")),
                [.. ctorParams.Select(p => new IdentifierExpressionNode(p.Name)), new LiteralExpressionNode(null, LiteralKind.Null)]))]);
        }
        var ctor = new MethodDeclarationNode(
            name: new IdentifierNode(className),
            returnType: null,
            parameters: ctorParams,
            body: ctorBody,
            accessModifier: AccessModifier.Public);

        foreach (var op in client.Operations)
        {
            methods.Add(BuildOperationMethod(op, importTargets, modelsPackage, transportDiagnostics));
            methods.Add(BuildOperationMethod(op, importTargets, modelsPackage, transportDiagnostics, exposeCall: true));
        }

        var cls = new JavaClassDeclarationNode(
            name: new IdentifierNode(className),
            isFinal: true,
            fields: fields,
            constructor: ctor,
            members: methods);

        var imports = importTargets
            .Select(t => new JavaImportNode(t))
            .ToImmutableList();

        return new JavaSourceFileNode(
            package: pkg,
            imports: imports,
            declarations: new DeclarationNode[] { cls }.ToImmutableList());
    }

    /// <summary>Builds one operation with checked HTTP status and typed JSON deserialization.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="importTargets">The imports accumulated for this source file.</param>
    /// <param name="modelsPackage">The generated declaration package.</param>
    /// <param name="transportDiagnostics">Whether to observe the request, response and failure phases.</param>
    /// <param name="exposeCall">Whether a callback exposes the native Call before transport execution for cancellation.</param>
    /// <returns>The generated method declaration.</returns>
    /// <exception cref="NotSupportedException">OkHttp cannot send a required body or Jackson cannot describe a response type.</exception>
    private MethodDeclarationNode BuildOperationMethod(IrOperation op, ISet<string> importTargets, string modelsPackage,
        bool transportDiagnostics, bool exposeCall = false)
    {
        var methodName = _namingConverter.ToCamelCase(op.MethodName);

        var parameters = new List<ParameterDeclarationNode>();
        var statements = new List<StatementNode>();
        foreach (var (location, group) in new[] { ("path", op.PathParameters), ("query", op.QueryParameters), ("header", op.HeaderParameters) })
        {
            foreach (var source in group)
            {
                var parameter = BuildParam(source, importTargets, modelsPackage);
                parameters.Add(parameter);
                if (source.IsRequired && parameter.Type is not SimpleTypeNode { IsPrimitive: true } &&
                    (location == "path" || !AllowsNull(source.Type)))
                    statements.Add(RejectNull(parameter.Name.Name, $"{methodName}: Required {location} parameter '{source.OriginalName}' is null."));
            }
        }
        if (op.RequestBody != null)
        {
            var bodyType = _typeMapper.MapType(op.RequestBody.Type, preferUnboxed: false);
            foreach (var im in _typeMapper.CollectImports(op.RequestBody.Type)) importTargets.Add(im);
            CollectModelImports(op.RequestBody.Type, importTargets, modelsPackage);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode("body"),
                type: bodyType,
                isRequired: op.RequestBody.IsRequired));
            if (op.HttpMethod.ToUpperInvariant() is "GET" or "HEAD")
            {
                var reason = $"{op.OriginalMethodName}: OkHttp does not support a request body for {op.HttpMethod.ToUpperInvariant()}.";
                if (op.RequestBody.IsRequired)
                    throw new NotSupportedException(reason);
                statements.Add(new IfStatementNode(new BinaryExpressionNode(Id("body"), BinaryOperator.NotEqual,
                    new LiteralExpressionNode(null, LiteralKind.Null)), Failure("IllegalArgumentException", reason)));
            }
            else if (op.RequestBody.IsRequired && !AllowsNull(op.RequestBody.Type))
                statements.Add(RejectNull("body", $"{methodName}: Required request body is null."));
        }

        var returnType = ResolveReturnType(op, importTargets, modelsPackage, out var returnTypeToken, out var nullableResponse,
            out var nativeReader, out var preferText);
        if (exposeCall)
            parameters.Add(new ParameterDeclarationNode(new IdentifierNode("callReady"),
                new GenericTypeNode(new IdentifierNode("Consumer"), [new SimpleTypeNode(new IdentifierNode("Call"))])));

        if (transportDiagnostics) statements.Add(Diagnostic("serializing"));
        var urlInit = BuildUrlExpression(op, statements, transportDiagnostics);
        statements.Add(new VariableDeclarationStatementNode(
            name: new IdentifierNode("url"),
            type: new SimpleTypeNode(new IdentifierNode("HttpUrl")),
            initializer: urlInit));

        var requestInit = BuildRequestExpression(op, statements, transportDiagnostics);
        statements.Add(new VariableDeclarationStatementNode(
            name: new IdentifierNode("request"),
            type: new SimpleTypeNode(new IdentifierNode("Request")),
            initializer: requestInit));

        // try (Response response = client.newCall(request).execute()) { ... }
        var responseInitExpr = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new CallExpressionNode(
                    target: new MemberAccessExpressionNode(
                        @object: new IdentifierExpressionNode(new IdentifierNode("client")),
                        member: new IdentifierNode("newCall")),
                    arguments: new ExpressionNode[] { new IdentifierExpressionNode(new IdentifierNode("request")) }),
                member: new IdentifierNode("execute")),
            arguments: ImmutableList<ExpressionNode>.Empty);
        if (transportDiagnostics) statements.Add(Diagnostic("transport", "request"));
        if (exposeCall || transportDiagnostics)
        {
            statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("call"),
                new SimpleTypeNode(new IdentifierNode("Call")),
                new CallExpressionNode(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("client")), new IdentifierNode("newCall")),
                    [new IdentifierExpressionNode(new IdentifierNode("request"))])));
            if (transportDiagnostics) statements.Add(Diagnostic("track", "call"));
        }
        if (exposeCall)
        {
            statements.Add(new IfStatementNode(new BinaryExpressionNode(new IdentifierExpressionNode(new IdentifierNode("callReady")),
                BinaryOperator.NotEqual, new LiteralExpressionNode(null, LiteralKind.Null)), new BlockNode([
                    new ExpressionStatementNode(new CallExpressionNode(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("callReady")), new IdentifierNode("accept")),
                        [new IdentifierExpressionNode(new IdentifierNode("call"))])),
                ])));
            statements.Add(new IfStatementNode(new CallExpressionNode(new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("call")), new IdentifierNode("isCanceled"))), new BlockNode([
                    new ThrowStatementNode(new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("IOException")),
                        [new LiteralExpressionNode("Canceled", LiteralKind.String)], isNewExpression: true)),
                ])));
        }
        if (transportDiagnostics) statements.Add(Diagnostic("sent"));
        var responseResource = exposeCall || transportDiagnostics ? "Response response = call.execute()" : $"Response response = {ExpressionToString(responseInitExpr)}";

        var status = new CallExpressionNode(new MemberAccessExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode("response")), new IdentifierNode("isSuccessful")));
        var tryStatements = new List<StatementNode>
        {
            new IfStatementNode(new BinaryExpressionNode(status, BinaryOperator.Equal,
                new LiteralExpressionNode(false, LiteralKind.Boolean)), new BlockNode([
                    new ThrowStatementNode(new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("IOException")),
                        [new BinaryExpressionNode(new LiteralExpressionNode($"{methodName}: HTTP ", LiteralKind.String), BinaryOperator.Add,
                            new CallExpressionNode(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("response")), new IdentifierNode("code"))))],
                        isNewExpression: true)),
                ])),
        };
        if (transportDiagnostics) tryStatements.Insert(0, Diagnostic("received", "response"));
        if (returnTypeToken != null || nativeReader != null)
        {
            AddBodylessCases(op, tryStatements);
            var responseBody = new CallExpressionNode(new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("response")), new IdentifierNode("body")));
            tryStatements.Add(new IfStatementNode(new BinaryExpressionNode(responseBody,
                BinaryOperator.Equal, new LiteralExpressionNode(null, LiteralKind.Null)),
                Failure("IOException", $"{methodName}: Missing response body.", transportDiagnostics ? Diagnostic("invalidResponse") : null)));
            if (nativeReader != null)
            {
                var read = new ReturnStatementNode(Call(responseBody, nativeReader));
                if (returnTypeToken is null)
                    tryStatements.Add(read);
                else
                {
                    var media = Call(responseBody, "contentType");
                    var hasType = new BinaryExpressionNode(media, preferText ? BinaryOperator.Equal : BinaryOperator.NotEqual,
                        new LiteralExpressionNode(null, LiteralKind.Null));
                    var text = Call(Text("text"), "equals", Call(media, "type"));
                    tryStatements.Add(new IfStatementNode(new BinaryExpressionNode(hasType,
                        preferText ? BinaryOperator.LogicalOr : BinaryOperator.LogicalAnd, text), new BlockNode([read])));
                }
            }
        }
        if (returnTypeToken != null)
        {
            var responseBody = Call(Id("response"), "body");
            var source = new CallExpressionNode(new MemberAccessExpressionNode(responseBody, new IdentifierNode("source")));
            tryStatements.Add(new IfStatementNode(
                new CallExpressionNode(new MemberAccessExpressionNode(source, new IdentifierNode("exhausted"))),
                Failure("IOException", $"{methodName}: Empty JSON response body.", transportDiagnostics ? Diagnostic("invalidJson") : null)));
            if (transportDiagnostics) tryStatements.Add(Diagnostic("processing"));
            var readValueCall = new CallExpressionNode(
                target: new MemberAccessExpressionNode(
                    @object: new IdentifierExpressionNode(new IdentifierNode("mapper")),
                    member: new IdentifierNode("readValue")),
                arguments: new ExpressionNode[]
                {
                    new CallExpressionNode(new MemberAccessExpressionNode(responseBody, new IdentifierNode("byteStream"))),
                    returnTypeToken,
                });
            var decoded = new IdentifierExpressionNode(new IdentifierNode("_decoded"));
            var decode = new List<StatementNode>
            {
                new VariableDeclarationStatementNode(decoded.Identifier, returnType, readValueCall)
            };
            if (!nullableResponse)
                decode.Add(new IfStatementNode(new BinaryExpressionNode(decoded, BinaryOperator.Equal, new LiteralExpressionNode(null, LiteralKind.Null)),
                    Failure("IOException", $"{methodName}: JSON response body is null.", transportDiagnostics ? Diagnostic("invalidResponse") : null)));
            decode.Add(new ReturnStatementNode(decoded));
            // Jackson exceptions may quote the offending input. Translate only decoding failures.
            tryStatements.Add(new TryCatchStatementNode(new BlockNode(decode), [
                new CatchClauseNode(transportDiagnostics
                        ? new BlockNode([Diagnostic("decodingFailed", "_invalidJson"), new ThrowStatementNode(Id("_invalidJson"))])
                        : Failure("IOException", $"{methodName}: Invalid JSON response body."),
                    new SimpleTypeNode(new IdentifierNode("com.fasterxml.jackson.core.JsonProcessingException")), new IdentifierNode("_invalidJson"))
            ]));
        }
        var tryBlock = new BlockNode(tryStatements);
        var tryMetadata = new Dictionary<string, object>
        {
            ["withResources"] = new[] { responseResource }
        };
        var tryCatch = new TryCatchStatementNode(
            tryBlock: tryBlock,
            catchClauses: null,
            finallyBlock: null,
            documentation: null,
            metadata: tryMetadata);
        statements.Add(tryCatch);

        var body = transportDiagnostics ? ObserveOperation(op, statements) : new BlockNode(statements);

        var docLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(op.Summary))
            docLines.Add(op.Summary!);
        if (!string.IsNullOrWhiteSpace(op.Description))
        {
            if (docLines.Count > 0) docLines.Add("");
            docLines.Add(op.Description!);
        }
        if (exposeCall)
            docLines.Add("The callReady callback receives the native OkHttp Call before sending; retain it and invoke cancel() to abort this request. The injected client retains its interceptors and authenticator.");
        var doc = docLines.Count > 0 ? new CommentNode(string.Join("\n", docLines), CommentKind.MultiLine) : null;

        var methodMetadata = new Dictionary<string, object>
        {
            ["throws"] = (IReadOnlyList<string>)new[] { "IOException" },
        };

        return new MethodDeclarationNode(
            name: new IdentifierNode(methodName),
            returnType: returnType ?? new SimpleTypeNode(new IdentifierNode("void"), isPrimitive: true),
            parameters: parameters,
            body: body,
            accessModifier: AccessModifier.Public,
            documentation: doc,
            metadata: methodMetadata);
    }

    /// <summary>Wraps the entire operation so early guards and late streaming failures preserve the original exception.</summary>
    /// <param name="operation">The contract from which to take the operation ID, verb and route template.</param>
    /// <param name="statements">The operation's existing validation, serialization and OkHttp statements.</param>
    /// <returns>The per-call state declaration and instrumented operation.</returns>
    private static BlockNode ObserveOperation(IrOperation operation, IReadOnlyList<StatementNode> statements)
    {
        var attempt = new IdentifierNode("ValioCallDiagnostic.Attempt");
        var failure = new IdentifierNode("_valioFailure");
        var path = operation.Path.Split(['?', '#'], 2)[0];
        return new BlockNode([
            new VariableDeclarationStatementNode(new IdentifierNode("_valio"), new SimpleTypeNode(attempt),
                new CallExpressionNode(new IdentifierExpressionNode(attempt), [
                    new LiteralExpressionNode(operation.OriginalMethodName, LiteralKind.String),
                    new LiteralExpressionNode(operation.HttpMethod.ToUpperInvariant(), LiteralKind.String),
                    new LiteralExpressionNode(path, LiteralKind.String),
                    BuildThis("onValioDiagnostic")
                ], isNewExpression: true)),
            new TryCatchStatementNode(new BlockNode(statements), [
                new CatchClauseNode(new BlockNode([new ThrowStatementNode(Call(Id("_valio"), "failed",
                    new IdentifierExpressionNode(failure)))]), new SimpleTypeNode(new IdentifierNode("Exception")), failure)
            ])
        ]);
    }

    /// <summary>Invokes a phase transition on the current operation's private diagnostic state.</summary>
    /// <param name="member">The runtime method for the current phase.</param>
    /// <param name="argument">The local variable passed to the runtime, if needed.</param>
    /// <returns>A structured Java call statement.</returns>
    private static ExpressionStatementNode Diagnostic(string member, string? argument = null) =>
        new(new CallExpressionNode(new MemberAccessExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode("_valio")), new IdentifierNode(member)),
            argument is null ? [] : [new IdentifierExpressionNode(new IdentifierNode(argument))]));

    /// <summary>Recognizes contracts that explicitly permit null even when supplied as required arguments.</summary>
    /// <param name="type">The operation parameter or request schema.</param>
    /// <returns>True when a null reference can represent this schema.</returns>
    private static bool AllowsNull(IrType type) => type switch
    {
        IrOptionalType or IrNullableType or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Any or IrPrimitiveKind.Null } => true,
        IrUnionType union => union.Types.Any(AllowsNull),
        _ => false
    };

    /// <summary>Rejects missing references before String.valueOf can turn them into the literal text null.</summary>
    /// <param name="name">The Java argument identifier.</param>
    /// <param name="message">The operation and affected parameter without the caller's data.</param>
    /// <returns>A standalone early exception guard.</returns>
    private static IfStatementNode RejectNull(string name, string message) =>
        new(new BinaryExpressionNode(new IdentifierExpressionNode(new IdentifierNode(name)), BinaryOperator.Equal,
            new LiteralExpressionNode(null, LiteralKind.Null)), Failure("IllegalArgumentException", message));

    /// <summary>Constructs an exception using only a contract-derived diagnostic.</summary>
    /// <param name="type">The Java exception type.</param>
    /// <param name="message">The static diagnostic associated with this operation.</param>
    /// <param name="phase">An optional transition before throwing a sanitized exception.</param>
    /// <returns>A block that throws without attaching the rejected value or parser exception.</returns>
    private static BlockNode Failure(string type, string message, StatementNode? phase = null)
    {
        var failure = new ThrowStatementNode(new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode(type)),
            [new LiteralExpressionNode(message, LiteralKind.String)], isNewExpression: true));
        return new BlockNode(phase is null ? [failure] : [phase, failure]);
    }

    /// <summary>Builds a Java method parameter and its recursive declaration imports.</summary>
    /// <param name="p">The source parameter.</param>
    /// <param name="importTargets">The source file imports.</param>
    /// <param name="modelsPackage">The generated declaration package.</param>
    /// <returns>The mapped method parameter.</returns>
    private ParameterDeclarationNode BuildParam(IrParameter p, ISet<string> importTargets, string modelsPackage)
    {
        var typeNode = _typeMapper.MapType(p.Type, preferUnboxed: p.IsRequired);
        foreach (var im in _typeMapper.CollectImports(p.Type)) importTargets.Add(im);
        CollectModelImports(p.Type, importTargets, modelsPackage);
        var name = ParameterName(p.Name);
        return new ParameterDeclarationNode(
            name: new IdentifierNode(name),
            type: typeNode,
            isRequired: p.IsRequired);
    }

    /// <summary>Skips decoding when a successful status has no payload, respecting exact overrides of a 2XX range.</summary>
    /// <param name="op">The operation containing exact and range response entries.</param>
    /// <param name="statements">The response statements immediately after the HTTP failure guard.</param>
    private static void AddBodylessCases(IrOperation op, List<StatementNode> statements)
    {
        var range = op.Responses.FirstOrDefault(r => r.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        var except = range is { Type: null };
        var codes = op.Responses.Where(r => (r.Type is not null && r.StatusCode is not ("204" or "205")) == except)
            .Select(r => int.TryParse(r.StatusCode, out var code) ? code : 0).Where(code => code is >= 200 and < 300).ToList();
        if (range?.Type != null) codes.AddRange([204, 205]);
        if (codes.Count == 0) return;
        var skip = codes.Distinct().Select(code => (ExpressionNode)new BinaryExpressionNode(Call(Id("response"), "code"),
            except ? BinaryOperator.NotEqual : BinaryOperator.Equal, new LiteralExpressionNode(code, LiteralKind.Number)))
            .Aggregate((left, right) => new BinaryExpressionNode(left,
                except ? BinaryOperator.LogicalAnd : BinaryOperator.LogicalOr, right));
        statements.Add(new IfStatementNode(skip,
            new BlockNode([new ReturnStatementNode(new LiteralExpressionNode(null, LiteralKind.Null))])));
    }

    /// <summary>Resolves the success payload without erasing generic collection element types.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="importTargets">The source file imports.</param>
    /// <param name="modelsPackage">The generated declaration package.</param>
    /// <param name="returnClassToken">The Jackson class or JavaType expression used for deserialization.</param>
    /// <param name="nullableResponse">Whether the selected schema accepts a JSON null document.</param>
    /// <param name="nativeReader">The OkHttp body reader for a raw byte stream or plain string, otherwise null.</param>
    /// <param name="preferText">Whether to use plain text if a text/JSON response omits its Content-Type.</param>
    /// <returns>The Java payload type or void.</returns>
    private TypeNode? ResolveReturnType(IrOperation op, ISet<string> importTargets, string modelsPackage,
        out ExpressionNode? returnClassToken, out bool nullableResponse, out string? nativeReader, out bool preferText)
    {
        returnClassToken = null;
        nullableResponse = false;
        nativeReader = null;
        preferText = false;
        var success = op.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? null :
            op.Responses.FirstOrDefault(r => r.StatusCode.StartsWith('2') && r.StatusCode is not ("204" or "205") && r.Type != null);
        if (success?.Type == null)
        {
            return new SimpleTypeNode(new IdentifierNode("void"), isPrimitive: true);
        }

        nullableResponse = AllowsNull(success.Type);
        var typeNode = _typeMapper.MapType(success.Type, preferUnboxed: false);
        foreach (var im in _typeMapper.CollectImports(success.Type)) importTargets.Add(im);

        CollectModelImports(success.Type, importTargets, modelsPackage);
        var mediaTypes = success.ContentTypes.Select(value => value.Split(';', 2)[0].Trim()).ToArray();
        var media = mediaTypes.FirstOrDefault();
        if (Unwrap(success.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String } &&
            mediaTypes.Any(value => value.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
        {
            nativeReader = "string";
            preferText = media!.StartsWith("text/", StringComparison.OrdinalIgnoreCase);
            if (!mediaTypes.Any(value => value.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                    value.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
                return typeNode;
        }
        if (typeNode is ArrayTypeNode)
        {
            if (media?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true ||
                media?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true)
                returnClassToken = Id("byte[].class");
            else nativeReader = "bytes";
            return typeNode;
        }
        returnClassToken = typeNode is SimpleTypeNode simple
            ? new IdentifierExpressionNode(new IdentifierNode(simple.Name.Name + ".class"))
            : BuildJacksonType(typeNode);

        return typeNode;
    }

    /// <summary>Builds a Jackson JavaType recursively so list and map payloads remain typed.</summary>
    /// <param name="type">The mapped Java type.</param>
    /// <returns>The runtime Jackson type descriptor.</returns>
    private static ExpressionNode BuildJacksonType(TypeNode type)
    {
        var factory = new CallExpressionNode(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("mapper")), new IdentifierNode("getTypeFactory")));
        if (type is GenericTypeNode generic)
        {
            var arguments = new List<ExpressionNode> { new IdentifierExpressionNode(new IdentifierNode(generic.Name.Name + ".class")) };
            arguments.AddRange(generic.TypeArguments.Select(BuildJacksonType));
            return new CallExpressionNode(new MemberAccessExpressionNode(factory, new IdentifierNode("constructParametricType")), arguments);
        }
        if (type is SimpleTypeNode simple)
            return new CallExpressionNode(new MemberAccessExpressionNode(factory, new IdentifierNode("constructType")),
                [new IdentifierExpressionNode(new IdentifierNode(simple.Name.Name + ".class"))]);
        throw new NotSupportedException($"Java response type '{type.GetType().Name}' cannot be deserialized safely.");
    }

    /// <summary>Collects declaration imports nested in optional values and containers.</summary>
    /// <param name="type">The IR type to inspect.</param>
    /// <param name="imports">The source file imports.</param>
    /// <param name="package">The generated declaration package.</param>
    private static void CollectModelImports(IrType type, ISet<string> imports, string package)
    {
        switch (type)
        {
            case IrModelReference reference: imports.Add($"{package}.{reference.ModelName}"); break;
            case IrArrayType array: CollectModelImports(array.ElementType, imports, package); break;
            case IrDictionaryType dictionary:
                CollectModelImports(dictionary.KeyType, imports, package);
                CollectModelImports(dictionary.ValueType, imports, package);
                break;
            case IrNullableType nullable: CollectModelImports(nullable.InnerType, imports, package); break;
            case IrOptionalType optional: CollectModelImports(optional.InnerType, imports, package); break;
        }
    }

    /// <summary>Builds a member access to a generated client field.</summary>
    /// <param name="field">The field identifier.</param>
    /// <returns>The this-qualified field expression.</returns>
    private static MemberAccessExpressionNode BuildThis(string field) =>
        new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode("this")),
            member: new IdentifierNode(field));

    /// <summary>Builds a constructor assignment to an injected dependency.</summary>
    /// <param name="field">The destination field.</param>
    /// <param name="value">The constructor parameter.</param>
    /// <returns>The assignment expression.</returns>
    private static BinaryExpressionNode AssignThis(string field, string value) =>
        new BinaryExpressionNode(
            left: BuildThis(field),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode(value)));

    /// <summary>Builds the request URL while preserving original query names.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="statements">The operation body receiving separate query parameter guards.</param>
    /// <param name="transportDiagnostics">Whether to mark rejected path segments as validation failures.</param>
    /// <returns>The final HttpUrl expression.</returns>
    private ExpressionNode BuildUrlExpression(IrOperation op, List<StatementNode> statements, bool transportDiagnostics)
    {
        ExpressionNode chain = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("baseUrl")),
                member: new IdentifierNode("newBuilder")),
            arguments: ImmutableList<ExpressionNode>.Empty);

        foreach (var path in op.PathParameters.Where(p => Unwrap(p.Type) is IrArrayType))
        {
            var value = Id(ParameterName(path.Name));
            var joiner = Id("_encodedPath_" + value.Identifier.Name);
            var item = Id("_wireItem");
            statements.Add(new VariableDeclarationStatementNode(joiner.Identifier, initializer:
                new CallExpressionNode(Id("java.util.StringJoiner"), [Text(PathSeparator(path))], isNewExpression: true)));
            var encodedItem = EncodePathItem(item);
            if (path.Style == IrParameterStyle.Label && path.Explode == true)
                encodedItem = Call(encodedItem, "replace", Text("."), Text("%2E"));
            statements.Add(new ForEachStatementNode(item.Identifier, value, new BlockNode([
                new ExpressionStatementNode(Call(joiner, "add", encodedItem))
            ])));
        }
        var index = 0;
        foreach (var segment in op.Path.TrimStart('/').Split('/'))
        {
            var parameters = op.PathParameters.Where(p => segment.Contains("{" + p.OriginalName + "}", StringComparison.Ordinal)).ToArray();
            var encoded = parameters.Any(p => Unwrap(p.Type) is IrArrayType || p.Style is IrParameterStyle.Label or IrParameterStyle.Matrix);
            var value = BuildPathExpression(new IrOperation(op) { Path = segment }, encoded);
            if (encoded || parameters.Any(p => Unwrap(p.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String }))
            {
                var part = Id($"_pathSegment{index++}");
                statements.Add(new VariableDeclarationStatementNode(part.Identifier, initializer: value));
                // OkHttp normalizes a segment such as .%2E to its parent, even in an encoded path.
                ExpressionNode normalized = encoded ? Call(part, "replace", Text("%2E"), Text(".")) : part;
                var dot = new BinaryExpressionNode(Call(Text("."), "equals", normalized), BinaryOperator.LogicalOr,
                    Call(Text(".."), "equals", normalized));
                statements.Add(new IfStatementNode(new BinaryExpressionNode(Call(part, "isEmpty"), BinaryOperator.LogicalOr, dot),
                    Failure("IllegalArgumentException", $"{_namingConverter.ToCamelCase(op.MethodName)}: Invalid path segment.",
                        transportDiagnostics ? Diagnostic("invalidRequest") : null)));
                value = part;
            }
            chain = Call(chain, encoded ? "addEncodedPathSegment" : "addPathSegment", value);
        }

        if (op.QueryParameters.Count > 0)
        {
            statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("_urlBuilder"),
                new SimpleTypeNode(new IdentifierNode("HttpUrl.Builder")), chain));
            chain = new IdentifierExpressionNode(new IdentifierNode("_urlBuilder"));
        }
        foreach (var query in op.QueryParameters)
        {
            var value = Id(ParameterName(query.Name));
            var write = WireParameter(query, value, query: true, text => new ExpressionStatementNode(
                Call(chain, "addQueryParameter", Text(query.OriginalName), text)));
            statements.AddRange(WhenPresent(query, value, write));
        }

        chain = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: chain,
                member: new IdentifierNode("build")),
            arguments: ImmutableList<ExpressionNode>.Empty);

        return chain;
    }

    /// <summary>Escapes an individual path value before inserting OpenAPI collection delimiters.</summary>
    /// <param name="value">One scalar or array element from the caller.</param>
    /// <returns>The percent-encoded value with RFC 3986 space and unreserved character handling.</returns>
    private static CallExpressionNode EncodePathItem(ExpressionNode value)
    {
        var encoded = Call(Id("java.net.URLEncoder"), "encode", Call(Id("String"), "valueOf", value),
            Id("java.nio.charset.StandardCharsets.UTF_8"));
        encoded = Call(encoded, "replace", Text("+"), Text("%20"));
        encoded = Call(encoded, "replace", Text("%7E"), Text("~"));
        return Call(encoded, "replace", Text("*"), Text("%2A"));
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

    /// <summary>Chooses the delimiter inserted between separately escaped array items.</summary>
    /// <param name="parameter">The path array and its explode flag.</param>
    /// <returns>The repeated prefix for exploded labels or matrix fields, otherwise a comma.</returns>
    private static string PathSeparator(IrParameter parameter) =>
        parameter.Explode == true && PathPrefix(parameter) is { Length: > 0 } prefix ? prefix : ",";

    /// <summary>Builds an operation path from literal fragments and declared path parameters.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="encoded">Whether this segment contains delimiters requiring separately escaped values.</param>
    /// <returns>The Java path expression.</returns>
    private ExpressionNode BuildPathExpression(IrOperation op, bool encoded)
    {
        var parts = OpenApiPathExpressionBuilder.Build(op, parameter =>
        {
            var name = ParameterName(parameter.Name);
            ExpressionNode value = Unwrap(parameter.Type) is IrArrayType ? Call(Id("_encodedPath_" + name), "toString") :
                encoded ? EncodePathItem(Id(name)) : Call(Id("String"), "valueOf", Id(name));
            return PathPrefix(parameter) is { Length: > 0 } prefix
                ? new BinaryExpressionNode(Text(prefix), BinaryOperator.Add, value) : value;
        }).Parts.ToList();

        // Chain "+" left-to-right; ensure first part is a string literal.
        if (parts.Count == 0) return new LiteralExpressionNode(string.Empty, LiteralKind.String);
        if (parts[0] is not LiteralExpressionNode)
            parts.Insert(0, new LiteralExpressionNode(string.Empty, LiteralKind.String));
        ExpressionNode current = parts[0];
        for (int j = 1; j < parts.Count; j++)
        {
            current = new BinaryExpressionNode(
                left: current,
                @operator: BinaryOperator.Add,
                right: parts[j]);
        }
        return current;
    }

    /// <summary>Builds a request with a real JSON body or an empty body required by the HTTP verb.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="statements">The operation body receiving separate header guards.</param>
    /// <param name="transportDiagnostics">Whether to classify a rejected header as a validation error.</param>
    /// <returns>The built OkHttp request.</returns>
    private ExpressionNode BuildRequestExpression(IrOperation op, List<StatementNode> statements, bool transportDiagnostics)
    {
        // new Request.Builder().url(url).{method}(body|nothing).build()
        ExpressionNode chain = new CallExpressionNode(
            target: new IdentifierExpressionNode(new IdentifierNode("Request.Builder")),
            arguments: ImmutableList<ExpressionNode>.Empty,
            isNewExpression: true);

        chain = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: chain,
                member: new IdentifierNode("url")),
            arguments: new ExpressionNode[] { new IdentifierExpressionNode(new IdentifierNode("url")) });

        var verb = op.HttpMethod.ToUpperInvariant();
        ExpressionNode absent = verb is "POST" or "PUT" or "PATCH"
            ? Call(Id("okhttp3.RequestBody"), "create", Text(""), new LiteralExpressionNode(null, LiteralKind.Null))
            : new LiteralExpressionNode(null, LiteralKind.Null);
        ExpressionNode payload = absent;
        if (op.RequestBody is { } body && verb is not ("GET" or "HEAD"))
        {
            var media = body.ContentType ?? "application/json";
            var binary = !body.IsJson && Unwrap(body.Type) is IrPrimitiveType
                { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File };
            ExpressionNode encoded = binary ? Id("body") :
                media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ? Call(Id("String"), "valueOf", Id("body")) :
                Call(Id("mapper"), "writeValueAsBytes", Id("body"));
            payload = Call(Id("okhttp3.RequestBody"), "create", encoded, Call(Id("okhttp3.MediaType"), "get", Text(media)));
            if (!body.IsRequired)
                payload = new ConditionalExpressionNode(new BinaryExpressionNode(Id("body"), BinaryOperator.Equal,
                    new LiteralExpressionNode(null, LiteralKind.Null)), absent, payload);
            if (transportDiagnostics)
            {
                statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("_valioBody"),
                    new SimpleTypeNode(new IdentifierNode("okhttp3.RequestBody")), payload));
                payload = Id("_valioBody");
            }
        }
        if (transportDiagnostics) statements.Add(Diagnostic("invalidRequest"));
        chain = Call(chain, "method", Text(verb), payload);

        if (op.HeaderParameters.Count > 0)
        {
            statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("_requestBuilder"),
                new SimpleTypeNode(new IdentifierNode("Request.Builder")), chain));
            chain = new IdentifierExpressionNode(new IdentifierNode("_requestBuilder"));
        }
        foreach (var header in op.HeaderParameters)
        {
            var value = Id(ParameterName(header.Name));
            var write = WireParameter(header, value, query: false, text => new ExpressionStatementNode(
                Call(chain, "header", Text(header.OriginalName), text)));
            // Native header errors can include the rejected value. Keep them only as the diagnostic cause.
            var rejected = Failure("IllegalArgumentException", $"{_namingConverter.ToCamelCase(op.MethodName)}: Invalid header '{header.OriginalName}'.");
            var safeHeader = new TryCatchStatementNode(new BlockNode(write), [
                new CatchClauseNode(rejected, new SimpleTypeNode(new IdentifierNode("IllegalArgumentException")), new IdentifierNode("_invalidHeader"))
            ]);
            statements.AddRange(WhenPresent(header, value, transportDiagnostics ? write : [safeHeader]));
        }
        chain = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: chain,
                member: new IdentifierNode("build")),
            arguments: ImmutableList<ExpressionNode>.Empty);

        return chain;
    }

    /// <summary>Guards only one optional argument so each builder operation appears once.</summary>
    /// <param name="parameter">The source query or header parameter.</param>
    /// <param name="argument">The corresponding Java argument.</param>
    /// <param name="statements">The actions that write this value to the builder.</param>
    /// <returns>The actions for required arguments or a standalone null check otherwise.</returns>
    private static IReadOnlyList<StatementNode> WhenPresent(IrParameter parameter, ExpressionNode argument,
        IReadOnlyList<StatementNode> statements) =>
        parameter.IsRequired && !AllowsNull(parameter.Type) ? statements : [new IfStatementNode(
            new BinaryExpressionNode(argument, BinaryOperator.NotEqual, new LiteralExpressionNode(null, LiteralKind.Null)),
            new BlockNode(statements))];

    /// <summary>Projects scalars, repeated query entries and delimited arrays without collection debug syntax.</summary>
    /// <param name="parameter">The declared wire style and value type.</param>
    /// <param name="value">The request argument.</param>
    /// <param name="query">Whether form-style arrays may repeat their wire name.</param>
    /// <param name="write">The builder action for one serialized field.</param>
    /// <returns>The ordered statements, including any required loop.</returns>
    private static IReadOnlyList<StatementNode> WireParameter(IrParameter parameter, IdentifierExpressionNode value, bool query,
        Func<ExpressionNode, StatementNode> write)
    {
        if (Unwrap(parameter.Type) is not IrArrayType)
            return [write(Call(Id("String"), "valueOf", value))];

        var item = Id("_wireItem");
        var text = Call(Id("String"), "valueOf", item);
        if (query && (parameter.Style is null or IrParameterStyle.Form) && parameter.Explode != false)
            return [new ForEachStatementNode(item.Identifier, value, new BlockNode([write(text)]))];

        var separator = parameter.Style switch
        {
            IrParameterStyle.PipeDelimited => "|", IrParameterStyle.SpaceDelimited => " ", _ => ",",
        };
        var joiner = Id("_wireValues_" + value.Identifier.Name);
        return [
            new VariableDeclarationStatementNode(joiner.Identifier, initializer:
                new CallExpressionNode(Id("java.util.StringJoiner"), [Text(separator)], isNewExpression: true)),
            new ForEachStatementNode(item.Identifier, value,
                new BlockNode([new ExpressionStatementNode(Call(joiner, "add", text))])),
            write(Call(joiner, "toString"))
        ];
    }

    /// <summary>Returns the schema type beneath optional and nullable wrappers.</summary>
    /// <param name="type">The declared value type.</param>
    /// <returns>The unwrapped schema type.</returns>
    private static IrType Unwrap(IrType type) => type switch
    {
        IrNullableType nullable => Unwrap(nullable.InnerType),
        IrOptionalType optional => Unwrap(optional.InnerType),
        _ => type,
    };

    /// <summary>Builds a reference to a Java variable or type.</summary>
    /// <param name="name">The Java identifier.</param>
    /// <returns>The reference expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    /// <summary>Preserves the original wire text for escaping by the renderer.</summary>
    /// <param name="value">The contract literal.</param>
    /// <returns>A Java string literal.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Builds a structured Java call on a native transport or serializer.</summary>
    /// <param name="receiver">The target instance or class.</param>
    /// <param name="method">The declared member identifier.</param>
    /// <param name="arguments">The positional arguments.</param>
    /// <returns>The native call expression.</returns>
    private static CallExpressionNode Call(ExpressionNode receiver, string method, params ExpressionNode[] arguments) =>
        new(new MemberAccessExpressionNode(receiver, new IdentifierNode(method)), arguments);

    /// <summary>Prevents wire arguments from shadowing transport variables or injected fields.</summary>
    /// <param name="source">The unique IR argument name.</param>
    /// <returns>The generated Java parameter name, independent of the wire name.</returns>
    private string ParameterName(string source)
    {
        var name = _namingConverter.ToCamelCase(source);
        return JavaReservedWords.Reserved.Contains(name) || name is "body" or "client" or "baseUrl" or "mapper" or
            "call" or "callReady" or "response" or "url" or "request" ? name + "_" : name;
    }

    /// <summary>Resolves the shared package for generated clients and their optional observer.</summary>
    /// <param name="rootPackage">The configured Java package.</param>
    /// <returns>The normalized API package.</returns>
    internal static string ApiPackage(string rootPackage) => NormalizePackage($"{rootPackage}.api");

    /// <summary>Normalizes a configured package into Java dotted notation.</summary>
    /// <param name="pkg">The configured package.</param>
    /// <returns>The normalized package.</returns>
    private static string NormalizePackage(string pkg) => pkg.Trim('.').Replace('/', '.');

    /// <summary>Derives a stable public Java client class name.</summary>
    /// <param name="clientName">The source operation group.</param>
    /// <returns>The generated public class identifier.</returns>
    private static string BuildClassName(string clientName)
    {
        if (string.IsNullOrWhiteSpace(clientName)) return "ApiClient";
        return clientName.EndsWith("Api", StringComparison.OrdinalIgnoreCase)
            ? clientName
            : clientName + "Api";
    }

    /// <summary>Formats the restricted expression subset supported by try-with-resources metadata.</summary>
    /// <param name="node">The resource initializer expression.</param>
    /// <returns>The resource initializer source text.</returns>
    private string ExpressionToString(ExpressionNode node)
    {
        // Limited inline visitor used only when generating try-with-resources source line.
        // Mirrors a subset of JavaAstRenderer behaviour.
        return node switch
        {
            CallExpressionNode call => $"{(call.IsNewExpression ? "new " : "")}{ExpressionToString(call.Target)}({string.Join(", ", call.Arguments.Select(ExpressionToString))})",
            MemberAccessExpressionNode m => $"{ExpressionToString(m.Object)}.{m.Member.Name}",
            IdentifierExpressionNode id => id.Identifier.Name,
            LiteralExpressionNode lit when lit.LiteralKind == LiteralKind.String => $"\"{lit.Value}\"",
            LiteralExpressionNode lit when lit.LiteralKind == LiteralKind.Null   => "null",
            LiteralExpressionNode lit => lit.Value?.ToString() ?? "null",
            _ => node.ToString() ?? string.Empty,
        };
    }
}
