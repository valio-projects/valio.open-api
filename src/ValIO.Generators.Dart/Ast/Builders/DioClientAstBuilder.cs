using System.Globalization;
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
using ValIO.Generators.Dart.Ast.Nodes;

namespace ValIO.Generators.Dart.Ast.Builders;

/// <summary>
/// Builds a Dart class per <see cref="IrClient"/> with one async method
/// per operation that delegates to a <c>Dio</c> instance.
/// </summary>
public sealed class DioClientAstBuilder
{
    /// <summary>Converts operation and parameter names to Dart identifiers.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Maps the selected request and response representations to Dart types.</summary>
    private readonly DartIrTypeMapper _typeMapper;

    /// <summary>Creates the service builder with the same naming and type policies as the generated models.</summary>
    /// <param name="namingConverter">The naming rules used by the Dart plugin.</param>
    /// <param name="typeMapper">The shared IR type mapper.</param>
    public DioClientAstBuilder(INamingConverter namingConverter, DartIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _typeMapper = typeMapper;
    }

    /// <summary>Builds the service and imports for the models used by its operations.</summary>
    /// <param name="client">The source operation group.</param>
    /// <param name="context">The original model and enum names in the document.</param>
    /// <param name="diagnostics">Whether to generate the Dio diagnostic observer.</param>
    /// <returns>The service source declaration and its imports.</returns>
    /// <exception cref="NotSupportedException">The operation declares a path encoding that cannot be represented.</exception>
    public DartFileNode BuildFile(IrClient client, IrDocumentContext context, bool diagnostics = false)
    {
        var serviceName = _namingConverter.ToPascalCase(client.Name) + "Service";
        var fields = new List<DartFieldNode> { new(new("_dio"), Type("Dio"), isFinal: true) };
        var ctorParameters = new List<DartParameterNode>
        {
            new(new("_dio"), Type("Dio"), isRequired: true, isNamed: false, isFieldFormal: true),
        };
        var initializers = new List<ExpressionNode>();
        var imports = new List<DartImportNode> { new("package:dio/dio.dart") };
        if (diagnostics)
        {
            var observer = new NullableTypeNode(Type("_valioDiagnostics.ValioDiagnosticObserver"));
            fields.Add(new DartFieldNode(new("_onValioDiagnostic"), observer, isFinal: true));
            ctorParameters.Add(new DartParameterNode(new("onValioDiagnostic"), observer, isRequired: false, isNamed: true));
            initializers.Add(new BinaryExpressionNode(Ref("_onValioDiagnostic"), BinaryOperator.Assign, Ref("onValioDiagnostic")));
            imports.Add(new DartImportNode("../runtime/dio_diagnostics.dart", "_valioDiagnostics"));
        }

        var ctor = new DartMethodNode(new(serviceName), parameters: ctorParameters,
            isConstructor: true, initializers: initializers);

        var methods = new List<DartMethodNode> { ctor };
        foreach (var op in client.Operations)
            methods.Add(BuildMethod(op, diagnostics));

        var cls = new DartClassDeclarationNode(
            new IdentifierNode(serviceName),
            fields: fields,
            methods: methods);

        var types = client.Operations.SelectMany(operation => operation.PathParameters.Concat(operation.QueryParameters)
            .Concat(operation.HeaderParameters).Select(parameter => parameter.Type)
            .Concat(operation.Responses.Select(ResponseBodyType).OfType<IrType>())
            .Concat(operation.RequestBody is { } request ? [RequestBodyType(request)] : []));
        imports.AddRange(DartImports.Build(context, _namingConverter, types, "../models/"));
        return new DartFileNode(declarations: new[] { cls }, imports: imports);
    }

