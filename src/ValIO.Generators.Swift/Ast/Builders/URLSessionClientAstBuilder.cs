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
using ValIO.Generators.Swift.Ast.Nodes;

namespace ValIO.Generators.Swift.Ast.Builders;

/// <summary>
/// Builds a Swift <c>public final class</c> wrapping URLSession + async/await
/// for one <see cref="IrClient"/>.
/// </summary>
/// <param name="namingConverter">The naming rules used for Swift declarations.</param>
/// <param name="typeMapper">The mapper for Swift request and response types.</param>
public sealed class URLSessionClientAstBuilder(INamingConverter namingConverter, SwiftIrTypeMapper typeMapper)
{
    /// <summary>Enables per-operation observation of the existing URLSession and Codable calls.</summary>
    /// <value>True when the module also provides the transport diagnostic runtime.</value>
    public bool TransportDiagnostics { get; init; }

    /// <summary>Builds a complete Swift client file using the configured runtime options.</summary>
    /// <param name="client">The contract whose operations belong to this client.</param>
    /// <returns>The client declaration with its required imports.</returns>
    /// <exception cref="NotSupportedException">The operation declares a path encoding that cannot be represented.</exception>
    public SwiftFileNode BuildFile(IrClient client)
    {
        var className = ToClassName(client.Name);
        var importScan = new SwiftTypeImportScanner.Result { };
        importScan.StandardImports.Add("Foundation");
        importScan.StandardImports.Add("FoundationNetworking");

        var storedProps = new List<SwiftPropertyNode>
        {
            new SwiftPropertyNode(
                new IdentifierNode("session"),
                new SimpleTypeNode(new IdentifierNode("URLSession"), isPrimitive: true),
                accessModifier: "private",
                isConstant: true),
            new SwiftPropertyNode(
                new IdentifierNode("baseURL"),
                new SimpleTypeNode(new IdentifierNode("URL"), isPrimitive: true),
                accessModifier: "private",
                isConstant: true),
            new SwiftPropertyNode(
                new IdentifierNode("decoder"),
                new SimpleTypeNode(new IdentifierNode("JSONDecoder"), isPrimitive: true),
                accessModifier: "private",
                isConstant: true),
            new SwiftPropertyNode(
                new IdentifierNode("encoder"),
                new SimpleTypeNode(new IdentifierNode("JSONEncoder"), isPrimitive: true),
                accessModifier: "private",
                isConstant: true),
        };

        if (TransportDiagnostics)
        {
            storedProps.Add(new SwiftPropertyNode(new("onValioDiagnostic"),
                new NullableTypeNode(Type("ValioDiagnosticObserver")), accessModifier: "private"));
        }

        var members = new List<DeclarationNode>
        {
            BuildInitializer(),
        };

        foreach (var op in client.Operations)
        {
            members.Add(BuildOperationMethod(op, importScan));
        }

        var classNode = new SwiftClassDeclarationNode(
            new IdentifierNode(className),
            properties: storedProps,
            members: members,
            conformances: null,
            accessModifier: "public",
            isFinal: true,
            attributes: null,
            documentation: new CommentNode($"HTTP client for {client.Name}.", CommentKind.MultiLine));

        var imports = importScan.StandardImports
            .Select(name => new SwiftImportNode(name))
            .ToList();

        return new SwiftFileNode(declarations: [classNode], imports: imports);
    }

    /// <summary>Creates the client initializer with a default-disabled observer when enabled.</summary>
    /// <returns>The initializer assigning the client dependencies.</returns>
    private SwiftFunctionDeclarationNode BuildInitializer()
    {
        var parameters = new List<SwiftParameterNode>
        {
            new SwiftParameterNode(
                new IdentifierNode("session"),
                new SimpleTypeNode(new IdentifierNode("URLSession"), isPrimitive: true),
                defaultValue: new SwiftImplicitMemberNode(new("shared"))),
            new SwiftParameterNode(
                new IdentifierNode("baseURL"),
                new SimpleTypeNode(new IdentifierNode("URL"), isPrimitive: true)),
            new SwiftParameterNode(
                new IdentifierNode("decoder"),
                new SimpleTypeNode(new IdentifierNode("JSONDecoder"), isPrimitive: true),
                defaultValue: Call(Ref("JSONDecoder"))),
            new SwiftParameterNode(
                new IdentifierNode("encoder"),
                new SimpleTypeNode(new IdentifierNode("JSONEncoder"), isPrimitive: true),
                defaultValue: Call(Ref("JSONEncoder"))),
        };

        if (TransportDiagnostics)
            parameters.Add(new SwiftParameterNode(new("onValioDiagnostic"),
                new NullableTypeNode(Type("ValioDiagnosticObserver")), Nil()));

        var body = new BlockNode(parameters.Select(parameter =>
            (StatementNode)Assign(Member(Ref("self"), parameter.Name.Name), Ref(parameter.Name.Name))).ToArray());

        return new SwiftFunctionDeclarationNode(
            new IdentifierNode("init"),
            parameters,
            returnType: null,
            body: body,
            isAsync: false,
            isThrowing: false,
            accessModifier: "public",
            isStatic: false,
            attributes: null,
            documentation: null,
            isInitializer: true);
    }

