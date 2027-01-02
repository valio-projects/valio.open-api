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
        var names = new HashSet<string>(StringComparer.Ordinal)
        {
            GodotClientValidationAstBuilder.SignalName, GodotClientValidationAstBuilder.CompletedSignalName,
            GodotClientValidationAstBuilder.DiagnosedSignalName, GodotClientValidationAstBuilder.StartedSignalName,
            GodotClientValidationAstBuilder.PhaseSignalName, "_start"
        };
        if (options.TransportDiagnostics)
            names.Add(GodotClientValidationAstBuilder.TransportSignalName);
        var contracts = new List<(string Name, string Target, IrOperation Operation, IReadOnlyList<GodotArgument> Arguments)>();
        var needsRequestError = false;
        var validators = new GodotParameterValidationAstBuilder(naming, document);
        var decoder = new GodotResponseDecoderAstBuilder(naming, typeMapper, document, context.Configuration.GenerateModels, Import);
        foreach (var operation in document.Document.Clients.SelectMany(client => client.Operations))
        {
            ct.ThrowIfCancellationRequested();
            if (UnsupportedFeature(operation) is { } feature)
            {
                context.Warnings.Add($"Godot skipped {operation.HttpMethod} {operation.Path} ({operation.MethodName}): unsupported {feature}.");
                continue;
            }

            var name = GDScriptNames.Unique(GDScriptNames.Identifier(naming, operation.MethodName), names);
            var arguments = GodotArgument.Bind(operation, naming, document, options.TransportDiagnostics);
            var target = options.GenerateContracts ? GDScriptNames.Unique("_execute_" + name, names) : name;
            var checksRequest = BuildMethod(methods, name, target, operation, arguments, validators, bodies, decoder,
                options.TransportDiagnostics);
            needsRequestError |= options.GenerateContracts || checksRequest;
            if (options.GenerateContracts)
                contracts.Add((name, target, operation, arguments));
        }

        // Keep model aliases visible on the public client when decoding moves to another script.
        var decoderFile = decoder.BuildFile(options.TransportPath);
        // Reserve all original methods and type aliases before allocating the new overloads.
        var aliases = new HashSet<string>(_imports.Keys, StringComparer.Ordinal);
        var requests = new GodotRequestAstBuilder(naming, typeMapper, context, document);
        var responses = new GodotResponseAstBuilder(naming, typeMapper, context, document);
        foreach (var (name, target, operation, arguments) in contracts)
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
            methods.Add(GodotRequestAstBuilder.BuildMethod(target, wrapper, request, response, operation, arguments,
                options.TransportDiagnostics));
        }

        if (needsRequestError)
            methods.Add(GodotClientValidationAstBuilder.InvalidRequest());
        if (validators.BuildFile(options.TransportPath) is { } validatorFile)
        {
            files.Add("request_validator.gd", validatorFile);
            _imports.Add("RequestValidator", Preload("RequestValidator", "request_validator.gd"));
        }
        if (decoderFile != null)
        {
            files.Add("response_decoder.gd", decoderFile);
            _imports.Add("ResponseDecoder", Preload("ResponseDecoder", "response_decoder.gd"));
        }
        methods.Add(GodotClientValidationAstBuilder.Starter());
        methods.Add(GodotClientValidationAstBuilder.Reporter());

        files.Add("api_client.gd", new GDScriptFileNode([
            Preload("Transport", options.TransportPath),
            new GDScriptConstantNode(new("Validation"), Member(Id("Transport"), "Validation")),
            .. _imports.Values,
            GodotClientValidationAstBuilder.Signal(),
            GodotClientValidationAstBuilder.Started(),
            GodotClientValidationAstBuilder.Phase(),
            GodotClientValidationAstBuilder.Completed(),
            GodotClientValidationAstBuilder.Diagnosed(),
            .. options.TransportDiagnostics ? new[] { GodotClientValidationAstBuilder.TransportDiagnostic() } : Array.Empty<GDScriptSignalNode>(),
            new PropertyDeclarationNode(new("_transport"), TypeOf("Transport")),
            new MethodDeclarationNode(new("_init"), TypeOf("void"),
                [new ParameterDeclarationNode(new("transport"), TypeOf("Transport"))],
                new BlockNode([Assign(Id("_transport"), Id("transport"))]),
                documentation: new CommentNode("Uses a transport managed by the caller's scene tree.")),
            .. methods
        ], documentation: GodotOperationDocumentation.Client(document.Document.Metadata)));
        return files;
    }

    /// <summary>Builds the positional entry and shares styled path substitutions with the optional request wrapper.</summary>
    /// <param name="methods">The client methods in declaration order.</param>
    /// <param name="name">The unique method name within this script.</param>
    /// <param name="target">The shared implementation, or the public name for positional-only clients.</param>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="arguments">Bound arguments in their public positional order.</param>
    /// <param name="validators">Shared parameter checks for paths, queries and headers.</param>
    /// <param name="decoder">The status dispatcher and shared payload readers.</param>
    /// <param name="bodies">The outgoing payload preparation and validation rules.</param>
    /// <param name="transportDiagnostics">Whether to attach exchange metadata at the positional entry point.</param>
    /// <returns>Whether the operation requires a local validation result.</returns>
    private bool BuildMethod(List<MethodDeclarationNode> methods, string name, string target,
        IrOperation operation, IReadOnlyList<GodotArgument> arguments, GodotParameterValidationAstBuilder validators,
        GodotRequestBodyAstBuilder bodies, GodotResponseDecoderAstBuilder decoder, bool transportDiagnostics)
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
        validators.Validate(arguments, statements);
        var serializationIndex = statements.Count;
        var trackPresence = target != name && TracksBodyPresence(operation.RequestBody);
        var body = bodies.Build(operation.RequestBody, statements, trackPresence);
        var requestChecks = statements.Count > 0;
        statements.Insert(serializationIndex, GodotClientValidationAstBuilder.Enter("SERIALIZATION"));
        if (requestChecks)
            statements.Insert(0, GodotRequestAstBuilder.NewValidation());
        var entry = GodotClientValidationAstBuilder.Operation(operation, transportDiagnostics);
        var documentation = GodotOperationDocumentation.Method(operation, arguments, grouped: false);
        if (target == name)
            statements.Insert(0, entry);
        else
        {
            var values = new List<ExpressionNode> { Id("_operation") };
            if (trackPresence)
                values.Add(BodyPresent());
            values.AddRange(arguments.Select(a => Id(a.Name)));
            var execute = Invoke(Id("self"), target, [.. values]);
            methods.Add(new MethodDeclarationNode(new(name), TypeOf("Transport.Response"), parameters,
                new BlockNode([entry, new ReturnStatementNode(new AwaitExpressionNode(execute))]),
                isAsync: true, documentation: documentation));
            parameters = [new(new("_operation"), TypeOf("Transport.OperationCall")), .. parameters];
            if (trackPresence)
                parameters.Insert(1, new(new("_body_present"), TypeOf("bool")));
            documentation = new CommentNode("Executes an operation that has already started.");
        }
        var paths = arguments.Where(argument => argument.Group == "path")
            .ToDictionary<GodotArgument, IrParameter, string>(argument => argument.Parameter!, argument => argument.Name, ReferenceEqualityComparer.Instance);
        var pathExpression = OpenApiPathExpressionBuilder.Build(operation,
            parameter => GDScriptParameterAstBuilder.PathValue(parameter, Id(paths[parameter])));
        var query = WireValues(arguments, "query");
        var headers = BuildHeaders(operation, arguments, statements, body);
        var method = Member(Id("HTTPClient"), "METHOD_" + operation.HttpMethod.ToUpperInvariant());
        statements.Add(GodotClientValidationAstBuilder.Enter("REQUEST"));
        // A client retained across scene changes can outlive its transport node.
        statements.Add(new IfStatementNode(
            new UnaryExpressionNode(UnaryOperator.LogicalNot, Call("is_instance_valid", Id("_transport"))),
            new BlockNode([GodotClientValidationAstBuilder.Report(
                Invoke(Member(Id("Transport"), "Response"), "new", Str("CANCELLED")))])));
        var send = new AwaitExpressionNode(Invoke(Id("_transport"), "request_operation", Id("_operation"), method, pathExpression,
            new GDScriptDictionaryExpressionNode(query), headers, body));
        statements.Add(new VariableDeclarationStatementNode(new("response"), TypeOf("Transport.Response"), send));
        decoder.Dispatch(operation, statements);

        methods.Add(new MethodDeclarationNode(new(target), TypeOf("Transport.Response"), parameters,
            new BlockNode(statements), isAsync: true, documentation: documentation));
        return requestChecks;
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
    /// <param name="payload">The prepared wire value, including explicitly serialized JSON null.</param>
    /// <returns>The wire header dictionary or a local initialized before the call.</returns>
    private static ExpressionNode BuildHeaders(IrOperation operation, IReadOnlyList<GodotArgument> arguments,
        List<StatementNode> statements, ExpressionNode payload)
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
        var present = new BinaryExpressionNode(payload, BinaryOperator.NotEqual, Null());
        statements.Add(new IfStatementNode(present, new BlockNode([Assign(Index(local, key), mime)])));
        return local;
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
