using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Ruby.Ast.Nodes;

namespace ValIO.Generators.Ruby.Ast.Builders;

/// <summary>
/// Builds a Ruby <c>class</c> named <c>{Tag}Service</c> wrapping a Faraday
/// connection for one <see cref="IrClient"/>. Each <see cref="IrOperation"/>
/// becomes a <c>def</c> that issues a Faraday request and returns its response body.
/// </summary>
/// <param name="namingConverter">The naming policy for Ruby declarations.</param>
/// <param name="typeMapper">The mapper resolving named aliases for request validation.</param>
public sealed class FaradayClientAstBuilder(INamingConverter namingConverter, RubyIrTypeMapper typeMapper)
{
    /// <summary>Names the shared runtime used by instrumented service files.</summary>
    internal const string DiagnosticsModule = "valio_faraday_diagnostics";

    /// <summary>Distinguishes an omitted nullable JSON body from an explicitly supplied nil.</summary>
    private const string MissingBody = "VALIO_UNSET_BODY";

    /// <summary>Builds a service with the standard Faraday calling convention.</summary>
    /// <param name="client">The source service and its operations.</param>
    /// <returns>The Ruby service file.</returns>
    /// <exception cref="NotSupportedException">A path parameter cannot be encoded with a supported style.</exception>
    public RubyFileNode BuildFile(IrClient client) => BuildFile(client, transportDiagnostics: false);

    /// <summary>Builds the service and optionally instruments its Faraday calls.</summary>
    /// <param name="client">The source service and its operations.</param>
    /// <param name="transportDiagnostics">Whether to generate the diagnostic observer and call stages.</param>
    /// <returns>The Ruby service file and its runtime requirements.</returns>
    /// <exception cref="NotSupportedException">A path parameter cannot be encoded with a supported style.</exception>
    public RubyFileNode BuildFile(IrClient client, bool transportDiagnostics)
    {
        var className = ToServiceClassName(client.Name);
        var members = new List<DeclarationNode>();
        if (client.Operations.Any(op => op.RequestBody is { } body && NeedsMissingBody(body)))
            members.Add(new RubyConstantNode(new(MissingBody), Member(Member(Ref("Object"), "new"), "freeze")));
        members.Add(BuildInitializer(transportDiagnostics));

        foreach (var op in client.Operations)
        {
            members.Add(BuildOperationMethod(op, transportDiagnostics));
        }

        var classNode = new RubyClassNode(
            new IdentifierNode(className),
            parentClass: null,
            members: members,
            documentation: new CommentNode($"Faraday-based HTTP service for {client.Name}.", CommentKind.MultiLine));

        var requires = new List<string> { "faraday", "json" };
        if (client.Operations.Any(operation => operation.PathParameters.Count > 0))
            requires.Add("uri");
        return new RubyFileNode(classes: [classNode], requires: requires,
            relativeRequires: transportDiagnostics ? [DiagnosticsModule] : []);
    }

    /// <summary>Builds the constructor that stores the supplied Faraday connection.</summary>
    /// <param name="transportDiagnostics">Whether to expose an optional diagnostic observer.</param>
    /// <returns>The connection initializer.</returns>
    private static RubyMethodNode BuildInitializer(bool transportDiagnostics)
    {
        var parameters = new List<ParameterDeclarationNode> { new(new("conn"), type: null) };
        var statements = new List<StatementNode> { Assign(Ref("@conn"), Ref("conn")) };
        if (transportDiagnostics)
        {
            parameters.Add(new(new("on_valio_diagnostic"), type: null, defaultValue: new LiteralExpressionNode(null, LiteralKind.Null)));
            statements.Add(Assign(Ref("@valio_diagnostic_observer"), Ref("on_valio_diagnostic")));
        }

        return new RubyMethodNode(new("initialize"), parameters, new BlockNode(statements));
    }

