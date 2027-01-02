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
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Exposes an operation's typed success and error values alongside the original transport response.</summary>
/// <param name="naming">The naming rules used by the client and model scripts.</param>
/// <param name="typeMapper">The shared mapper used to discover model references.</param>
/// <param name="context">The active model generation settings.</param>
/// <param name="document">The schema index after composition planning.</param>
internal sealed class GodotResponseAstBuilder(
    INamingConverter naming, GDScriptIrTypeMapper typeMapper, GenerationContext context, IrDocumentContext document)
{
    /// <summary>Describes the transport fields copied unchanged into each response snapshot.</summary>
    private static readonly (string Name, string Type, string Description)[] TransportFields =
    [
        ("ok", "bool", "True when the request and response decoding succeeded."),
        ("status", "int", "HTTP status code, or zero when no HTTP response was received."),
        ("duration_ms", "int", "Elapsed transport time in milliseconds, including middleware and network I/O."),
        ("error", "String", "Error code, empty on success."),
        ("validation", "Transport.Validation", "Structural diagnostics from the transport and generated readers."),
        ("raw", "PackedByteArray", "Original response bytes before decoding."),
        ("headers", "PackedStringArray", "Response headers in wire order, including repeated names.")
    ];

    /// <summary>Builds a script for one operation without importing its client or request script.</summary>
    /// <param name="operation">The operation declaring the success and error representations.</param>
    /// <param name="transportPath">The same transport resource used by the generated client.</param>
    /// <returns>A standalone response script initialized from an already decoded transport result.</returns>
    public GDScriptFileNode BuildFile(IrOperation operation, string transportPath)
    {
        var source = Id("source");
        var members = new List<DeclarationNode> { Preload("Transport", transportPath) };
        var successes = GodotResponseSelection.Successes(operation).Select(item => item.Response).ToArray();
        var errors = operation.Responses.Where(item => GodotResponseSelection.ErrorRanges(operation, item).Any()).ToArray();
        var cases = successes.Concat(errors).DistinctBy(item => item.StatusCode, StringComparer.OrdinalIgnoreCase).ToArray();
        var successType = SelectPayload(successes, members);
        var errorType = SelectPayload(errors, members, preserveNull: true);
        var readers = BuildReaders(cases, successes, errors, members, successType, errorType).ToArray();
        members.Add(GodotResponseStatusAstBuilder.Declaration(cases));
        members.Add(new PropertyDeclarationNode(new("status_case"), TypeOf("Status"),
            defaultValue: GodotResponseStatusAstBuilder.Case(null),
            documentation: new CommentNode("Matched declaration for use with match. Exact codes take precedence over ranges and default.")));
        members.Add(new PropertyDeclarationNode(new("response"), TypeOf("Transport.Response"),
            documentation: new CommentNode("Complete transport response. On HTTP errors response.data retains the original payload.")));
        var body = new List<StatementNode> { Assign(Id("response"), source) };
        foreach (var (name, fieldType, description) in TransportFields)
        {
            members.Add(new PropertyDeclarationNode(new(name), TypeOf(fieldType), documentation: new CommentNode(description)));
            body.Add(Assign(Id(name), Member(source, name)));
        }

        if (cases.Length > 0)
        {
            members.Add(GodotResponseStatusAstBuilder.Selector(cases));
            body.Add(Assign(Id("status_case"), Call("_select_status", Id("status"))));
        }

        members.Add(new PropertyDeclarationNode(new("has_data"), TypeOf("bool"), defaultValue: Bool(false),
            documentation: new CommentNode("True for a declared non-null success value, including false and zero.")));
        members.Add(new PropertyDeclarationNode(new("data"), successType,
            documentation: new CommentNode("Decoded success value. Check has_data before reading it.")));
        members.Add(new PropertyDeclarationNode(new("has_error_data"), TypeOf("bool"), defaultValue: Bool(false),
            documentation: new CommentNode("True for a decoded HTTP error body, including a declared JSON null.")));
        members.Add(new PropertyDeclarationNode(new("error_data"), errorType,
            documentation: new CommentNode("Decoded HTTP error value. Check has_error_data before reading it.")));
        var head = operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        if (!head)
            foreach (var status in cases.Where(HasBody).SelectMany(GodotResponseSelection.BodylessMatches).Distinct())
                body.Add(Guard(new BinaryExpressionNode(Id("status"), BinaryOperator.Equal, Num(status))));
        if (!head && errors.Any(HasBody))
        {
            body.Add(Assign(Id("has_error_data"), Member(source, "has_error_data")));
            body.Add(new IfStatementNode(Id("has_error_data"), new BlockNode([
                Assign(Id("error_data"), Member(source, "error_data")),
                new ReturnStatementNode()
            ])));
        }

        if (!head && successes.Any(HasBody))
        {
            body.Add(Guard(Not(Member(source, "ok"))));
            body.Add(Guard(new BinaryExpressionNode(Member(source, "data"), BinaryOperator.Equal, Null())));
            body.Add(Guard(Matches(null)));
            foreach (var empty in successes.Where(item => !HasBody(item)))
                body.Add(Guard(Matches(empty)));
            body.Add(Assign(Id("data"), Member(source, "data")));
            body.Add(Assign(Id("has_data"), Bool(true)));
        }

        members.Add(new MethodDeclarationNode(new("_init"), TypeOf("void"),
            [new ParameterDeclarationNode(new("source"), TypeOf("Transport.Response"))], new BlockNode(body),
            documentation: new CommentNode("Wraps the client result without decoding the response a second time.")));
        members.AddRange(readers);
        var descriptionText = GodotOperationDocumentation.Describe(operation) + "\n" + GodotOperationDocumentation.Responses(operation);
        return new GDScriptFileNode(members, documentation: new CommentNode(descriptionText.TrimEnd()));
    }

    /// <summary>Exposes typed accessors for errors and heterogeneous successes using only previously decoded values.</summary>
    /// <param name="cases">Reachable status declarations in the operation.</param>
    /// <param name="successes">The declarations used for successful calls.</param>
    /// <param name="errors">The declarations used for HTTP errors.</param>
    /// <param name="imports">Imports shared by success and error types.</param>
    /// <param name="successType">The operation-wide success data type.</param>
    /// <param name="errorType">The operation-wide error data type.</param>
    /// <returns>One reader per applicable declaration, including shared default responses.</returns>
    private IEnumerable<MethodDeclarationNode> BuildReaders(IReadOnlyList<IrResponse> cases, IrResponse[] successes,
        IrResponse[] errors, List<DeclarationNode> imports, TypeNode successType, TypeNode errorType)
    {
        foreach (var response in cases.Where(HasBody))
        {
            var success = successes.Contains(response);
            var error = errors.Contains(response);
            if (!error && !IsVariant(successType))
                continue;

            var type = SelectPayload([response], imports);
            var initial = Fallback(type);
            ExpressionNode fallback = initial is null ? Null() : Id("fallback");
            ParameterDeclarationNode[] parameters = initial is null ? [] : [new(new("fallback"), type, defaultValue: initial)];
            var statements = new List<StatementNode>
            {
                Guard(new BinaryExpressionNode(Id("status_case"), BinaryOperator.NotEqual, GodotResponseStatusAstBuilder.Case(response)), fallback)
            };
            if (success && error)
            {
                // A default response may cover both unlisted successes and unlisted errors.
                statements.Add(new IfStatementNode(Id("has_data"), new BlockNode([new ReturnStatementNode(Id("data"))])));
            }

            var payload = Id(error ? "error_data" : "data");
            statements.Add(Guard(Not(Id(error ? "has_error_data" : "has_data")), fallback));
            if (error && initial is not null && IsVariant(errorType))
                statements.Add(Guard(new BinaryExpressionNode(payload, BinaryOperator.Equal, Null()), fallback));
            statements.Add(new ReturnStatementNode(payload));
            var missing = initial is null ? "null" : "fallback";
            yield return new MethodDeclarationNode(new($"as_http_{response.StatusCode.ToLowerInvariant()}"), type,
                parameters, new BlockNode(statements), documentation: new CommentNode(
                    $"Reads the decoded HTTP {response.StatusCode} body. Returns {missing} if absent or unmatched. {response.Description}".TrimEnd()));
        }
    }

    /// <summary>Supplies a typed default for value types that cannot return null in GDScript.</summary>
    /// <param name="type">The result type of a status accessor.</param>
    /// <returns>The fallback initializer, or no parameter for nullable references and variants.</returns>
    private static ExpressionNode? Fallback(TypeNode type) => type switch
    {
        ArrayTypeNode => new GDScriptArrayExpressionNode(),
        DictionaryTypeNode => new GDScriptDictionaryExpressionNode(),
        SimpleTypeNode { Name.Name: "bool" } => Bool(false),
        SimpleTypeNode { Name.Name: "int" or "float" } => Num(0),
        SimpleTypeNode { Name.Name: "String" } => Str(""),
        SimpleTypeNode { Name.Name: "PackedByteArray" or "Array" or "Dictionary" } named => Call(named.Name.Name),
        _ => null
    };

    /// <summary>Identifies a slot where heterogeneous or nullable values are stored without coercion.</summary>
    /// <param name="type">The aggregate response field type.</param>
    /// <returns>True when the field is a Variant.</returns>
    private static bool IsVariant(TypeNode type) => type is SimpleTypeNode { Name.Name: "Variant" };

    /// <summary>Compares a resolved declaration with the expected status case.</summary>
    /// <param name="response">The expected declaration, or null for an undeclared status.</param>
    /// <returns>An equality test with no additional status dispatch.</returns>
    private static BinaryExpressionNode Matches(IrResponse? response) =>
        new(Id("status_case"), BinaryOperator.Equal, GodotResponseStatusAstBuilder.Case(response));

    /// <summary>Places each rejection on its own line for source-level debugging.</summary>
    /// <param name="condition">The single reason to stop processing.</param>
    /// <param name="result">The value returned, omitted in the constructor.</param>
    /// <returns>An early return statement guarded by the supplied condition.</returns>
    private static IfStatementNode Guard(ExpressionNode condition, ExpressionNode? result = null) =>
        new(condition, new BlockNode([new ReturnStatementNode(result)]));

    /// <summary>Negates a single status or shape check.</summary>
    /// <param name="value">The condition to negate.</param>
    /// <returns>The negated condition.</returns>
    private static UnaryExpressionNode Not(ExpressionNode value) => new(UnaryOperator.LogicalNot, value);

    /// <summary>Detects bodyless responses that must still override a wildcard payload declaration.</summary>
    /// <param name="response">The selected HTTP declaration.</param>
    /// <returns>Whether a body is declared for the status.</returns>
    private static bool HasBody(IrResponse response) =>
        response.ContentTypes.Count > 0 || response.MediaTypes.Count > 0 ||
        response.Type is not (null or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void });

    /// <summary>Chooses a shared type when the payload schemas agree.</summary>
    /// <param name="responses">The declarations that can populate this field.</param>
    /// <param name="imports">The script declarations to receive any model preloads.</param>
    /// <param name="preserveNull">Whether this field must retain a decoded JSON null.</param>
    /// <returns>The narrowest safe type hint for the payload.</returns>
    private TypeNode SelectPayload(IEnumerable<IrResponse> responses, List<DeclarationNode> imports, bool preserveNull = false)
    {
        var schemas = new List<IrType?>();
        var binary = false;
        foreach (var response in responses.Where(HasBody))
        {
            var media = GodotResponseSelection.MediaTypes(response);
            binary |= media.Any(name => !GodotResponseSelection.IsJson(name));
            if (response.MediaTypes.Count > 1)
                schemas.AddRange(response.MediaTypes.Where(item => GodotResponseSelection.IsJson(item.Name)).Select(item => item.Type));
            else if (media.Count == 0 || media.Any(GodotResponseSelection.IsJson))
                schemas.Add(GodotResponseSelection.JsonType(response));
        }

        if (binary && schemas.Count == 0)
            return TypeOf("PackedByteArray");
        if (binary || schemas.FirstOrDefault() is not { } schema)
            return TypeOf("Variant");

        // Compare payload shapes separately from root nullability. Collection elements retain their nullability.
        var value = IrTypeQueries.UnwrapNullableOptional(schema);
        if (value is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void } ||
            schemas.Any(other => other is null || !IrTypeComparer.AreSemanticallyEqual(value,
                IrTypeQueries.UnwrapNullableOptional(other), ignorePresence: false)) ||
            !context.Configuration.GenerateModels && typeMapper.GetImportTarget(value) is not null)
            return TypeOf("Variant");

        if (preserveNull && schemas.FirstOrDefault(item => item is IrNullableType) is { } nullable)
            value = nullable;
        return GDScriptIrTypeMapper.MapValueType(value, document, model => Import(model, imports));
    }

    /// <summary>Resolves model scripts relative to the operation directory to keep the export relocatable.</summary>
    /// <param name="model">The model referenced by the shared success type.</param>
    /// <param name="imports">The declarations preceding the response fields.</param>
    /// <returns>The script alias for the data field or collection element.</returns>
    private IdentifierExpressionNode Import(IrModel model, List<DeclarationNode> imports)
    {
        var alias = "Model" + naming.SanitizeIdentifier(model.Name);
        if (!imports.Any(member => member.Name.Name == alias))
            imports.Add(Preload(alias, "../../" + GDScriptNames.ModelPath(naming, model)));
        return Id(alias);
    }
}