    /// <summary>Builds a public async method and records imports required by its types.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="importScan">The imports collected for this client.</param>
    /// <returns>The Swift method declaration.</returns>
    private SwiftFunctionDeclarationNode BuildOperationMethod(
        IrOperation op,
        SwiftTypeImportScanner.Result importScan)
    {
        var methodName = SwiftReservedNames.Avoid(namingConverter.ToCamelCase(op.MethodName));
        var parameters = new List<SwiftParameterNode>();

        foreach (var p in op.PathParameters)
        {
            SwiftTypeImportScanner.Walk(p.Type, importScan);
            parameters.Add(new SwiftParameterNode(
                new IdentifierNode(SwiftReservedNames.Avoid(namingConverter.ToCamelCase(p.Name))),
                typeMapper.MapType(p.Type)));
        }

        if (op.RequestBody is { } request)
        {
            parameters.Add(WireParameter("body", request.Type, request.IsRequired, importScan));
        }

        foreach (var p in op.QueryParameters)
            parameters.Add(WireParameter(ParameterName(p), p.Type, p.IsRequired, importScan));

        var headers = new Dictionary<IrParameter, string>();
        if (op.HeaderParameters.Count > 0)
        {
            var used = parameters.Select(parameter => parameter.Name.Name).ToHashSet(StringComparer.Ordinal);
            used.UnionWith(["request", "url", "components", "queryItems", "session", "baseURL", "encoder", "decoder"]);
            foreach (var header in op.HeaderParameters)
            {
                var name = ParameterName(header);
                if (!used.Add(name))
                {
                    var stem = "header" + namingConverter.ToPascalCase(header.Name);
                    name = stem;
                    for (var suffix = 2; !used.Add(name); suffix++)
                        name = stem + suffix;
                }
                headers.Add(header, name);
                parameters.Add(WireParameter(name, header.Type, header.IsRequired, importScan));
            }
        }

        var successes = op.Responses.Where(r => r.StatusCode.StartsWith('2')).ToArray();
        var success = successes.FirstOrDefault(HasPayload);
        TypeNode? payloadType = null;
        if (success?.Type is { } type)
        {
            SwiftTypeImportScanner.Walk(type, importScan);
            payloadType = typeMapper.MapType(type);
        }

        var emptyStatus = success is null ? null : EmptyStatusCondition(successes);
        var returnType = emptyStatus is not null && payloadType is not null and not NullableTypeNode
            ? new NullableTypeNode(payloadType) : payloadType;
        var body = BuildMethodBody(op, methodName, headers, success, payloadType, emptyStatus);

        return new SwiftFunctionDeclarationNode(
            new IdentifierNode(methodName),
            parameters,
            returnType,
            body,
            isAsync: true,
            isThrowing: true,
            accessModifier: "public",
            isStatic: false,
            attributes: null,
            documentation: BuildOperationDocstring(op),
            isInitializer: false);
    }

    /// <summary>Maps a wire input, giving omittable arguments a nil default.</summary>
    /// <param name="name">The allocated Swift parameter name.</param>
    /// <param name="type">The declared wire type.</param>
    /// <param name="required">Whether the argument must be supplied.</param>
    /// <param name="imports">The imports collected for this client.</param>
    /// <returns>A parameter with the declared nullability and presence.</returns>
    private SwiftParameterNode WireParameter(string name, IrType type, bool required, SwiftTypeImportScanner.Result imports)
    {
        SwiftTypeImportScanner.Walk(type, imports);
        var mapped = typeMapper.MapType(type);
        if (!required && mapped is not NullableTypeNode)
            mapped = new NullableTypeNode(mapped);
        return new SwiftParameterNode(new(name), mapped, required ? null : Nil());
    }