    /// <summary>Creates a Faraday service method for one HTTP operation.</summary>
    /// <param name="op">The source operation.</param>
    /// <param name="transportDiagnostics">Whether to instrument the operation.</param>
    /// <returns>The method and its request statements.</returns>
    /// <exception cref="NotSupportedException">The operation declares an unsupported path parameter.</exception>
    private RubyMethodNode BuildOperationMethod(IrOperation op, bool transportDiagnostics)
    {
        var methodName = namingConverter.ToSnakeCase(op.MethodName);
        var parameters = new List<ParameterDeclarationNode>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (op.RequestBody is not null)
            used.Add("body");
        var names = new Dictionary<IrParameter, string>(ReferenceEqualityComparer.Instance);
        foreach (var parameter in op.PathParameters.Concat(op.QueryParameters).Concat(op.HeaderParameters))
            names[parameter] = RubyArgumentNames.Allocate(namingConverter.ToSnakeCase(parameter.Name), used);

        foreach (var p in op.PathParameters)
        {
            parameters.Add(new(new(names[p]), type: null));
        }

        if (op.RequestBody is { } requestBody)
        {
            if (requestBody.IsRequired)
                parameters.Add(new(new("body"), type: null));
            else
                parameters.Add(new(new("body"), type: null, isRequired: false,
                    defaultValue: NeedsMissingBody(requestBody) ? Ref(MissingBody) : new LiteralExpressionNode(null, LiteralKind.Null),
                    metadata: new Dictionary<string, object> { [RubyMethodNode.PositionalDefault] = true }));
        }

        foreach (var p in op.QueryParameters.Concat(op.HeaderParameters))
        {
            parameters.Add(new(new(names[p]), type: null, defaultValue: new LiteralExpressionNode(null, LiteralKind.Null)));
        }

        var diagnosticName = RubyArgumentNames.Allocate("_valio_call", used);
        var body = BuildMethodBody(op, names, used, transportDiagnostics ? Ref(diagnosticName) : null);
        if (transportDiagnostics)
        {
            var path = op.Path.Split('?', '#')[0];
            var track = new CallExpressionNode(Member(Ref("::ValioFaradayCallDiagnostics"), "track"),
                [Text(op.OriginalMethodName), Text(op.HttpMethod.ToUpperInvariant()), Text(path), Ref("@valio_diagnostic_observer")]);
            body = new BlockNode([new ExpressionStatementNode(new RubyCallWithBlockNode(track, new(diagnosticName), body))]);
        }

        return new RubyMethodNode(
            new IdentifierNode(methodName),
            parameters: parameters,
            body: body,
            documentation: BuildOperationDocstring(op));
    }

    /// <summary>Captures public operation documentation without formatting source syntax.</summary>
    /// <param name="op">The original HTTP operation.</param>
    /// <returns>The summary and description, with the route as fallback.</returns>
    private static CommentNode BuildOperationDocstring(IrOperation op)
    {
        var parts = new[] { op.Summary, op.Description }.Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(part => part!.Trim()).ToArray();
        var description = parts.Length == 0 ? $"{op.HttpMethod} {op.Path}" : string.Join("\n\n", parts);
        return new CommentNode(description, CommentKind.MultiLine);
    }

    /// <summary>Builds the HTTP request block and the response body expression.</summary>
    /// <param name="op">The current HTTP operation.</param>
    /// <param name="names">The local parameter names, independent of the wire keys.</param>
    /// <param name="used">Identifiers reserved by the method signature and diagnostic observer.</param>
    /// <param name="diagnostic">The per-call diagnostic state, when enabled.</param>
    /// <returns>The executable statements for the generated method.</returns>
    /// <exception cref="NotSupportedException">The operation declares an unsupported path parameter.</exception>
    private BlockNode BuildMethodBody(IrOperation op, IReadOnlyDictionary<IrParameter, string> names, HashSet<string> used,
        IdentifierExpressionNode? diagnostic)
    {
        var statements = new List<StatementNode>();
        foreach (var parameter in op.PathParameters)
        {
            if (parameter.IsRequired && !AllowsNil(parameter.Type))
                statements.Add(RequireValue(Ref(names[parameter]), $"path parameter {parameter.OriginalName}"));
        }

        var path = OpenApiPathExpressionBuilder.Build(op, parameter => EncodePathValue(parameter, Ref(names[parameter])));
        var verb = op.HttpMethod.ToLowerInvariant();
        var call = new CallExpressionNode(Member(Ref("@conn"), verb), [path]);
        var request = Ref(RubyArgumentNames.Allocate("req", used));
        var response = Ref(RubyArgumentNames.Allocate("response", used));
        var block = new List<StatementNode>();
        foreach (var parameter in op.QueryParameters)
        {
            var value = Ref(names[parameter]);
            var slot = new IndexAccessExpressionNode(Member(request, "params"), Text(parameter.OriginalName));
            var required = parameter.IsRequired && !AllowsNil(parameter.Type);
            if (required)
                statements.Add(RequireValue(value, $"query parameter {parameter.OriginalName}"));
            var write = Assign(slot, value);
            block.Add(required ? write : UnlessNil(value, write));
        }

        foreach (var parameter in op.HeaderParameters)
        {
            var value = Ref(names[parameter]);
            var key = Text(parameter.OriginalName);
            if (parameter.IsRequired && !AllowsNil(parameter.Type))
            {
                var configured = new IndexAccessExpressionNode(Member(Ref("@conn"), "headers"), key);
                statements.Add(new IfStatementNode(Member(value, "nil?"), new BlockNode([
                    RequireValue(configured, $"header parameter {parameter.OriginalName}")
                ])));
            }
            var slot = new IndexAccessExpressionNode(Member(request, "headers"), key);
            block.Add(UnlessNil(value, Assign(slot, Member(value, "to_s"))));
        }
        if (diagnostic is not null)
            block.Add(DiagnosticCall(diagnostic, "request_headers", request));

        if (op.RequestBody is { } requestBody)
        {
            var body = Ref("body");
            if (requestBody.IsRequired && !AllowsNil(requestBody.Type))
                statements.Add(RequireValue(body, "request body"));
            WriteBody(block, request, requestBody, body);
        }

        if (diagnostic is not null)
        {
            statements.Add(DiagnosticCall(diagnostic, "serializing"));
            block.Add(DiagnosticCall(diagnostic, "sending"));
        }

        var send = new RubyCallWithBlockNode(call, request.Identifier, new BlockNode(block));
        statements.Add(new VariableDeclarationStatementNode(response.Identifier, initializer: send));
        if (diagnostic is not null)
            statements.Add(DiagnosticCall(diagnostic, "receive", response));
        statements.Add(new ExpressionStatementNode(Member(response, "body")));
        return new BlockNode(statements);
    }

