using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;

namespace ValIO.Generators.Php.Ast.Builders;

/// <summary>Builds native Guzzle request options from operation arguments and the selected request media type.</summary>
internal static class GuzzleRequestAstBuilder
{
    /// <summary>Projects a scalar or list to an encoded simple, label or matrix path parameter.</summary>
    /// <param name="parameter">The declared path parameter.</param>
    /// <param name="typeMapper">The value and enum resolver.</param>
    /// <param name="occupied">The parameter and local names unavailable for temporary variables.</param>
    /// <param name="preparation">The statements that encode collection items before interpolation.</param>
    /// <returns>The parameter's URI substitution expression.</returns>
    /// <exception cref="NotSupportedException">The declaration uses an unsupported style or object representation.</exception>
    internal static ExpressionNode BuildPathValue(
        IrParameter parameter,
        PhpIrTypeMapper typeMapper,
        HashSet<string> occupied,
        List<StatementNode> preparation)
    {
        var prefix = parameter.Style switch
        {
            null or IrParameterStyle.Simple => "",
            IrParameterStyle.Label => ".",
            IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
            _ => throw new NotSupportedException($"Unsupported path style '{parameter.Style}' for '{parameter.OriginalName}'.")
        };
        var wire = typeMapper.ResolveWireType(parameter.Type);
        var element = wire is IrArrayType array ? typeMapper.ResolveWireType(array.ElementType) : wire;
        if (element is IrArrayType or IrDictionaryType || element is IrModelReference && !typeMapper.IsBackedEnum(element))
            throw new NotSupportedException($"Path parameter '{parameter.OriginalName}' requires a scalar or an array of scalars.");
        var value = Variable(parameter.Name);
        ExpressionNode encoded;
        if (wire is IrArrayType)
        {
            var separator = parameter.Explode == true && prefix.Length > 0 ? prefix : ",";
            var items = GuzzleClientAstBuilder.AllocateLocal("valioPathItems", occupied);
            var item = GuzzleClientAstBuilder.AllocateLocal("valioPathItem", occupied);
            var text = Call(@"\rawurlencode", WireText(Variable(item.Name), element, typeMapper));
            if (separator == ".")
                text = Call(@"\str_replace", String("."), String("%2E"), text);
            preparation.Add(new VariableDeclarationStatementNode(items, initializer: Call("array")));
            preparation.Add(new ForEachStatementNode(item, value, new BlockNode([
                new ExpressionStatementNode(Call(@"\array_push", Variable(items.Name), text))
            ])));
            encoded = Call(@"\implode", String(separator), Variable(items.Name));
        }
        else
            encoded = wire is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long }
                ? value : Call(@"\rawurlencode", WireText(value, wire, typeMapper));
        return prefix.Length == 0 ? encoded : new InterpolatedStringExpressionNode([String(prefix), encoded]);
    }

    /// <summary>Builds assignments for supplied parameters and media, preserving omitted optional arguments.</summary>
    /// <param name="operation">The operation describing the wire parameters and request body.</param>
    /// <param name="typeMapper">The resolver for named aliases and enums.</param>
    /// <param name="optionsName">The local variable holding the native request options.</param>
    /// <param name="bodyName">The body argument name when a body exists.</param>
    /// <param name="bodyPosition">The one-based body argument position after grouping required arguments.</param>
    /// <returns>The statements preparing the Guzzle options, or an empty list for a request without options.</returns>
    internal static IReadOnlyList<StatementNode> BuildOptions(
        IrOperation operation,
        PhpIrTypeMapper typeMapper,
        IdentifierNode optionsName,
        string? bodyName,
        int bodyPosition)
    {
        var options = Variable(optionsName.Name);
        var statements = new List<StatementNode>();
        foreach (var parameter in operation.QueryParameters)
            AddParameter(statements, options, "query", parameter, typeMapper);
        foreach (var parameter in operation.HeaderParameters)
            AddParameter(statements, options, "headers", parameter, typeMapper);
        if (operation.RequestBody is { IsMultipartFormData: false } body)
        {
            var value = Variable(bodyName!);
            var writes = BuildContentOptions(options, value, body, typeMapper);
            if (body.IsRequired)
                statements.AddRange(writes);
            else
            {
                var present = body.IsJson && CanCarryNull(typeMapper.MapType(body.Type))
                    ? new BinaryExpressionNode(Call(@"\func_num_args"), BinaryOperator.GreaterThanOrEqual,
                        new LiteralExpressionNode(bodyPosition, LiteralKind.Number))
                    : IsPresent(value);
                statements.Add(new IfStatementNode(present, new BlockNode(writes)));
            }
        }

        if (statements.Count > 0)
            statements.Insert(0, new VariableDeclarationStatementNode(optionsName, initializer: Call("array")));
        return statements;
    }

    /// <summary>Writes a native Guzzle query or header entry using its OpenAPI wire name.</summary>
    /// <param name="statements">The list receiving parameter preparation.</param>
    /// <param name="options">The native request options variable.</param>
    /// <param name="location">The Guzzle options key for these parameters.</param>
    /// <param name="parameter">The declared OpenAPI parameter.</param>
    /// <param name="typeMapper">The resolver for named aliases and enums.</param>
    private static void AddParameter(
        List<StatementNode> statements,
        ExpressionNode options,
        string location,
        IrParameter parameter,
        PhpIrTypeMapper typeMapper)
    {
        var value = Variable(parameter.Name);
        var wire = typeMapper.ResolveWireType(parameter.Type);
        var serialized = wire is IrArrayType or IrDictionaryType ? value : WireText(value, wire, typeMapper);
        var assignment = Assign(Index(Index(options, location), parameter.OriginalName), serialized);
        var optional = !parameter.IsRequired || parameter.Type is IrOptionalType;
        statements.Add(optional || CanCarryNull(typeMapper.MapType(parameter.Type))
            ? new IfStatementNode(IsPresent(value), new BlockNode([assignment]))
            : assignment);
    }

    /// <summary>Writes the body and its header using Guzzle's native stream or form handling.</summary>
    /// <param name="options">The native request options variable.</param>
    /// <param name="value">The argument holding the request body.</param>
    /// <param name="body">The request media declaration.</param>
    /// <param name="typeMapper">The resolver for named aliases and enums.</param>
    /// <returns>The assignments made when the body is supplied.</returns>
    private static IReadOnlyList<StatementNode> BuildContentOptions(
        ExpressionNode options,
        ExpressionNode value,
        IrRequestBody body,
        PhpIrTypeMapper typeMapper)
    {
        var wire = typeMapper.ResolveWireType(body.Type);
        var contentType = body.ContentType;
        if (string.IsNullOrWhiteSpace(contentType))
            contentType = "application/json";
        var contentOption = "body";
        ExpressionNode content;
        if (body.IsJson)
            content = EncodeJson(value);
        else if (body.IsFormUrlEncoded)
        {
            contentOption = "form_params";
            content = new CastExpressionNode(new SimpleTypeNode(new IdentifierNode("array")), value);
        }
        else if (wire is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File })
            content = Call(@"\GuzzleHttp\Psr7\Utils::tryFopen",
                new CallExpressionNode(new MemberAccessExpressionNode(value, new IdentifierNode("getPathname"))), String("rb"));
        else
            content = WireText(value, wire, typeMapper);
        return [
            Assign(Index(options, contentOption), content),
            Assign(Index(Index(options, "headers"), "Content-Type"), String(contentType))
        ];
    }

    /// <summary>Formats the scalar wire value used by path, header, query and textual body options.</summary>
    /// <param name="value">The PHP argument expression.</param>
    /// <param name="wire">The underlying schema with presence and alias layers removed.</param>
    /// <param name="typeMapper">The resolver for generated backing enums.</param>
    /// <returns>The scalar value expressed as an HTTP string.</returns>
    private static ExpressionNode WireText(ExpressionNode value, IrType wire, PhpIrTypeMapper typeMapper)
    {
        if (typeMapper.IsBackedEnum(wire))
            value = new MemberAccessExpressionNode(value, new IdentifierNode("value"));
        if (wire is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean })
            return new ConditionalExpressionNode(value, String("true"), String("false"));
        if (wire is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Number })
            return EncodeJson(value);
        if (wire is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Date or IrPrimitiveKind.DateTime or IrPrimitiveKind.Time } clock)
        {
            var format = clock.PrimitiveKind switch
            {
                IrPrimitiveKind.Date => "Y-m-d",
                IrPrimitiveKind.Time => "H:i:s.uP",
                _ => "Y-m-d\\TH:i:s.uP"
            };
            return new CallExpressionNode(new MemberAccessExpressionNode(value, new IdentifierNode("format")), [String(format)]);
        }
        return new CastExpressionNode(new SimpleTypeNode(new IdentifierNode("string")), value);
    }

    /// <summary>Encodes JSON values and numbers without depending on PHP's string-cast float precision.</summary>
    /// <param name="value">The value being serialized on the wire.</param>
    /// <returns>A call that throws the native PHP exception on encoding failure.</returns>
    private static CallExpressionNode EncodeJson(ExpressionNode value) =>
        Call(@"\json_encode", value, new IdentifierExpressionNode(new IdentifierNode(@"\JSON_THROW_ON_ERROR")));

    /// <summary>Checks whether the rendered parameter can receive an explicit JSON null value.</summary>
    /// <param name="type">The native PHP parameter type.</param>
    /// <returns>Whether null can be provided independently of argument omission.</returns>
    internal static bool CanCarryNull(TypeNode type) => type switch
    {
        NullableTypeNode => true,
        SimpleTypeNode simple => simple.Name.Name is "mixed" or "null",
        UnionTypeNode union => union.Types.Any(CanCarryNull),
        _ => false
    };

    /// <summary>Builds a strict comparison against null for optional argument guards.</summary>
    /// <param name="value">The potentially omitted argument.</param>
    /// <returns>A condition that preserves false, zero, and empty values.</returns>
    private static BinaryExpressionNode IsPresent(ExpressionNode value) =>
        new(value, BinaryOperator.NotEqual, new LiteralExpressionNode(null, LiteralKind.Null));

    /// <summary>Builds one assignment to a Guzzle options entry.</summary>
    /// <param name="target">The writable options index.</param>
    /// <param name="value">The serialized value.</param>
    /// <returns>The assignment statement.</returns>
    private static StatementNode Assign(ExpressionNode target, ExpressionNode value) =>
        new ExpressionStatementNode(new BinaryExpressionNode(target, BinaryOperator.Assign, value));

    /// <summary>Builds an associative array access.</summary>
    /// <param name="value">The array expression.</param>
    /// <param name="index">The literal key.</param>
    /// <returns>The selected entry expression.</returns>
    private static IndexAccessExpressionNode Index(ExpressionNode value, string index) => new(value, String(index));

    /// <summary>Builds a call to a PHP function or static method.</summary>
    /// <param name="target">The callable name.</param>
    /// <param name="arguments">The arguments of the call.</param>
    /// <returns>The function call expression.</returns>
    private static CallExpressionNode Call(string target, params ExpressionNode[] arguments) =>
        new(new IdentifierExpressionNode(new IdentifierNode(target)), arguments);

    /// <summary>Builds a reference to a PHP variable.</summary>
    /// <param name="name">The variable name without its dollar sign.</param>
    /// <returns>The PHP variable expression.</returns>
    internal static IdentifierExpressionNode Variable(string name) => new(new IdentifierNode("$" + name));

    /// <summary>Builds a PHP string literal.</summary>
    /// <param name="value">The raw string value.</param>
    /// <returns>The literal expression.</returns>
    private static LiteralExpressionNode String(string value) => new(value, LiteralKind.String);
}