    /// <summary>Identifies typed responses that can carry a payload under HTTP semantics.</summary>
    /// <param name="response">One successful response declaration.</param>
    /// <returns>True when a decoder or raw data return is needed.</returns>
    private static bool HasPayload(IrResponse response) =>
        response.StatusCode is not ("204" or "205") &&
        response.Type is not (null or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void });

    /// <summary>Chooses bodyless successes by status without making the JSON schema nullable.</summary>
    /// <param name="successes">The successful response declarations, including the optional 2XX range.</param>
    /// <returns>A test for absent bodies, or null when every success declares a payload.</returns>
    private static ExpressionNode? EmptyStatusCondition(IEnumerable<IrResponse> successes)
    {
        var range = successes.FirstOrDefault(r => r.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        var emptyRange = range is not null && !HasPayload(range);
        var statuses = successes.Where(r => HasPayload(r) == emptyRange && int.TryParse(r.StatusCode, out _))
            .Select(r => int.Parse(r.StatusCode, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
        if (range is not null && !emptyRange)
            statuses.UnionWith([204, 205]);
        if (statuses.Count == 0)
            return null;
        var status = Member(Ref("httpResponse"), "statusCode");
        var codes = statuses.Order().Select(code => (ExpressionNode)new LiteralExpressionNode(code, LiteralKind.Number)).ToArray();
        if (codes.Length == 1)
            return new BinaryExpressionNode(status, emptyRange ? BinaryOperator.NotEqual : BinaryOperator.Equal, codes[0]);
        var match = Call(Member(new SwiftArrayExpressionNode(codes), "contains"), status);
        return emptyRange ? new UnaryExpressionNode(UnaryOperator.LogicalNot, match) : match;
    }

    /// <summary>Builds the operation documentation using a method and route fallback.</summary>
    /// <param name="op">The source operation.</param>
    /// <returns>The documentation attached to the generated Swift method.</returns>
    private static CommentNode? BuildOperationDocstring(IrOperation op)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(op.Summary)) sb.Append(op.Summary!.Trim());
        if (!string.IsNullOrWhiteSpace(op.Description))
        {
            if (sb.Length > 0) sb.AppendLine().AppendLine();
            sb.Append(op.Description!.Trim());
        }
        if (sb.Length == 0) sb.Append(op.HttpMethod).Append(' ').Append(op.Path);
        return new CommentNode(sb.ToString(), CommentKind.MultiLine);
    }

    /// <summary>Builds URL construction, request execution and typed response decoding.</summary>
    /// <param name="op">The operation and its ordered wire parameters.</param>
    /// <param name="methodName">The emitted method name used in diagnostics.</param>
    /// <param name="headers">The declared headers and their collision-free Swift names.</param>
    /// <param name="success">The response that supplies the projected payload type.</param>
    /// <param name="payloadType">The mapped payload type, independent of bodyless statuses.</param>
    /// <param name="emptyStatus">The condition identifying bodyless alternatives.</param>
    /// <returns>The operation's executable Swift block.</returns>
    /// <exception cref="NotSupportedException">The route contains an undeclared placeholder or an unsupported path parameter shape or style.</exception>
    private BlockNode BuildMethodBody(IrOperation op, string methodName, IReadOnlyDictionary<IrParameter, string> headers,
        IrResponse? success, TypeNode? payloadType, ExpressionNode? emptyStatus)
    {
        var statements = new List<StatementNode>();
        foreach (var parameter in op.PathParameters)
            AddLengthChecks(statements, parameter, $"{methodName}.path", isOptional: false);
        foreach (var parameter in op.QueryParameters)
            AddLengthChecks(statements, parameter, $"{methodName}.query", isOptional: !parameter.IsRequired);
        foreach (var (header, name) in headers)
            AddLengthChecks(statements, header, $"{methodName}.headers", !header.IsRequired, name);

        if (TransportDiagnostics)
            statements.Add(Observe("serializing"));

        var pathArguments = new Dictionary<ExpressionNode, IrParameter>(ReferenceEqualityComparer.Instance);
        var route = OpenApiPathExpressionBuilder.Build(op, parameter =>
        {
            var value = Ref(ParameterName(parameter));
            pathArguments.Add(value, parameter);
            return value;
        });
        var path = route.Parts.ToList();
        if (path.OfType<LiteralExpressionNode>().Any(part => part.Value is string text && (text.Contains('{') || text.Contains('}'))))
            throw new NotSupportedException("Swift path templates require a declaration for each placeholder.");
        if (path.Count > 0 && path[0] is LiteralExpressionNode { Value: string leading })
            path[0] = Text(leading.TrimStart('/'));

        var substitutions = pathArguments.Count > 0;
        ExpressionNode url = substitutions ? Ref("baseURL") :
            Call(Member(Ref("baseURL"), "appendingPathComponent"), new InterpolatedStringExpressionNode(path));
        var createUrl = Call(Ref("URLComponents"), Argument("url", url),
            Argument("resolvingAgainstBaseURL", new LiteralExpressionNode(false, LiteralKind.Boolean)));
        var components = Ref(op.PathParameters.Concat(op.QueryParameters).Any(p => ParameterName(p) == "components")
            ? "_urlComponents" : "components");
        statements.Add(Bind(components.Identifier.Name, createUrl, mutable: substitutions || op.QueryParameters.Count > 0));
        if (substitutions)
            AddEncodedPath(statements, path, pathArguments, methodName, components);
        if (op.QueryParameters.Count > 0)
        {
            var queryItems = Ref("queryItems");
            statements.Add(Bind("queryItems", new SwiftArrayExpressionNode([]), mutable: true, type: new ArrayTypeNode(Type("URLQueryItem"))));
            foreach (var parameter in op.QueryParameters)
            {
                var name = ParameterName(parameter);
                var value = Ref(name);
                var item = Call(Ref("URLQueryItem"), Argument("name", Text(parameter.OriginalName)),
                    Argument("value", new InterpolatedStringExpressionNode([value])));
                var add = new ExpressionStatementNode(Call(Member(queryItems, "append"), item));
                statements.Add(parameter.IsRequired && parameter.Type is not IrNullableType ? add :
                    new IfStatementNode(new SwiftOptionalBindingNode(new(name), value), new BlockNode([add])));
            }

            var whenNotEmpty = new ConditionalExpressionNode(Member(queryItems, "isEmpty"), Nil(), queryItems);
            statements.Add(Assign(Member(components, "queryItems", optional: true), whenNotEmpty));
        }

        var urlBinding = new SwiftOptionalBindingNode(new("url"), Member(components, "url", optional: true));
        statements.Add(new SwiftGuardNode([urlBinding], UrlError("badURL", $"{methodName}.request could not construct a URL")));
        var request = Ref("request");
        statements.Add(Bind("request", Call(Ref("URLRequest"), Argument("url", Ref("url"))), mutable: true));
        statements.Add(Assign(Member(request, "httpMethod"), Text(op.HttpMethod.ToUpperInvariant())));

        foreach (var (header, name) in headers)
        {
            var value = Ref(name);
            var set = new ExpressionStatementNode(Call(Member(request, "setValue"),
                new InterpolatedStringExpressionNode([value]), Argument("forHTTPHeaderField", Text(header.OriginalName))));
            statements.Add(header.IsRequired && header.Type is not IrNullableType ? set :
                new IfStatementNode(new SwiftOptionalBindingNode(new(name), value), new BlockNode([set])));
        }

        if (op.RequestBody is { } body)
        {
            var contentType = body.ContentType ?? "application/json";
            var header = Call(Member(request, "setValue"), Text(contentType), Argument("forHTTPHeaderField", Text("Content-Type")));
            var encoded = EncodeBody(body);
            var setBody = new BlockNode([new ExpressionStatementNode(header), Assign(Member(request, "httpBody"), encoded)]);
            if (body.IsRequired)
                statements.AddRange(setBody.Statements);
            else
                statements.Add(new IfStatementNode(new SwiftOptionalBindingNode(new("body"), Ref("body")), setBody));
        }

        if (TransportDiagnostics)
            statements.Add(Observe("sending", request, Argument("session", Ref("session"))));

        var send = Call(Member(Ref("session"), "data"), Argument("for", request));
        var receive = new SwiftTryExpressionNode(new AwaitExpressionNode(send));
        statements.Add(new SwiftBindingNode([new("data"), new("response")], receive, false, null));
        if (TransportDiagnostics)
            statements.Add(Observe("receiving"));

        var cast = new CastExpressionNode(Type("HTTPURLResponse"), Ref("response"), useAsOperator: true);
        var httpResponse = new SwiftOptionalBindingNode(new("httpResponse"), cast);
        var status = Member(Ref("httpResponse"), "statusCode");
        var minimum = new BinaryExpressionNode(status, BinaryOperator.GreaterThanOrEqual, new LiteralExpressionNode(200, LiteralKind.Number));
        var maximum = new BinaryExpressionNode(status, BinaryOperator.LessThan, new LiteralExpressionNode(300, LiteralKind.Number));
        statements.Add(new SwiftGuardNode([httpResponse],
            UrlError("badServerResponse", $"{methodName}.response expected an HTTP response")));
        var binary = success?.Type is { } payload && IsData(payload) && !IsJsonResponse(success);
        var text = success?.Type is { } valueType && success.ContentTypes.Count > 0 &&
            IsPlainText(valueType, success.ContentTypes[0]);
        if (TransportDiagnostics)
            statements.Add(Observe("received", Ref("httpResponse"),
                Argument("jsonBody", payloadType is null || binary || text ? Nil() : Ref("data"))));

        statements.Add(new SwiftGuardNode([minimum],
            UrlError("badServerResponse", $"{methodName}.response.status expected a final status of at least 200")));
        statements.Add(new SwiftGuardNode([maximum],
            UrlError("badServerResponse", $"{methodName}.response.status expected a success status below 300")));

        var data = Ref("data");
        if (emptyStatus is not null)
            statements.Add(new IfStatementNode(emptyStatus, new BlockNode([new ReturnStatementNode(Nil())])));

        if (payloadType is null)
        {
            statements.Add(Assign(Ref("_"), data));
        }
        else if (binary)
        {
            statements.Add(new ReturnStatementNode(data));
        }
        else if (text)
        {
            if (TransportDiagnostics)
                statements.Add(Observe("processing"));
            var decodeText = Call(Ref("String"), Argument("data", data),
                Argument("encoding", new SwiftImplicitMemberNode(new("utf8"))));
            statements.Add(new SwiftGuardNode([new SwiftOptionalBindingNode(new("_text"), decodeText)],
                UrlError("cannotDecodeContentData", $"{methodName}.response.body expected UTF-8 text")));
            statements.Add(new ReturnStatementNode(Ref("_text")));
        }
        else
        {
            if (TransportDiagnostics)
                statements.Add(Observe("decoding"));

            var context = Call(Member(Ref("DecodingError"), "Context"), Argument("codingPath", new SwiftArrayExpressionNode([])),
                Argument("debugDescription", Text($"{methodName}.response.body expected non-empty JSON")));
            var failure = new ThrowStatementNode(Call(Member(Ref("DecodingError"), "dataCorrupted"), context));
            statements.Add(new SwiftGuardNode([new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(data, "isEmpty"))],
                new BlockNode([failure])));
            var decode = Call(Member(Ref("decoder"), "decode"), new SwiftMetatypeExpressionNode(payloadType), Argument("from", data));
            statements.Add(new ReturnStatementNode(new SwiftTryExpressionNode(decode)));
        }

        var block = new BlockNode(statements);
        if (!TransportDiagnostics)
            return block;

        var pathEnd = op.Path.AsSpan().IndexOfAny('?', '#');
        var call = Bind("_valioCall", Call(Ref("ValioURLSessionCall"),
            Argument("operationId", Text(op.OriginalMethodName)),
            Argument("method", Text(op.HttpMethod.ToUpperInvariant())),
            Argument("path", Text(pathEnd < 0 ? op.Path : op.Path[..pathEnd])),
            Argument("observer", Member(Ref("self"), "onValioDiagnostic"))), mutable: false);
        var observeFailure = new CatchClauseNode(new BlockNode([
            Observe("failed", Ref("error")),
            new ThrowStatementNode(Ref("error")),
        ]), exceptionVariable: new("error"));
        return new BlockNode([call, new TryCatchStatementNode(block, [observeFailure])]);
    }

    /// <summary>Encodes each path argument exactly once while preserving route separators and the base URL prefix.</summary>
    /// <param name="statements">The operation body after creating URLComponents.</param>
    /// <param name="path">The route's literal text and parameter references.</param>
    /// <param name="arguments">The original wire declarations for the substitutions.</param>
    /// <param name="methodName">The emitted method name used in failure messages.</param>
    /// <param name="components">The URL components binding allocated independently from the path arguments.</param>
    /// <exception cref="NotSupportedException">The path style or collection element cannot be represented.</exception>
    private static void AddEncodedPath(List<StatementNode> statements, IReadOnlyList<ExpressionNode> path,
        Dictionary<ExpressionNode, IrParameter> arguments, string methodName, IdentifierExpressionNode components)
    {
        var target = Member(components, "percentEncodedPath", optional: true);
        var bindings = new List<ExpressionNode> { new SwiftOptionalBindingNode(new("_basePath"), target) };
        var encoded = new List<ExpressionNode> { Ref("_pathPrefix") };
        var unreserved = Call(Ref("CharacterSet"),
            Argument("charactersIn", Text("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")));
        foreach (var part in path)
        {
            if (part is LiteralExpressionNode { Value: string literal } &&
                literal.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~'))
            {
                encoded.Add(part);
                continue;
            }

            arguments.TryGetValue(part, out var parameter);
            var prefix = parameter?.Style switch
            {
                null or IrParameterStyle.Simple => "",
                IrParameterStyle.Label => ".",
                IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
                _ => throw new NotSupportedException("Swift path parameters require simple, label or matrix style."),
            };
            if (prefix.Length > 0)
                encoded.Add(Text(prefix));
            if (parameter != null && IrTypeQueries.UnwrapNullableOptional(parameter.Type) is IrArrayType array)
            {
                if (!parameter.IsRequired || parameter.Type is not IrArrayType ||
                    array.ElementType is not IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Uuid
                    or IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number or IrPrimitiveKind.Boolean })
                    throw new NotSupportedException($"Swift path array '{parameter.OriginalName}' must be required and contain non-null strings, UUIDs, numbers or booleans.");
                var name = "_pathItems" + encoded.Count;
                statements.Add(Bind(name, new SwiftArrayExpressionNode([]), mutable: true, type: new ArrayTypeNode(Type("String"))));
                var item = new InterpolatedStringExpressionNode([Ref("_item")]);
                var delimiter = parameter.Explode == true && prefix.Length > 0 ? prefix : ",";
                var itemCharacters = delimiter == "." ? Call(Ref("CharacterSet"),
                    Argument("charactersIn", Text("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_~"))) : unreserved;
                var encode = Call(Member(item, "addingPercentEncoding"), Argument("withAllowedCharacters", itemCharacters));
                statements.Add(new ForEachStatementNode(new("_item"), part, new BlockNode([
                    new SwiftGuardNode([new SwiftOptionalBindingNode(new("_encoded"), encode)],
                        UrlError("badURL", $"{methodName}.request could not encode a path item")),
                    new ExpressionStatementNode(Call(Member(Ref(name), "append"), Ref("_encoded"))),
                ])));
                encoded.Add(Call(Member(Ref(name), "joined"), Argument("separator", Text(delimiter))));
                continue;
            }

            var binding = "_path" + bindings.Count;
            ExpressionNode allowed = part is LiteralExpressionNode ? new SwiftImplicitMemberNode(new("urlPathAllowed")) : unreserved;
            var value = new InterpolatedStringExpressionNode([part]);
            var escape = Call(Member(value, "addingPercentEncoding"), Argument("withAllowedCharacters", allowed));
            bindings.Add(new SwiftOptionalBindingNode(new(binding), escape));
            encoded.Add(Ref(binding));
        }

        statements.Add(new SwiftGuardNode(bindings, UrlError("badURL", $"{methodName}.request could not encode the path")));
        var basePath = Ref("_basePath");
        var separator = Text("/");
        statements.Add(Bind("_pathPrefix", new ConditionalExpressionNode(Call(Member(basePath, "hasSuffix"), separator),
            basePath, new BinaryExpressionNode(basePath, BinaryOperator.Add, separator)), mutable: false));
        statements.Add(Assign(target, new InterpolatedStringExpressionNode(encoded)));
    }

    /// <summary>Preserves JSONDecoder's data decoding strategy for JSON byte strings and nullable data.</summary>
    /// <param name="response">The selected response representation.</param>
    /// <returns>True when the primary media type is JSON or uses a structured JSON suffix.</returns>
    private static bool IsJsonResponse(IrResponse response)
    {
        var media = response.ContentTypes.Count > 0 ? response.ContentTypes[0] :
            response.MediaTypes.Count > 0 ? response.MediaTypes[0].Name : null;
        var token = media?.Split(';', 2)[0].Trim();
        return string.Equals(token, "application/json", StringComparison.OrdinalIgnoreCase) ||
            token?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>Recognizes scalar data values, including optional and nullable binary declarations.</summary>
    /// <param name="type">The body type.</param>
    /// <returns>True if the generated value is Swift Data.</returns>
    private static bool IsData(IrType type) => IrTypeQueries.UnwrapNullableOptional(type) is IrPrimitiveType
    {
        PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File,
    };

    /// <summary>Distinguishes unquoted UTF-8 text from a JSON string literal.</summary>
    /// <param name="type">The body type.</param>
    /// <param name="media">The declared media type with optional parameters.</param>
    /// <returns>True for a plain text string representation.</returns>
    private static bool IsPlainText(IrType type, string? media) =>
        media?.Split(';', 2)[0].Trim().Equals("text/plain", StringComparison.OrdinalIgnoreCase) == true &&
        IrTypeQueries.UnwrapNullableOptional(type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String };

    /// <summary>Passes raw bytes through and reserves JSON encoding for structured values.</summary>
    /// <param name="body">The selected request representation.</param>
    /// <returns>The Swift expression producing URLRequest body data.</returns>
    private static ExpressionNode EncodeBody(IrRequestBody body)
    {
        var value = Ref("body");
        if (!body.IsJson && IsData(body.Type))
            return value;
        if (IsPlainText(body.Type, body.ContentType))
            return Call(Member(value, "data", optional: body.IsRequired && body.Type is IrNullableType),
                Argument("using", new SwiftImplicitMemberNode(new("utf8"))));
        return new SwiftTryExpressionNode(Call(Member(Ref("encoder"), "encode"), value));
    }

    /// <summary>Invokes a diagnostic hook on the operation-local observer state.</summary>
    /// <param name="name">The hook for the current transport boundary.</param>
    /// <param name="arguments">The native values available at this boundary.</param>
    /// <returns>A call statement that leaves the native workflow intact.</returns>
    private static ExpressionStatementNode Observe(string name, params ExpressionNode[] arguments) =>
        new(Call(Member(Ref("_valioCall"), name), arguments));

    /// <summary>Checks each declared string length bound using Unicode code points.</summary>
    /// <param name="statements">The operation body before constructing its URL.</param>
    /// <param name="parameter">The constrained path, query, or header argument.</param>
    /// <param name="location">The method and parameter location.</param>
    /// <param name="isOptional">Whether omission of the argument is permitted.</param>
    /// <param name="allocatedName">The header name allocated to avoid collisions, if applicable.</param>
    private void AddLengthChecks(List<StatementNode> statements, IrParameter parameter, string location, bool isOptional,
        string? allocatedName = null)
    {
        if (parameter.Constraints is not { } constraints)
            return;
        var type = typeMapper.MapType(parameter.Type);
        var inner = type is NullableTypeNode nullable ? nullable.InnerType : type;
        if (inner is not SimpleTypeNode { Name.Name: "String" })
            return;

        var name = allocatedName ?? ParameterName(parameter);
        var length = Member(Member(Ref(name), "unicodeScalars"), "count");
        var path = $"{location}.{parameter.OriginalName}";
        var checks = new List<StatementNode>();
        if (constraints.MinLength is > 0 and var minimum)
            checks.Add(new SwiftGuardNode([new BinaryExpressionNode(length, BinaryOperator.GreaterThanOrEqual,
                new LiteralExpressionNode(minimum, LiteralKind.Number))],
                UrlError("badURL", $"{path} requires at least {minimum} characters")));
        if (constraints.MaxLength is { } maximum)
            checks.Add(new SwiftGuardNode([new BinaryExpressionNode(length, BinaryOperator.LessThanOrEqual,
                new LiteralExpressionNode(maximum, LiteralKind.Number))],
                UrlError("badURL", $"{path} allows at most {maximum} characters")));

        if (checks.Count == 0)
            return;
        if (isOptional || type is NullableTypeNode)
            statements.Add(new IfStatementNode(new SwiftOptionalBindingNode(new(name), Ref(name)), new BlockNode(checks)));
        else
            statements.AddRange(checks);
    }

    /// <summary>Creates an exit block for an invalid transport outcome.</summary>
    /// <param name="code">The URLError case to throw.</param>
    /// <param name="message">A diagnostic without runtime values or the URL.</param>
    /// <returns>A block containing one throw statement.</returns>
    private static BlockNode UrlError(string code, string message)
    {
        var info = new SwiftDictionaryExpressionNode([(Ref("NSLocalizedDescriptionKey"), Text(message))]);
        var error = Call(Ref("URLError"), new SwiftImplicitMemberNode(new(code)), Argument("userInfo", info));
        return new BlockNode([new ThrowStatementNode(error)]);
    }

    /// <summary>Gets the emitted identifier shared by a parameter and its references.</summary>
    /// <param name="parameter">The source parameter.</param>
    /// <returns>The Swift identifier.</returns>
    private string ParameterName(IrParameter parameter) => SwiftReservedNames.Avoid(namingConverter.ToCamelCase(parameter.Name));

    /// <summary>Creates a local binding with the requested mutability.</summary>
    /// <param name="name">The name of the declared symbol.</param>
    /// <param name="value">The initial value.</param>
    /// <param name="mutable">Whether the value is changed later in the method.</param>
    /// <param name="type">The explicit type when inference is insufficient.</param>
    /// <returns>The local declaration.</returns>
    private static SwiftBindingNode Bind(string name, ExpressionNode value, bool mutable, TypeNode? type = null) =>
        new([new(name)], value, mutable, type);

    /// <summary>Creates an assignment statement.</summary>
    /// <param name="target">The writable value.</param>
    /// <param name="value">The assigned value.</param>
    /// <returns>The assignment statement.</returns>
    private static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new(new BinaryExpressionNode(target, BinaryOperator.Assign, value));

    /// <summary>Attaches a Swift argument label to a call operand.</summary>
    /// <param name="label">The caller-facing parameter name.</param>
    /// <param name="value">The argument expression.</param>
    /// <returns>The labeled argument.</returns>
    private static BinaryExpressionNode Argument(string label, ExpressionNode value) =>
        new(Ref(label), BinaryOperator.Assign, value, isNamedArgument: true);

    /// <summary>References a Swift identifier.</summary>
    /// <param name="name">The symbol name.</param>
    /// <returns>The reference expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Selects a member of a Swift expression.</summary>
    /// <param name="receiver">The receiver.</param>
    /// <param name="name">The selected member.</param>
    /// <param name="optional">Whether the receiver uses optional chaining.</param>
    /// <returns>The member access expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode receiver, string name, bool optional = false) =>
        new(receiver, new(name), useOptionalChaining: optional);

    /// <summary>Invokes a Swift function or constructor.</summary>
    /// <param name="target">The callable expression.</param>
    /// <param name="arguments">The arguments in source order.</param>
    /// <returns>The call expression.</returns>
    private static CallExpressionNode Call(ExpressionNode target, params ExpressionNode[] arguments) => new(target, arguments);

    /// <summary>Captures source text so it will be escaped by the renderer.</summary>
    /// <param name="value">The input text.</param>
    /// <returns>The literal expression.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Represents a Swift nil literal.</summary>
    /// <returns>The nil literal expression.</returns>
    private static LiteralExpressionNode Nil() => new(null, LiteralKind.Null);

    /// <summary>References a named Swift type.</summary>
    /// <param name="name">The type's identifier.</param>
    /// <returns>The type reference.</returns>
    private static SimpleTypeNode Type(string name) => new(new(name));

    /// <summary>Converts a client name into its public Swift API class name.</summary>
    /// <param name="clientName">The client name from the contract.</param>
    /// <returns>The PascalCase name with an API suffix.</returns>
    private string ToClassName(string clientName)
    {
        var pascal = namingConverter.ToPascalCase(clientName);
        return pascal.EndsWith("Api", StringComparison.Ordinal) ? pascal : pascal + "Api";
    }
}