    /// <summary>Builds a typed Dart operation declaration and its executable body.</summary>
    /// <param name="operation">The contract to lower.</param>
    /// <param name="diagnostics">Whether to observe the operation's transport stages.</param>
    /// <returns>The generated service method.</returns>
    private DartMethodNode BuildMethod(IrOperation operation, bool diagnostics)
    {
        var methodName = _namingConverter.ToCamelCase(operation.MethodName);
        var safeMethodName = DartReservedNames.Avoid(methodName);

        var parameters = new List<DartParameterNode>();
        foreach (var p in operation.PathParameters)
            parameters.Add(Param(p));
        foreach (var p in operation.QueryParameters)
            parameters.Add(Param(p));
        var headers = new Dictionary<IrParameter, string>(ReferenceEqualityComparer.Instance);
        var used = parameters.Select(parameter => parameter.Name.Name).ToHashSet(StringComparer.Ordinal);
        if (operation.RequestBody != null) used.Add("body");
        used.Add("response");
        foreach (var p in operation.HeaderParameters)
        {
            var name = ParameterName(p);
            if (!used.Add(name))
            {
                var stem = "header" + _namingConverter.ToPascalCase(p.Name);
                name = stem;
                for (var suffix = 2; !used.Add(name); suffix++)
                    name = stem + suffix.ToString(CultureInfo.InvariantCulture);
            }
            headers.Add(p, name);
            parameters.Add(Param(p, name));
        }
        if (operation.RequestBody is { } request)
        {
            parameters.Add(new DartParameterNode(
                new IdentifierNode("body"),
                BuildParameterType(RequestBodyType(request), request.IsRequired),
                isRequired: request.IsRequired,
                isNamed: true));
        }

        var successes = operation.Responses.Where(response => response.StatusCode.StartsWith('2')).ToArray();
        var success = successes.Select(response => (Response: response, Body: ResponseBodyType(response)))
            .FirstOrDefault(candidate => candidate.Body is not null);
        var payloadType = success.Body is { } type ? _typeMapper.MapType(type) : null;
        var emptyBranches = BodylessBranches(successes, diagnostics ? "_valioResponse" : "response");
        var result = payloadType is null ? Type("void") : emptyBranches.Count > 0 && payloadType is not NullableTypeNode
            ? new NullableTypeNode(payloadType) : payloadType;
        var returnType = new GenericTypeNode(new("Future"), [result]);
        var body = BuildBody(operation, payloadType, ResponseMode(success.Response), emptyBranches, safeMethodName, diagnostics, headers);

        return new DartMethodNode(
            new IdentifierNode(safeMethodName),
            returnType: returnType,
            parameters: parameters,
            body: body,
            isAsync: true);
    }

    /// <summary>Declares a formal parameter using the same name as its references in the body.</summary>
    /// <param name="p">The operation parameter.</param>
    /// <param name="allocatedName">The header identifier allocated without shadowing another argument.</param>
    /// <returns>The typed Dart parameter.</returns>
    private DartParameterNode Param(IrParameter p, string? allocatedName = null)
    {
        var safe = allocatedName ?? ParameterName(p);
        return new DartParameterNode(
            new IdentifierNode(safe),
            BuildParameterType(p.Type, p.IsRequired),
            isRequired: p.IsRequired,
            isNamed: true);
    }

    /// <summary>Maps an omittable Dart argument to a type that can hold its implicit null default.</summary>
    /// <param name="wireType">The declared OpenAPI type.</param>
    /// <param name="required">Whether the argument must be provided.</param>
    /// <returns>The Dart parameter type including its presence semantics.</returns>
    private TypeNode BuildParameterType(IrType wireType, bool required)
    {
        var type = _typeMapper.MapType(wireType);
        return required || type is NullableTypeNode ? type : new NullableTypeNode(type);
    }

    /// <summary>Identifies exact HTTP status codes used by the generated response branches.</summary>
    /// <param name="status">The response key from the OpenAPI contract.</param>
    /// <returns>The concrete status, or null for a response range.</returns>
    private static int? ParseStatus(string status) =>
        int.TryParse(status, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>Recognizes explicit no-content responses independent of their order.</summary>
    /// <param name="response">The response declaration.</param>
    /// <returns>Whether the HTTP status or contract excludes a body.</returns>
    private static bool IsBodylessResponse(IrResponse response) => response.StatusCode is "204" or "205" ||
        (response.ContentTypes.Count == 0 && response.MediaTypes.Count == 0 &&
            response.Type is null or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void });