    /// <summary>Escapes each item before inserting simple, label or matrix delimiters.</summary>
    /// <param name="parameter">The declared path style, original name and value schema.</param>
    /// <param name="value">The argument holding the original scalar or array.</param>
    /// <returns>The encoded value with the declared separator and prefix.</returns>
    /// <exception cref="NotSupportedException">The parameter uses an unsupported path style or object representation.</exception>
    private ExpressionNode EncodePathValue(IrParameter parameter, ExpressionNode value)
    {
        var prefix = parameter.Style switch
        {
            null or IrParameterStyle.Simple => "",
            IrParameterStyle.Label => ".",
            IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
            _ => throw new NotSupportedException($"Unsupported path style '{parameter.Style}' for '{parameter.OriginalName}'.")
        };
        var type = typeMapper.ResolvePathType(parameter.Type);
        var element = type is IrArrayType array ? typeMapper.ResolvePathType(array.ElementType) : type;
        if (element is IrArrayType or IrDictionaryType || typeMapper.IsObjectModel(element))
            throw new NotSupportedException($"Path parameter '{parameter.OriginalName}' requires a scalar or an array of scalars.");
        ExpressionNode encoded;
        if (type is IrArrayType)
        {
            var separator = parameter.Explode == true && prefix.Length > 0 ? prefix : ",";
            var map = new CallExpressionNode(Member(value, "map"));
            var item = EncodeSegment(Ref("item"));
            if (separator == ".")
                item = new CallExpressionNode(Member(item, "gsub"), [Text("."), Text("%2E")]);
            var items = new RubyCallWithBlockNode(map, new("item"), new BlockNode([new ExpressionStatementNode(item)]));
            encoded = new CallExpressionNode(Member(items, "join"), [Text(separator)]);
        }
        else
            encoded = EncodeSegment(value);
        return prefix.Length == 0 ? encoded : new BinaryExpressionNode(Text(prefix), BinaryOperator.Add, encoded);
    }

    /// <summary>Escapes a path substitution once, replacing form encoding's plus sign with a path-safe space.</summary>
    /// <param name="value">The original segment, independent of the surrounding template.</param>
    /// <returns>A URI component that cannot introduce a separator, query string or fragment.</returns>
    private static ExpressionNode EncodeSegment(ExpressionNode value)
    {
        var encoded = new CallExpressionNode(Member(Ref("::URI"), "encode_www_form_component"), [Member(value, "to_s")]);
        return new CallExpressionNode(Member(encoded, "gsub"), [Text("+"), Text("%20")]);
    }

    /// <summary>Builds a diagnostic checkpoint adjacent to its native request or response operation.</summary>
    /// <param name="diagnostic">The per-call diagnostic state.</param>
    /// <param name="method">The runtime checkpoint method.</param>
    /// <param name="arguments">The native values needed to read metadata at the checkpoint.</param>
    /// <returns>The invocation statement.</returns>
    private static ExpressionStatementNode DiagnosticCall(ExpressionNode diagnostic, string method, params ExpressionNode[] arguments) =>
        new(new CallExpressionNode(Member(diagnostic, method), arguments));

