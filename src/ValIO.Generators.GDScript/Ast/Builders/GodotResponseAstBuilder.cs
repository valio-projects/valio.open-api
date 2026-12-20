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

/// <summary>Exposes an operation's decoded success value alongside its complete transport response.</summary>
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
        var successes = GodotResponseSelection.Successes(operation).ToArray();
        var type = SelectPayload(successes.Select(item => item.Response), members);
        var mixed = type is SimpleTypeNode { Name.Name: "Variant" };
        var readers = BuildReaders(operation, members, mixed).ToArray();
        members.Add(new PropertyDeclarationNode(new("response"), TypeOf("Transport.Response"),
            documentation: new CommentNode("Complete transport response, including error payloads.")));
        var body = new List<StatementNode> { Assign(Id("response"), source) };
        foreach (var (name, fieldType, description) in TransportFields)
        {
            members.Add(new PropertyDeclarationNode(new(name), TypeOf(fieldType), documentation: new CommentNode(description)));
            body.Add(Assign(Id(name), Member(source, name)));
        }

        members.Add(new PropertyDeclarationNode(new("has_data"), TypeOf("bool"), defaultValue: Bool(false),
            documentation: new CommentNode("True for a declared non-null success value, including false and zero.")));
        members.Add(new PropertyDeclarationNode(new("data"), type,
            documentation: new CommentNode("Decoded success value. Check has_data before reading it.")));
        if (successes.Any(item => HasBody(item.Response)))
        {
            body.Add(Guard(Not(Member(source, "ok"))));
            body.Add(Guard(new BinaryExpressionNode(Member(source, "data"), BinaryOperator.Equal, Null())));
            foreach (var (response, status) in successes)
            {
                var read = ReadPayload(response, source);
                if (status is null)
                    body.AddRange(read);
                else
                    body.Add(new IfStatementNode(new BinaryExpressionNode(Member(source, "status"), BinaryOperator.Equal, Num(status.Value)),
                        new BlockNode([.. read, new ReturnStatementNode()])));
            }
        }

        members.Add(new MethodDeclarationNode(new("_init"), TypeOf("void"),
            [new ParameterDeclarationNode(new("source"), TypeOf("Transport.Response"))], new BlockNode(body),
            documentation: new CommentNode("Wraps the client result without decoding the response a second time.")));
        members.AddRange(readers);
        var descriptionText = GodotOperationDocumentation.Describe(operation) + "\n" + GodotOperationDocumentation.Responses(operation);
        return new GDScriptFileNode(members, documentation: new CommentNode(descriptionText.TrimEnd()));
    }

    /// <summary>Reads one matched success body without coercing error payloads or empty representations.</summary>
    /// <param name="response">The exact declaration or fallback selected for this status.</param>
    /// <param name="source">The incoming transport response.</param>
    /// <returns>Statements exposing only the payload previously validated by the direct client.</returns>
    private static IEnumerable<StatementNode> ReadPayload(IrResponse response, ExpressionNode source)
    {
        if (!HasBody(response))
            yield break;

        var data = Member(source, "data");
        var media = GodotResponseSelection.MediaTypes(response);
        if (media.Count > 0 && !media.Any(GodotResponseSelection.IsJson))
            yield return Guard(Not(Is(data, "PackedByteArray")));
        yield return Assign(Id("data"), data);
        yield return Assign(Id("has_data"), Bool(true));
    }

    /// <summary>Builds typed readers for heterogeneous successes and errors without replacing error payloads.</summary>
    /// <param name="operation">The operation declaring the individual status contracts.</param>
    /// <param name="imports">Imports shared by success and error types.</param>
    /// <param name="mixed">Whether success payloads cannot share a static type.</param>
    /// <returns>One typed reader per reachable JSON object declaration.</returns>
    private IEnumerable<MethodDeclarationNode> BuildReaders(IrOperation operation, List<DeclarationNode> imports, bool mixed)
    {
        if (!context.Configuration.GenerateModels)
            yield break;

        foreach (var response in operation.Responses)
        {
            var success = mixed && GodotResponseSelection.Successes(operation).Any(item => ReferenceEquals(item.Response, response));
            var errors = GodotResponseSelection.ErrorRange(operation, response);
            if (!success && errors is null)
                continue;
            if (GodotResponseSelection.JsonType(response) is not { } schema ||
                IrTypeQueries.UnwrapNullableOptional(schema) is not IrModelReference reference ||
                !document.ModelsByName.TryGetValue(reference.ModelName, out var model) || model.ScalarType is not null)
                continue;

            var alias = Import(model, imports);
            var data = Member(Id("response"), "data");
            var statements = new List<StatementNode>();
            if (success)
            {
                // A default declaration may serve both the success and error paths.
                var read = new List<StatementNode>();
                if (int.TryParse(response.StatusCode, out var status))
                    read.Add(RejectStatus(BinaryOperator.NotEqual, status));
                else
                    foreach (var exact in GodotResponseSelection.Overrides(operation, 200, 299))
                        read.Add(RejectStatus(BinaryOperator.Equal, exact));
                read.Add(Guard(Not(Is(data, alias.Identifier.Name)), Null()));
                read.Add(new ReturnStatementNode(data));
                statements.Add(new IfStatementNode(Id("ok"), new BlockNode(read)));
            }

            if (errors is { } range)
                statements.AddRange(ReadError(operation, range, data, alias));
            else
                statements.Add(new ReturnStatementNode(Null()));
            yield return new MethodDeclarationNode(new($"as_http_{response.StatusCode.ToLowerInvariant()}"), new SimpleTypeNode(alias.Identifier),
                body: new BlockNode(statements), documentation: new CommentNode(
                    $"Reads HTTP {response.StatusCode} as {model.Name}. Returns null for a different status or invalid data. {response.Description}".TrimEnd()));
        }
    }

    /// <summary>Rejects unrelated statuses before parsing a matching error with the call's diagnostics.</summary>
    /// <param name="operation">The operation declaring the error interval and any exact overrides.</param>
    /// <param name="range">The inclusive interval served by this reader.</param>
    /// <param name="data">The unmodified transport payload.</param>
    /// <param name="alias">The imported model script.</param>
    /// <returns>Individual status guards and a call to the model's validated factory.</returns>
    private static IEnumerable<StatementNode> ReadError(IrOperation operation, (int First, int Last) range,
        ExpressionNode data, ExpressionNode alias)
    {
        if (range.First == range.Last)
        {
            yield return RejectStatus(BinaryOperator.NotEqual, range.First);
        }
        else
        {
            yield return RejectStatus(BinaryOperator.LessThan, range.First);
            yield return RejectStatus(BinaryOperator.GreaterThan, range.Last);
            foreach (var exact in GodotResponseSelection.Overrides(operation, range.First, range.Last))
                yield return RejectStatus(BinaryOperator.Equal, exact);
        }

        // A malformed wire payload or a previous call to this reader already reported the failure.
        yield return Guard(Not(Member(Id("validation"), "ok")), Null());
        yield return new ReturnStatementNode(Invoke(alias, "from_dict", data, Id("validation"), Str("response.body")));
    }

    /// <summary>Skips a typed reader without reporting errors for unrelated statuses.</summary>
    /// <param name="comparison">The comparison identifying a status outside the reader's scope.</param>
    /// <param name="code">The exact status or interval boundary.</param>
    /// <returns>A guard returning null for a nonmatching status.</returns>
    private static IfStatementNode RejectStatus(BinaryOperator comparison, int code) =>
        Guard(new BinaryExpressionNode(Id("status"), comparison, Num(code)), Null());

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

    /// <summary>Chooses a shared type when all success payloads agree.</summary>
    /// <param name="successes">The reachable success declarations in dispatch order.</param>
    /// <param name="imports">The script declarations to receive any model preloads.</param>
    /// <returns>The narrowest safe hint for the success data field.</returns>
    private TypeNode SelectPayload(IEnumerable<IrResponse> successes, List<DeclarationNode> imports)
    {
        var schemas = new List<IrType?>();
        var binary = false;
        foreach (var response in successes.Where(HasBody))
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

        // The presence guard removes outer nullability. Collection elements retain their declared nullability.
        var value = IrTypeQueries.UnwrapNullableOptional(schema);
        if (value is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void } ||
            schemas.Any(other => other is null || !IrTypeComparer.AreSemanticallyEqual(value,
                IrTypeQueries.UnwrapNullableOptional(other), ignorePresence: false)) ||
            !context.Configuration.GenerateModels && typeMapper.GetImportTarget(value) is not null)
            return TypeOf("Variant");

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
