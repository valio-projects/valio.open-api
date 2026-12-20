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
        var (type, condition) = SelectPayload(operation, source, members);
        var readers = BuildReaders(operation, members, type is SimpleTypeNode { Name.Name: "Variant" }).ToArray();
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
        if (condition is not null)
        {
            var data = Member(source, "data");
            var present = new BinaryExpressionNode(data, BinaryOperator.NotEqual, Null());
            body.Add(new IfStatementNode(new BinaryExpressionNode(condition, BinaryOperator.LogicalAnd, present),
                new BlockNode([Assign(Id("data"), data), Assign(Id("has_data"), Bool(true))])));
        }

        members.Add(new MethodDeclarationNode(new("_init"), TypeOf("void"),
            [new ParameterDeclarationNode(new("source"), TypeOf("Transport.Response"))], new BlockNode(body),
            documentation: new CommentNode("Wraps the client result without decoding the response a second time.")));
        members.AddRange(readers);
        var descriptionText = GodotOperationDocumentation.Describe(operation) + "\n" + GodotOperationDocumentation.Responses(operation);
        return new GDScriptFileNode(members, documentation: new CommentNode(descriptionText.TrimEnd()));
    }

    /// <summary>Builds typed readers for heterogeneous successes and errors without overwriting the original error payload.</summary>
    /// <param name="operation">The operation declaring the individual status contracts.</param>
    /// <param name="imports">Imports shared by success and error types.</param>
    /// <param name="mixed">Whether success payloads cannot share a static type.</param>
    /// <returns>One typed reader per matching JSON object declaration.</returns>
    private IEnumerable<MethodDeclarationNode> BuildReaders(IrOperation operation, List<DeclarationNode> imports, bool mixed)
    {
        if (!context.Configuration.GenerateModels)
            yield break;

        foreach (var response in operation.Responses)
        {
            var source = Id("response");
            var success = mixed ? GodotResponseSelection.Condition(operation, response, source) : null;
            var error = GodotResponseSelection.ErrorCondition(operation, response);
            if (success is null && error is null || GodotResponseSelection.JsonType(response) is not { } schema ||
                IrTypeQueries.UnwrapNullableOptional(schema) is not IrModelReference reference ||
                !document.ModelsByName.TryGetValue(reference.ModelName, out var model) || model.ScalarType is not null)
                continue;

            var alias = Import(model, imports);
            var data = Member(source, "data");
            var statements = new List<StatementNode>();
            if (success is not null)
                statements.Add(new IfStatementNode(new BinaryExpressionNode(success, BinaryOperator.LogicalAnd,
                    Is(data, alias.Identifier.Name)), new BlockNode([new ReturnStatementNode(data)])));
            if (error is not null)
            {
                var guard = model.Composition is null
                    ? new BinaryExpressionNode(error, BinaryOperator.LogicalAnd, Is(data, "Dictionary"))
                    : error;
                statements.Add(new IfStatementNode(guard, new BlockNode([new ReturnStatementNode(Invoke(alias, "from_dict", data))])));
            }
            statements.Add(new ReturnStatementNode(Null()));
            yield return new MethodDeclarationNode(new($"as_http_{response.StatusCode.ToLowerInvariant()}"), new SimpleTypeNode(alias.Identifier),
                body: new BlockNode(statements), documentation: new CommentNode(
                    $"Reads HTTP {response.StatusCode} as {model.Name}. Returns null for a different status or invalid data. {response.Description}".TrimEnd()));
        }
    }

    /// <summary>Combines the success status guards and chooses a shared type when all payloads agree.</summary>
    /// <param name="operation">The source status codes and media declarations.</param>
    /// <param name="source">The incoming transport response.</param>
    /// <param name="imports">The script declarations to receive any model preloads.</param>
    /// <returns>The data hint and a guard restricted to declared successes with a body.</returns>
    private (TypeNode Type, ExpressionNode? Condition) SelectPayload(
        IrOperation operation, ExpressionNode source, List<DeclarationNode> imports)
    {
        ExpressionNode? condition = null;
        var schemas = new List<IrType?>();
        var binary = false;
        foreach (var response in operation.Responses)
        {
            if (GodotResponseSelection.Condition(operation, response, source) is not { } match)
                continue;

            var media = response.ContentTypes.Count > 0
                ? response.ContentTypes
                : response.MediaTypes.Select(item => item.Name).ToArray();
            if (media.Count == 0 && response.Type is null or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void })
                continue;

            condition = condition is null ? match : new BinaryExpressionNode(condition, BinaryOperator.LogicalOr, match);
            binary |= media.Any(name => !GodotResponseSelection.IsJson(name));
            if (response.MediaTypes.Count > 1)
                schemas.AddRange(response.MediaTypes.Where(item => GodotResponseSelection.IsJson(item.Name)).Select(item => item.Type));
            else if (media.Count == 0 || media.Any(GodotResponseSelection.IsJson))
                schemas.Add(GodotResponseSelection.JsonType(response));
        }

        if (binary && schemas.Count == 0 && condition is not null)
        {
            var bytes = Is(Member(source, "data"), "PackedByteArray");
            return (TypeOf("PackedByteArray"), new BinaryExpressionNode(condition, BinaryOperator.LogicalAnd, bytes));
        }

        if (binary || schemas.FirstOrDefault() is not { } schema)
            return (TypeOf("Variant"), condition);

        // The presence guard removes outer nullability. Collection elements retain their declared nullability.
        var value = IrTypeQueries.UnwrapNullableOptional(schema);
        if (value is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void } ||
            schemas.Any(other => other is null || !IrTypeComparer.AreSemanticallyEqual(value,
                IrTypeQueries.UnwrapNullableOptional(other), ignorePresence: false)) ||
            !context.Configuration.GenerateModels && typeMapper.GetImportTarget(value) is not null)
            return (TypeOf("Variant"), condition);

        var type = GDScriptIrTypeMapper.MapValueType(value, document, model => Import(model, imports));
        return (type, condition);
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