    /// <summary>Writes only present body values, preserving the selected JSON, text or binary representation.</summary>
    /// <param name="block">The Faraday request configuration statements.</param>
    /// <param name="request">The Faraday request object.</param>
    /// <param name="schema">The selected request representation and its presence contract.</param>
    /// <param name="body">The caller's positional value.</param>
    private void WriteBody(List<StatementNode> block, ExpressionNode request, IrRequestBody schema, ExpressionNode body)
    {
        var media = string.IsNullOrWhiteSpace(schema.ContentType) ? "application/json" : schema.ContentType.Trim();
        var text = media.StartsWith("text/", StringComparison.OrdinalIgnoreCase);
        ExpressionNode encoded = schema.IsJson ? new CallExpressionNode(Member(Ref("JSON"), "generate"), [body])
            : text ? Member(body, "to_s") : body;
        ExpressionNode? skip = schema.IsRequired ? null
            : NeedsMissingBody(schema) ? new CallExpressionNode(Member(Ref(MissingBody), "equal?"), [body])
            : Member(body, "nil?");
        // Faraday's form middleware owns form encoding and multipart boundaries.
        if (schema.IsJson || text || media.Split(';', 2)[0].Trim().Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            var header = Assign(new IndexAccessExpressionNode(Member(request, "headers"), Text("Content-Type")), Text(media));
            block.Add(skip is null ? header : new RubyUnlessStatementNode(header, skip));
        }
        var write = Assign(Member(request, "body"), encoded);
        block.Add(skip is null ? write : new RubyUnlessStatementNode(write, skip));
    }

    /// <summary>Checks whether the wire format distinguishes omission from a literal JSON null.</summary>
    /// <param name="body">The input representation to inspect.</param>
    /// <returns>True when a separate omission sentinel is necessary.</returns>
    private bool NeedsMissingBody(IrRequestBody body) => !body.IsRequired && body.IsJson && AllowsNil(body.Type);

    /// <summary>Identifies schemas that permit a literal null independently of parameter presence.</summary>
    /// <param name="type">The input schema, including any composition alternatives.</param>
    /// <returns>True when a nil argument must bypass the missing-value guard.</returns>
    private bool AllowsNil(IrType type) => type switch
    {
        IrNullableType => true,
        IrOptionalType optional => AllowsNil(optional.InnerType),
        IrModelReference reference when typeMapper.ResolveAlias(reference) is { } alias => AllowsNil(alias),
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null or IrPrimitiveKind.Any } => true,
        IrUnionType union => union.Types.Any(AllowsNil),
        IrIntersectionType intersection => intersection.Types.All(AllowsNil),
        _ => false,
    };

    /// <summary>Raises a separate argument error before Faraday can interpolate or omit a required value.</summary>
    /// <param name="value">The Ruby argument to test for nil, preserving false and zero.</param>
    /// <param name="source">The location and wire name from the contract, without any runtime value.</param>
    /// <returns>A conditional throw statement with a static diagnostic.</returns>
    private static IfStatementNode RequireValue(ExpressionNode value, string source) =>
        new(Member(value, "nil?"), new BlockNode([
            new ThrowStatementNode(new CallExpressionNode(Member(Ref("ArgumentError"), "new"),
                [Text($"Required {source} is missing")])),
        ]));

    /// <summary>Builds a Ruby assignment expression as a statement.</summary>
    /// <param name="target">The destination of the assignment.</param>
    /// <param name="value">The assigned value.</param>
    /// <returns>The assignment statement.</returns>
    private static ExpressionStatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new(new BinaryExpressionNode(target, BinaryOperator.Assign, value));

    /// <summary>Skips an optional write when its source value is nil.</summary>
    /// <param name="value">The value tested for nil.</param>
    /// <param name="statement">The write to execute for a present value.</param>
    /// <returns>A Ruby postfix condition.</returns>
    private static RubyUnlessStatementNode UnlessNil(ExpressionNode value, StatementNode statement) =>
        new(statement, Member(value, "nil?"));

    /// <summary>Selects a member of the given Ruby value.</summary>
    /// <param name="target">The receiver.</param>
    /// <param name="name">The selected member.</param>
    /// <returns>The member access expression.</returns>
    private static MemberAccessExpressionNode Member(ExpressionNode target, string name) => new(target, new(name));

    /// <summary>References a Ruby name in the current scope.</summary>
    /// <param name="name">The identifier or instance variable.</param>
    /// <returns>The reference expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Captures wire text before it is escaped by the renderer.</summary>
    /// <param name="value">The original text.</param>
    /// <returns>A string literal.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>Converts a client group into a Ruby service constant.</summary>
    /// <param name="clientName">The client group name.</param>
    /// <returns>The PascalCase name with a single service suffix.</returns>
    private string ToServiceClassName(string clientName)
    {
        var pascal = namingConverter.ToPascalCase(clientName);
        return pascal.EndsWith("Service", StringComparison.Ordinal) ? pascal : pascal + "Service";
    }

}