    /// <summary>Resolves exact success statuses before a 2XX range without weakening validation of typed bodies.</summary>
    /// <param name="successes">The declared successful responses.</param>
    /// <param name="responseName">The binding receiving Dio's response.</param>
    /// <returns>The status checks to execute before validating response data.</returns>
    private static IReadOnlyList<StatementNode> BodylessBranches(IReadOnlyList<IrResponse> successes, string responseName)
    {
        var range = successes.FirstOrDefault(response => response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        var emptyRange = range != null && IsBodylessResponse(range);
        var codes = successes.Where(response => IsBodylessResponse(response) != emptyRange)
            .Select(response => ParseStatus(response.StatusCode)).OfType<int>().ToHashSet();
        var status = new MemberAccessExpressionNode(Ref(responseName), new("statusCode"));
        var nil = new LiteralExpressionNode(null, LiteralKind.Null);
        var empty = new BlockNode([new ReturnStatementNode(nil)]);
        if (emptyRange)
        {
            var value = Ref("_valioStatus");
            ExpressionNode condition = new BinaryExpressionNode(value, BinaryOperator.NotEqual, nil);
            condition = new BinaryExpressionNode(condition, BinaryOperator.LogicalAnd,
                new BinaryExpressionNode(value, BinaryOperator.GreaterThanOrEqual, new LiteralExpressionNode(200, LiteralKind.Number)));
            condition = new BinaryExpressionNode(condition, BinaryOperator.LogicalAnd,
                new BinaryExpressionNode(value, BinaryOperator.LessThan, new LiteralExpressionNode(300, LiteralKind.Number)));
            foreach (var code in codes.Order())
                condition = new BinaryExpressionNode(condition, BinaryOperator.LogicalAnd,
                    new BinaryExpressionNode(value, BinaryOperator.NotEqual, new LiteralExpressionNode(code, LiteralKind.Number)));
            return [new VariableDeclarationStatementNode(value.Identifier, initializer: status), new IfStatementNode(condition, empty)];
        }

        if (range != null)
            codes.UnionWith([204, 205]);
        return codes.Order().Select(code => (StatementNode)new IfStatementNode(
            new BinaryExpressionNode(status, BinaryOperator.Equal, new LiteralExpressionNode(code, LiteralKind.Number)), empty)).ToArray();
    }

    /// <summary>Gets the primary declared representation without changing media selection order.</summary>
    /// <param name="response">The response whose primary media type is needed.</param>
    /// <returns>The declared primary media type, if it exists.</returns>
    private static string? PrimaryMedia(IrResponse response) =>
        response.MediaTypes.Count > 0 ? response.MediaTypes[0].Name
            : response.ContentTypes.Count > 0 ? response.ContentTypes[0] : null;

    /// <summary>Compares a full media declaration to an unparameterized media type.</summary>
    /// <param name="declared">The media declaration, possibly with parameters.</param>
    /// <param name="media">The media token to match.</param>
    /// <returns>Whether the declaration uses that media type.</returns>
    private static bool IsMedia(string? declared, string media) =>
        string.Equals(declared?.Split(';', 2)[0].Trim(), media, StringComparison.OrdinalIgnoreCase);

    /// <summary>Falls back to the wire type of standard raw representations when the IR lacks a schema.</summary>
    /// <param name="type">The existing IR type, if declared.</param>
    /// <param name="media">The primary media declaration.</param>
    /// <returns>The inferred raw type or the original type.</returns>
    private static IrType? MediaBodyType(IrType? type, string? media)
    {
        if (IsMedia(media, "application/octet-stream"))
            return AsOctetStream(type);
        return type ?? (IsMedia(media, "text/plain") ? new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } : null);
    }

