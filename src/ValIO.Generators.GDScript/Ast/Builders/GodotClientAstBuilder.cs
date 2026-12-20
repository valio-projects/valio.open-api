using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Ast.Nodes;
using ValIO.Generators.GDScript.Options;
using static ValIO.Generators.GDScript.Ast.Builders.GodotRequestBodyAstBuilder;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Projects OpenAPI operations onto a single client with an injected Godot transport.</summary>
/// <param name="naming">The naming rules used by the generated models.</param>
/// <param name="typeMapper">The shared GDScript type mapper.</param>
/// <param name="context">The document indexes, output switches and generation diagnostics.</param>
/// <param name="document">The composition-aware declaration and operation index.</param>
internal sealed class GodotClientAstBuilder(
    INamingConverter naming,
    GDScriptIrTypeMapper typeMapper,
    GenerationContext context,
    IrDocumentContext document)
{
    /// <summary>Collects the model scripts actually used by the generated methods.</summary>
    private readonly Dictionary<string, GDScriptConstantNode> _imports = new(StringComparer.Ordinal);

    /// <summary>Builds one client and the requested per-operation contract resources.</summary>
    /// <param name="options">The configured transport and contract generation switch.</param>
    /// <param name="ct">Cancellation checked before each operation.</param>
    /// <returns>Script ASTs keyed by their paths relative to the generated API root.</returns>
    /// <exception cref="OperationCanceledException">Generation was cancelled.</exception>
    public Dictionary<string, GDScriptFileNode> BuildFiles(GDScriptGenerationOptions options, CancellationToken ct)
    {
        var files = new Dictionary<string, GDScriptFileNode>(StringComparer.Ordinal);
        var json = new GDScriptJsonAstBuilder(document, model => Id(Import(model)));
        var bodies = new GodotRequestBodyAstBuilder(document, typeMapper, context.Configuration.GenerateModels,
            json, model => Id(Import(model)));
        var methods = new List<MethodDeclarationNode>();
        var names = new HashSet<string>(StringComparer.Ordinal) { GodotClientValidationAstBuilder.SignalName };
        var contracts = new List<(string Name, IrOperation Operation, IReadOnlyList<GodotArgument> Arguments)>();
        var needsRequestError = false;
        var needsResponseError = false;
        foreach (var operation in document.Document.Clients.SelectMany(client => client.Operations))
        {
            ct.ThrowIfCancellationRequested();
            if (UnsupportedFeature(operation) is { } feature)
            {
                context.Warnings.Add($"Godot skipped {operation.HttpMethod} {operation.Path} ({operation.MethodName}): unsupported {feature}.");
                continue;
            }

            var name = GDScriptNames.Unique(GDScriptNames.Identifier(naming, operation.MethodName), names);
            var arguments = GodotArgument.Bind(operation, naming, document);
            var (method, checksRequest, checksResponse) = BuildMethod(name, operation, arguments, json, bodies);
            methods.Add(method);
            needsRequestError |= options.GenerateContracts || checksRequest;
            needsResponseError |= checksResponse;
            if (options.GenerateContracts)
                contracts.Add((name, operation, arguments));
        }

        // Reserve all original methods and type aliases before allocating the new overloads.
        var aliases = new HashSet<string>(_imports.Keys, StringComparer.Ordinal);
        var requests = new GodotRequestAstBuilder(naming, typeMapper, context, document);
        var responses = new GodotResponseAstBuilder(naming, typeMapper, context, document);
        foreach (var (name, operation, arguments) in contracts)
        {
            ct.ThrowIfCancellationRequested();
            var folder = $"operations/{name}/";
            var prefix = naming.SanitizeIdentifier(naming.ToPascalCase(name));
            var request = GDScriptNames.Unique(prefix + "Request", aliases);
            var response = GDScriptNames.Unique(prefix + "Response", aliases);
            _imports.Add(request, Preload(request, folder + "request.gd"));
            _imports.Add(response, Preload(response, folder + "response.gd"));
            foreach (var (file, node) in requests.BuildFiles(operation, arguments))
                files.Add(folder + file, node);
            files.Add(folder + "response.gd", responses.BuildFile(operation, options.TransportPath));

            var wrapper = GDScriptNames.Unique(name + "_request", names);
            methods.Add(GodotRequestAstBuilder.BuildMethod(name, wrapper, request, response, operation, arguments));
        }

        if (needsRequestError)
            methods.Add(GodotClientValidationAstBuilder.InvalidRequest());
        if (needsResponseError)
            methods.Add(GodotClientValidationAstBuilder.InvalidResponse());
        methods.Add(GodotClientValidationAstBuilder.Reporter());

        files.Add("api_client.gd", new GDScriptFileNode([
            Preload("Transport", options.TransportPath),
            new GDScriptConstantNode(new("Validation"), Member(Id("Transport"), "Validation")),
            .. _imports.Values,
            GodotClientValidationAstBuilder.Signal(),
            new PropertyDeclarationNode(new("_transport"), TypeOf("Transport")),
            new MethodDeclarationNode(new("_init"), TypeOf("void"),
                [new ParameterDeclarationNode(new("transport"), TypeOf("Transport"))],
                new BlockNode([Assign(Id("_transport"), Id("transport"))]),
                documentation: new CommentNode("Uses a transport managed by the caller's scene tree.")),
            .. methods
        ], documentation: GodotOperationDocumentation.Client(document.Document.Metadata)));
        return files;
    }

    /// <summary>Builds the direct method used by both positional callers and the typed request wrapper.</summary>
    /// <param name="name">The unique method name within this script.</param>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="arguments">Bound arguments in their public positional order.</param>
    /// <param name="json">Shared conversion logic for models and their containers.</param>
    /// <param name="bodies">The outgoing payload preparation and validation rules.</param>
    /// <returns>The typed coroutine and the validation helpers it requires.</returns>
    private (MethodDeclarationNode Method, bool ChecksRequest, bool ChecksResponse) BuildMethod(string name,
        IrOperation operation, IReadOnlyList<GodotArgument> arguments, GDScriptJsonAstBuilder json,
        GodotRequestBodyAstBuilder bodies)
    {
        var parameters = new List<ParameterDeclarationNode>();
        foreach (var argument in arguments)
        {
            var type = argument.Parameter is null && IsBinary(operation.RequestBody!)
                ? TypeOf(RequiresValue(operation.RequestBody!) ? "PackedByteArray" : "Variant")
                : ArgumentType(argument.Type, argument.Required);
            parameters.Add(new ParameterDeclarationNode(new(argument.Name), type, argument.Required,
                defaultValue: argument.Required ? null : argument.DefaultValue ?? Null()));
        }

        var statements = new List<StatementNode>();
        GDScriptParameterAstBuilder.Validate(arguments, json, statements);
        var body = bodies.Build(operation.RequestBody, statements);
        var requestChecks = statements.Count > 0;
        if (requestChecks)
            statements.Insert(0, GodotRequestAstBuilder.NewValidation());
        statements.Insert(0, GodotClientValidationAstBuilder.Operation(operation));
        var paths = arguments.Where(argument => argument.Group == "path")
            .ToDictionary<GodotArgument, IrParameter, string>(argument => argument.Parameter!, argument => argument.Name, ReferenceEqualityComparer.Instance);
        var pathExpression = OpenApiPathExpressionBuilder.Build(operation,
            parameter => Invoke(Id("Transport"), "encode_path_segment", Id(paths[parameter])));
        var query = WireValues(arguments, "query");
        var headers = BuildHeaders(operation, arguments, statements);
        var method = Member(Id("HTTPClient"), "METHOD_" + operation.HttpMethod.ToUpperInvariant());
        var send = new AwaitExpressionNode(Invoke(Id("_transport"), "request", method, pathExpression,
            new GDScriptDictionaryExpressionNode(query), headers, body));
        var conversions = BuildResponseConversions(operation, json, requestChecks);
        if (conversions.Count == 0)
        {
            statements.Add(GodotClientValidationAstBuilder.Report(send));
        }
        else
        {
            statements.Add(new VariableDeclarationStatementNode(new("response"), TypeOf("Transport.Response"), send));
            statements.AddRange(conversions);
            statements.Add(new ReturnStatementNode(Id("response")));
        }

        var declaration = new MethodDeclarationNode(new(name), TypeOf("Transport.Response"), parameters, new BlockNode(statements),
            isAsync: true, documentation: GodotOperationDocumentation.Method(operation, arguments, grouped: false));
        return (declaration, requestChecks, conversions.Count > 0);
    }

    /// <summary>Keeps nullable object references typed and uses Variant for omittable value types.</summary>
    /// <param name="type">The declared parameter or body schema.</param>
    /// <param name="required">Whether the argument must be supplied.</param>
    /// <returns>A hint compatible with both the wire value and its default.</returns>
    private TypeNode ArgumentType(IrType type, bool required)
    {
        if (IrTypeQueries.UnwrapNullableOptional(type) is IrModelReference reference &&
            document.ModelsByName.TryGetValue(reference.ModelName, out var model) &&
            model.ScalarType is null && context.Configuration.GenerateModels)
        {
            return TypeOf(Import(model));
        }

        if (!required || type is IrNullableType or IrOptionalType)
            return TypeOf("Variant");
        if (type is IrModelReference named)
        {
            if (document.EnumsByName.TryGetValue(named.ModelName, out var enumeration))
                return TypeOf(enumeration.BaseType == IrEnumBaseType.Integer ? "int" : "String");
            if (document.ModelsByName.TryGetValue(named.ModelName, out var schema))
                return schema.ScalarType is null ? TypeOf("Dictionary") : typeMapper.MapType(schema.ScalarType);
        }
        return typeMapper.MapType(type);
    }

    /// <summary>Attaches the representation header only when this call supplies a body.</summary>
    /// <param name="operation">The selected operation and its content type.</param>
    /// <param name="arguments">Bound header arguments.</param>
    /// <param name="statements">The statements before the transport call.</param>
    /// <returns>The wire header dictionary or a local initialized before the call.</returns>
    private static ExpressionNode BuildHeaders(IrOperation operation, IReadOnlyList<GodotArgument> arguments,
        List<StatementNode> statements)
    {
        var headers = WireValues(arguments, "headers");
        if (operation.RequestBody is not { } body || GDScriptFormAstBuilder.IsForm(body) ||
            operation.HeaderParameters.Any(p => p.OriginalName.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            return new GDScriptDictionaryExpressionNode(headers);

        var key = Str("Content-Type");
        var mime = Str(body.ContentType ?? (IsBinary(body) ? "application/octet-stream" : "application/json"));
        if (body.IsRequired)
        {
            headers.Add((key, mime));
            return new GDScriptDictionaryExpressionNode(headers);
        }

        var local = Id("_headers");
        statements.Add(new VariableDeclarationStatementNode(local.Identifier, TypeOf("Dictionary"),
            new GDScriptDictionaryExpressionNode(headers)));
        statements.Add(new IfStatementNode(BodyPresent(), new BlockNode([Assign(Index(local, key), mime)])));
        return local;
    }

    /// <summary>Checks exact statuses before applying a wildcard or default to remaining successes.</summary>
    /// <param name="operation">The operation declaring the status codes and representations.</param>
    /// <param name="json">The model conversion builder.</param>
    /// <param name="requestChecks">Whether the method already declared the request validation local.</param>
    /// <returns>Guarded in-place assignments, or no statements for an untouched transport response.</returns>
    private List<StatementNode> BuildResponseConversions(IrOperation operation, GDScriptJsonAstBuilder json, bool requestChecks)
    {
        var branches = GodotResponseSelection.Successes(operation)
            .Select(item => (item.Status, Checks: ResponseChecks(item.Response, json))).ToArray();
        if (branches.All(item => item.Checks.Count == 0))
            return [];

        var response = Id("response");
        var finish = new ReturnStatementNode(response);
        var validation = Member(response, "validation");
        var statements = new List<StatementNode>
        {
            new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(response, "ok")),
                new BlockNode([GodotClientValidationAstBuilder.Report(response)])),
            requestChecks ? Assign(Id("validation"), validation)
                : new VariableDeclarationStatementNode(new("validation"), TypeOf("Validation"), validation)
        };
        var fallback = branches.Any(item => item.Status is null && item.Checks.Count > 0);
        foreach (var (status, checks) in branches)
        {
            if (status is null)
                statements.AddRange(checks);
            else if (checks.Count > 0 || fallback)
                statements.Add(new IfStatementNode(new BinaryExpressionNode(Member(response, "status"), BinaryOperator.Equal,
                    Num(status.Value)), new BlockNode([.. checks, finish])));
        }
        return statements;
    }

    /// <summary>Validates one successful representation, preserving the original bytes and rejected payload.</summary>
    /// <param name="response">The matched response declaration.</param>
    /// <param name="json">Shared decoding and issue reporting for JSON values.</param>
    /// <returns>Independent shape guards and the conversion for this status.</returns>
    private List<StatementNode> ResponseChecks(IrResponse response, GDScriptJsonAstBuilder json)
    {
        var data = Member(Id("response"), "data");
        var path = Str("response.body");
        var invalid = new ReturnStatementNode(Call("_invalid_response", Id("_operation"), Id("response")));
        var media = GodotResponseSelection.MediaTypes(response);
        if (media.Count > 0 && !media.Any(GodotResponseSelection.IsJson))
        {
            return [
                new IfStatementNode(new BinaryExpressionNode(data, BinaryOperator.Equal, Null()),
                    new BlockNode([new ReturnStatementNode(Id("response"))])),
                new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Is(data, "PackedByteArray")),
                    new BlockNode([
                        Expr(Invoke(Id("validation"), "add", path, Str("TYPE_MISMATCH"), Str("PackedByteArray"))),
                        invalid
                    ]))
            ];
        }
        if (GodotResponseSelection.JsonType(response) is not { } type ||
            !context.Configuration.GenerateModels && typeMapper.GetImportTarget(type) is not null ||
            json.DecodeInPlace(type, data, [invalid], path) is not { } conversion)
            return [];

        var checks = new List<StatementNode>();
        if (media.Any(name => !GodotResponseSelection.IsJson(name)))
            checks.Add(new IfStatementNode(Is(data, "PackedByteArray"), new BlockNode([new ReturnStatementNode(Id("response"))])));
        checks.AddRange(conversion.Statements);
        return checks;
    }

    /// <summary>Preloads a model once under a local name distinct from Godot built-in types.</summary>
    /// <param name="model">The generated declaration.</param>
    /// <returns>The alias available to signatures and response decoders.</returns>
    private string Import(IrModel model)
    {
        var name = "Model" + naming.SanitizeIdentifier(model.Name);
        _imports.TryAdd(name, Preload(name, GDScriptNames.ModelPath(naming, model)));
        return name;
    }

    /// <summary>Uses the original HTTP names including punctuation and casing.</summary>
    /// <param name="arguments">The bound argument list.</param>
    /// <param name="group">The HTTP parameter location.</param>
    /// <returns>Entries whose null values are omitted by the transport.</returns>
    private static List<(ExpressionNode Key, ExpressionNode Value)> WireValues(IReadOnlyList<GodotArgument> arguments, string group)
    {
        var entries = new List<(ExpressionNode, ExpressionNode)>();
        foreach (var argument in arguments.Where(argument => argument.Group == group))
        {
            var parameter = argument.Parameter!;
            var value = Id(argument.Name);
            entries.Add((Str(parameter.OriginalName), group == "query" ? GDScriptParameterAstBuilder.QueryValue(parameter, value) : value));
        }
        return entries;
    }

    /// <summary>Prevents emitting operations that would silently use the wrong wire format.</summary>
    /// <param name="operation">The HTTP operation under consideration.</param>
    /// <returns>The unsupported feature, or null when the operation can be emitted.</returns>
    private string? UnsupportedFeature(IrOperation operation)
    {
        if (operation.HttpMethod.ToUpperInvariant() is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" or "TRACE" or "CONNECT"))
            return "HTTP method";
        if (operation.RequestBody is { ContentType: { } media } request && !GodotResponseSelection.IsJson(media) &&
            !GDScriptFormAstBuilder.IsForm(request) && !IsBinary(request))
            return $"request media type '{media}'";
        return new GDScriptParameterAstBuilder(document).UnsupportedFeature(operation);
    }
}