    /// <summary>Represents unformatted octet streams as bytes while preserving nullable and optional wrappers.</summary>
    /// <param name="type">The type provided for the octet stream.</param>
    /// <returns>The binary wire type or an explicit non-default declaration.</returns>
    private static IrType AsOctetStream(IrType? type) => type switch
    {
        null => new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary },
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String, Format: null or "" } text =>
            new IrPrimitiveType(text) { PrimitiveKind = IrPrimitiveKind.Binary },
        IrNullableType nullable => new IrNullableType(nullable) { InnerType = AsOctetStream(nullable.InnerType) },
        IrOptionalType optional => new IrOptionalType(optional) { InnerType = AsOctetStream(optional.InnerType) },
        _ => type,
    };

    /// <summary>Gets the payload type for a request using its declared media representation.</summary>
    /// <param name="body">The request body contract.</param>
    /// <returns>The requested wire value type.</returns>
    private static IrType RequestBodyType(IrRequestBody body) => MediaBodyType(body.Type, body.ContentType) ?? body.Type;

    /// <summary>Gets the response payload type except for declared bodyless responses.</summary>
    /// <param name="response">The response declaration.</param>
    /// <returns>The payload wire type or null for a bodyless response.</returns>
    private static IrType? ResponseBodyType(IrResponse response) => IsBodylessResponse(response)
        ? null : MediaBodyType(response.Type, PrimaryMedia(response));

    /// <summary>Chooses Dio's decoder for the primary raw response representation.</summary>
    /// <param name="response">The selected payload response.</param>
    /// <returns>The Dio response mode, or null to preserve the injected client's defaults.</returns>
    private static string? ResponseMode(IrResponse? response)
    {
        if (response is null || ResponseBodyType(response) is not { } body)
            return null;
        var media = PrimaryMedia(response);
        if (IrTypeQueries.UnwrapNullableOptional(body) is not IrPrimitiveType primitive)
            return null;
        return primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File when
                IsMedia(media, "application/octet-stream") || media is null => "bytes",
            IrPrimitiveKind.String when IsMedia(media, "text/plain") => "plain",
            _ => null,
        };
    }

    /// <summary>Builds the Dio invocation and its result handling from the operation.</summary>
    /// <param name="operation">The HTTP operation.</param>
    /// <param name="payloadType">The expected Dio data type, if a response body is declared.</param>
    /// <param name="responseMode">The native Dio decoder for the selected response, if required.</param>
    /// <param name="emptyBranches">The success status checks that precede payload validation.</param>
    /// <param name="methodName">The emitted method name used in diagnostics.</param>
    /// <param name="diagnostics">Whether to observe diagnostic stages around the Dio invocation.</param>
    /// <param name="headers">The header parameter identifiers selected for the public signature.</param>
    /// <returns>The typed method body.</returns>
    /// <exception cref="NotSupportedException">The route contains an undeclared placeholder or an unsupported path parameter shape or style.</exception>
    private BlockNode BuildBody(IrOperation operation, TypeNode? payloadType, string? responseMode,
        IReadOnlyList<StatementNode> emptyBranches, string methodName, bool diagnostics, Dictionary<IrParameter, string> headers)
    {
        var statements = new List<StatementNode>();
        foreach (var parameter in operation.PathParameters)
        {
            AddLengthChecks(statements, parameter, $"{methodName}.path");
            if (parameter.Style == IrParameterStyle.Label && parameter.Explode == true && parameter.Type is IrArrayType)
            {
                // Dart Uri normalizes %2E to a literal dot. The HTTP target would lose array boundaries.
                var item = Ref("_valioItem");
                var text = new CallExpressionNode(new MemberAccessExpressionNode(item, new("toString")));
                var containsDot = new CallExpressionNode(new MemberAccessExpressionNode(text, new("contains")), [Text(".")]);
                var invalidLabel = Error("ArgumentError", Text($"{methodName}.path.{parameter.OriginalName} cannot send a dot inside an exploded label item"));
                statements.Add(new ForEachStatementNode(item.Identifier, Ref(ParameterName(parameter)),
                    new BlockNode([new IfStatementNode(containsDot, invalidLabel)])));
            }
        }
        foreach (var parameter in operation.QueryParameters)
            AddLengthChecks(statements, parameter, $"{methodName}.query");
        if (diagnostics)
            statements.Add(Observe("serializing"));

        var path = OpenApiPathExpressionBuilder.Build(operation, parameter => EncodePathParameter(parameter, statements));
        if (path.Parts.OfType<LiteralExpressionNode>().Any(part => part.Value is string text && (text.Contains('{') || text.Contains('}'))))
            throw new NotSupportedException("Dart path templates require a declaration for each placeholder.");
        var arguments = new List<ExpressionNode> { path };
        var method = operation.HttpMethod.ToLowerInvariant();

        var member = method;
        var acceptsBody = method is "post" or "put" or "patch";
        var optionArguments = new List<ExpressionNode>();
        if (!acceptsBody && method is not ("get" or "delete" or "head"))
        {
            member = "request";
            acceptsBody = method != "options";
            optionArguments.Add(Named("method", Text(operation.HttpMethod.ToUpperInvariant())));
        }
        if (responseMode is not null)
            optionArguments.Add(Named("responseType", new MemberAccessExpressionNode(Ref("ResponseType"), new(responseMode))));
        if (operation.HeaderParameters.Count > 0)
        {
            optionArguments.Add(Named("headers", WireParameters(operation.HeaderParameters, headers)));
            optionArguments.Add(Named("preserveHeaderCase", new LiteralExpressionNode(true, LiteralKind.Boolean)));
        }
        if (acceptsBody && operation.RequestBody is { } request)
        {
            arguments.Add(Named("data", Ref("body")));
            var contentType = request.ContentType;
            if (contentType is not null && (IsMedia(contentType, "application/octet-stream") || IsMedia(contentType, "text/plain")))
                optionArguments.Add(Named("contentType", Text(contentType)));
        }

        ExpressionNode? options = optionArguments.Count == 0 ? null : new CallExpressionNode(Ref("Options"), optionArguments);
        if (diagnostics)
            options = options is null ? DiagnosticCall("options", Ref("_dio")) : DiagnosticCall("options", Ref("_dio"), options);
        if (options is not null)
            arguments.Add(Named("options", options));

        if (operation.QueryParameters.Count > 0)
            arguments.Add(Named("queryParameters", WireParameters(operation.QueryParameters)));

        var target = new MemberAccessExpressionNode(Ref("_dio"), new(member));
        var awaitResponse = new AwaitExpressionNode(new CallExpressionNode(target, arguments, genericTypeArgument: Type("dynamic")));
        var hasPayload = payloadType is not (null or SimpleTypeNode { Name.Name: "void" });
        var responseName = diagnostics ? "_valioResponse" : "response";
        if (hasPayload || diagnostics)
            statements.Add(new VariableDeclarationStatementNode(new(responseName), initializer: awaitResponse));
        else
            statements.Add(new ExpressionStatementNode(awaitResponse));

        if (diagnostics)
            statements.Add(Observe("complete", Ref(responseName)));

        if (hasPayload)
        {
            statements.AddRange(emptyBranches);

            ExpressionNode data = new MemberAccessExpressionNode(Ref(responseName), new("data"));
            if (diagnostics)
            {
                statements.Add(new VariableDeclarationStatementNode(new("_valioData"), initializer: data));
                statements.Add(Observe("validating"));
                data = Ref("_valioData");
            }
            AddResponseChecks(statements, data, payloadType!, $"{methodName}.response.body");
            statements.Add(new ReturnStatementNode(data));
        }

        var body = new BlockNode(statements);
        if (!diagnostics)
            return body;

        var call = new CallExpressionNode(new MemberAccessExpressionNode(Ref("_valioDiagnostics"), new("ValioDioCall")),
            [Text(operation.OriginalMethodName), Text(operation.HttpMethod.ToUpperInvariant()), Text(operation.Path), Ref("_onValioDiagnostic")]);
        var failure = new BlockNode([Observe("failure", Ref("_valioCause")), new ThrowStatementNode()]);
        return new BlockNode([
            new VariableDeclarationStatementNode(new("_valioCall"), initializer: call),
            new TryCatchStatementNode(body, [new CatchClauseNode(failure, exceptionVariable: new("_valioCause"))],
                finallyBlock: new BlockNode([Observe("finish")]))
        ]);
    }

    /// <summary>Creates a native request parameter map, omitting unset optional values.</summary>
    /// <param name="parameters">The path-independent query or header parameters.</param>
    /// <param name="headers">The allocated header argument names, omitted for a query map.</param>
    /// <returns>The map with original wire names and generated parameter references.</returns>
    private DartMapLiteralNode WireParameters(IEnumerable<IrParameter> parameters, Dictionary<IrParameter, string>? headers = null)
    {
        var entries = new List<(ExpressionNode Key, ExpressionNode Value, ExpressionNode? Condition)>();
        foreach (var parameter in parameters)
        {
            var value = Ref(headers == null ? ParameterName(parameter) : headers[parameter]);
            var condition = parameter.IsRequired ? null : new BinaryExpressionNode(value, BinaryOperator.NotEqual,
                new LiteralExpressionNode(null, LiteralKind.Null));
            entries.Add((Text(parameter.OriginalName), value, condition));
        }
        return new DartMapLiteralNode(Type("String"), Type("dynamic"), entries);
    }

    /// <summary>Encodes path values individually before joining them with the declared style's delimiters.</summary>
    /// <param name="parameter">The source parameter substituted for one placeholder.</param>
    /// <param name="statements">The operation body receiving any array encoding loop.</param>
    /// <returns>The encoded scalar or joined collection at the placeholder position.</returns>
    /// <exception cref="NotSupportedException">The style or collection element cannot be serialized as a path value.</exception>
    private ExpressionNode EncodePathParameter(IrParameter parameter, List<StatementNode> statements)
    {
        var prefix = parameter.Style switch
        {
            null or IrParameterStyle.Simple => "",
            IrParameterStyle.Label => ".",
            IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
            _ => throw new NotSupportedException("Dart path parameters require simple, label or matrix style."),
        };
        var argument = Ref(ParameterName(parameter));
        ExpressionNode value;
        if (IrTypeQueries.UnwrapNullableOptional(parameter.Type) is IrArrayType array)
        {
            if (!parameter.IsRequired || parameter.Type is not IrArrayType ||
                array.ElementType is not IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Uuid
                or IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Number or IrPrimitiveKind.Boolean })
                throw new NotSupportedException($"Dart path array '{parameter.OriginalName}' must be required and contain non-null strings, UUIDs, numbers or booleans.");
            var parts = Ref("_valioPath" + statements.Count);
            var list = new DartTypeExpressionNode(new GenericTypeNode(new("List"), [Type("String")]));
            var create = new CallExpressionNode(new MemberAccessExpressionNode(list, new("empty")),
                [Named("growable", new LiteralExpressionNode(true, LiteralKind.Boolean))]);
            statements.Add(new VariableDeclarationStatementNode(parts.Identifier, initializer: create));
            var item = Ref("_valioItem");
            var append = new CallExpressionNode(new MemberAccessExpressionNode(parts, new("add")), [EncodePathValue(item)]);
            statements.Add(new ForEachStatementNode(item.Identifier, argument, new BlockNode([new ExpressionStatementNode(append)])));
            var separator = parameter.Explode == true && prefix.Length > 0 ? prefix : ",";
            value = new CallExpressionNode(new MemberAccessExpressionNode(parts, new("join")), [Text(separator)]);
        }
        else
        {
            value = EncodePathValue(argument);
        }
        return prefix.Length == 0 ? value : new BinaryExpressionNode(Text(prefix), BinaryOperator.Add, value);
    }

    /// <summary>Escapes a scalar as a URI component without allowing it to introduce path delimiters.</summary>
    /// <param name="value">The scalar or current collection item.</param>
    /// <returns>A Dart URI component encoding call.</returns>
    private static CallExpressionNode EncodePathValue(ExpressionNode value)
    {
        var text = new CallExpressionNode(new MemberAccessExpressionNode(value, new("toString")));
        return new CallExpressionNode(new MemberAccessExpressionNode(Ref("Uri"), new("encodeComponent")), [text]);
    }

    /// <summary>Associates an argument with a named Dart parameter.</summary>
    /// <param name="name">The declared parameter name.</param>
    /// <param name="value">The value to pass to that parameter.</param>
    /// <returns>The named argument expression.</returns>
    private static DartNamedArgumentNode Named(string name, ExpressionNode value) => new(new(name), value);

    /// <summary>Creates a structured call into the per-operation diagnostics runtime.</summary>
    /// <param name="method">The runtime method to invoke.</param>
    /// <param name="arguments">The diagnostic method arguments.</param>
    /// <returns>The call expression.</returns>
    private static CallExpressionNode DiagnosticCall(string method, params ExpressionNode[] arguments) =>
        new(new MemberAccessExpressionNode(Ref("_valioCall"), new(method)), arguments);

    /// <summary>Records a phase transition or receives metadata at that boundary.</summary>
    /// <param name="method">The diagnostic runtime method.</param>
    /// <param name="arguments">The data needed to perform the transition.</param>
    /// <returns>A standalone diagnostic call statement.</returns>
    private static ExpressionStatementNode Observe(string method, params ExpressionNode[] arguments) =>
        new(DiagnosticCall(method, arguments));

    /// <summary>Checks each declared string length bound using Unicode code points.</summary>
    /// <param name="statements">The operation body before the request is sent.</param>
    /// <param name="parameter">The constrained path or query argument.</param>
    /// <param name="location">The method and parameter location.</param>
    private void AddLengthChecks(List<StatementNode> statements, IrParameter parameter, string location)
    {
        if (parameter.Constraints is not { } constraints)
            return;
        var type = BuildParameterType(parameter.Type, parameter.IsRequired);
        var inner = type is NullableTypeNode nullable ? nullable.InnerType : type;
        if (inner is not SimpleTypeNode { Name.Name: "String" })
            return;

        var value = Ref(ParameterName(parameter));
        var length = new MemberAccessExpressionNode(new MemberAccessExpressionNode(value, new("runes")), new("length"));
        var path = $"{location}.{parameter.OriginalName}";
        var checks = new List<StatementNode>();
        if (constraints.MinLength is > 0 and var minimum)
            checks.Add(new IfStatementNode(new BinaryExpressionNode(length, BinaryOperator.LessThan,
                new LiteralExpressionNode(minimum, LiteralKind.Number)),
                Error("ArgumentError", Text($"{path} requires at least {minimum} characters"))));
        if (constraints.MaxLength is { } maximum)
            checks.Add(new IfStatementNode(new BinaryExpressionNode(length, BinaryOperator.GreaterThan,
                new LiteralExpressionNode(maximum, LiteralKind.Number)),
                Error("ArgumentError", Text($"{path} allows at most {maximum} characters"))));

        if (checks.Count == 0)
            return;
        if (type is NullableTypeNode)
            statements.Add(new IfStatementNode(new BinaryExpressionNode(value, BinaryOperator.NotEqual,
                new LiteralExpressionNode(null, LiteralKind.Null)), new BlockNode(checks)));
        else
            statements.AddRange(checks);
    }

    /// <summary>Separates missing data from incompatible data without embedding the response in an error.</summary>
    /// <param name="statements">The statements following the Dio request.</param>
    /// <param name="data">The response payload.</param>
    /// <param name="payloadType">The type accepted by the operation.</param>
    /// <param name="path">The emitted method and response location.</param>
    private static void AddResponseChecks(List<StatementNode> statements, ExpressionNode data, TypeNode payloadType, string path)
    {
        var expected = payloadType is NullableTypeNode nullable ? nullable.InnerType : payloadType;
        if (expected is SimpleTypeNode { Name.Name: "dynamic" })
            return;

        if (expected is not SimpleTypeNode { Name.Name: "Null" })
        {
            var nil = new LiteralExpressionNode(null, LiteralKind.Null);
            var onNull = payloadType is NullableTypeNode
                ? new BlockNode([new ReturnStatementNode(nil)])
                : Error("FormatException", Text($"{path} is required"));
            statements.Add(new IfStatementNode(new BinaryExpressionNode(data, BinaryOperator.Equal, nil), onNull));
        }

        var type = new DartTypeExpressionNode(expected);
        var message = new InterpolatedStringExpressionNode([Text($"{path} expected "), type]);
        statements.Add(new IfStatementNode(new BinaryExpressionNode(data, BinaryOperator.IsNot, type),
            Error("FormatException", message)));
    }

    /// <summary>Creates a single diagnostic exit without attaching request or response data.</summary>
    /// <param name="exception">The Dart exception type.</param>
    /// <param name="message">The contract diagnostic.</param>
    /// <returns>A block containing one throw statement.</returns>
    private static BlockNode Error(string exception, ExpressionNode message) =>
        new([new ThrowStatementNode(new CallExpressionNode(Ref(exception), [message]))]);

    /// <summary>Gets the same Dart identifier for a declaration and its references.</summary>
    /// <param name="parameter">The operation parameter.</param>
    /// <returns>The normalized identifier.</returns>
    private string ParameterName(IrParameter parameter) =>
        DartReservedNames.Avoid(_namingConverter.ToCamelCase(parameter.Name));

    /// <summary>Creates an identifier reference.</summary>
    /// <param name="name">The name in scope.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Captures a wire string for Dart literal escaping.</summary>
    /// <param name="value">The original wire value.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);

    /// <summary>References a Dart built-in type by name.</summary>
    /// <param name="name">The type name.</param>
    /// <returns>The type reference.</returns>
    private static SimpleTypeNode Type(string name) => new(new(name));
}
