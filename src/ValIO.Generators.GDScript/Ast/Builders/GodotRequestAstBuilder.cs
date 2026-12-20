using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Builds operation-local request resources and delegates their execution to the existing HTTP methods.</summary>
/// <param name="naming">The naming rules used by the client and the model scripts.</param>
/// <param name="typeMapper">The built-in type mapper used when no model files are emitted.</param>
/// <param name="context">The active model generation settings.</param>
/// <param name="document">The schema index after composition planning.</param>
internal sealed class GodotRequestAstBuilder(
    INamingConverter naming, GDScriptIrTypeMapper typeMapper, GenerationContext context, IrDocumentContext document)
{
    /// <summary>Emits one root request and only the parameter groups that appear in the operation.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="arguments">Bound arguments in public call order.</param>
    /// <returns>Script names and syntax trees local to the operation directory.</returns>
    public Dictionary<string, GDScriptFileNode> BuildFiles(IrOperation operation, IReadOnlyList<GodotArgument> arguments)
    {
        var files = new Dictionary<string, GDScriptFileNode>(StringComparer.Ordinal);
        var imports = new List<DeclarationNode>();
        var members = new List<DeclarationNode>();
        foreach (var group in arguments.Where(a => a.Parameter is not null).GroupBy(a => a.Group))
        {
            var alias = naming.ToPascalCase(group.Key);
            var file = group.Key + ".gd";
            imports.Add(Preload(alias, file));
            members.Add(new PropertyDeclarationNode(new(group.Key), TypeOf(alias), defaultValue: Invoke(Id(alias), "new"),
                documentation: new CommentNode($"{alias} parameters for {operation.HttpMethod} {operation.Path}.")));
            files.Add(file, BuildFields(operation, group, $"{alias} parameters for {operation.HttpMethod} {operation.Path}."));
        }

        var body = arguments.Where(argument => argument.Parameter is null);
        files.Add("request.gd", BuildFields(operation, body, GodotOperationDocumentation.Describe(operation), imports, members));
        return files;
    }

    /// <summary>Builds a typed request overload with no duplicate URL, body or response serialization.</summary>
    /// <param name="name">The direct HTTP method to call.</param>
    /// <param name="wrapper">The unique request method name.</param>
    /// <param name="requestType">The request script alias.</param>
    /// <param name="responseType">The response script alias.</param>
    /// <param name="operation">The source operation supplying editor documentation.</param>
    /// <param name="arguments">Bound arguments in public call order.</param>
    /// <returns>The coroutine accepting a request and returning its typed response.</returns>
    public static MethodDeclarationNode BuildMethod(string name, string wrapper, string requestType, string responseType,
        IrOperation operation, IReadOnlyList<GodotArgument> arguments)
    {
        var request = Id("request");
        ExpressionNode missing = new BinaryExpressionNode(request, BinaryOperator.Equal, Null());
        foreach (var group in arguments.Where(a => a.Parameter is not null).Select(a => a.Group).Distinct(StringComparer.Ordinal))
            missing = new BinaryExpressionNode(missing, BinaryOperator.LogicalOr,
                new BinaryExpressionNode(Member(request, group), BinaryOperator.Equal, Null()));

        var values = new List<ExpressionNode>();
        foreach (var argument in arguments)
        {
            ExpressionNode owner = argument.Parameter is null ? request : Member(request, argument.Group);
            ExpressionNode value = Member(owner, argument.Field);
            if (argument.DefaultValue is null)
            {
                var present = Invoke(owner, "has_value", Str(argument.Field));
                if (argument.Required)
                    missing = new BinaryExpressionNode(missing, BinaryOperator.LogicalOr, new UnaryExpressionNode(UnaryOperator.LogicalNot, present));
                else
                    value = new ConditionalExpressionNode(present, value, Null());
            }
            values.Add(value);
        }

        var invalid = new BlockNode([
            new ReturnStatementNode(Invoke(Id(responseType), "new", Call("_invalid_request")))
        ]);
        var send = new AwaitExpressionNode(Invoke(Id("self"), name, [.. values]));
        return new MethodDeclarationNode(new(wrapper), TypeOf(responseType),
            [new ParameterDeclarationNode(new("request"), TypeOf(requestType))],
            new BlockNode([new IfStatementNode(missing, invalid), new ReturnStatementNode(Invoke(Id(responseType), "new", send))]),
            isAsync: true, documentation: GodotOperationDocumentation.Method(operation, arguments, grouped: true));
    }

    /// <summary>Tracks assignment separately from a Godot value type's implicit zero or false value.</summary>
    /// <param name="operation">The operation that owns these fields.</param>
    /// <param name="fields">Parameters from one location, or the body field on the root script.</param>
    /// <param name="description">Editor help for the script.</param>
    /// <param name="imports">Any local parameter-group aliases on the root script.</param>
    /// <param name="members">Any initialized parameter groups on the root script.</param>
    /// <returns>A script whose fields are independent between instances.</returns>
    private GDScriptFileNode BuildFields(IrOperation operation, IEnumerable<GodotArgument> fields, string description,
        List<DeclarationNode>? imports = null, List<DeclarationNode>? members = null)
    {
        imports ??= [];
        members ??= [];
        var presence = new List<StatementNode>();
        var track = false;
        foreach (var field in fields)
        {
            var type = FieldType(operation, field, imports);
            var docs = new CommentNode(GodotOperationDocumentation.Argument(operation, field));
            if (field.DefaultValue is { } initial)
            {
                members.Add(new PropertyDeclarationNode(new(field.Field), type, defaultValue: initial, documentation: docs));
                continue;
            }

            track = true;
            var key = Str(field.Field);
            members.Add(new GDScriptPropertyNode(new(field.Field), type, new BlockNode([
                Assign(Id(field.Field), Id("_incoming")),
                Assign(Index(Id("_present"), key), Bool(true))
            ]), docs));
            // In-place additions to an initialized collection bypass the property setter.
            if (type is ArrayTypeNode or DictionaryTypeNode)
            {
                var same = new BinaryExpressionNode(Id("field_name"), BinaryOperator.Equal, key);
                var nonempty = new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(Member(Id("self"), field.Field), "is_empty"));
                presence.Add(new IfStatementNode(new BinaryExpressionNode(same, BinaryOperator.LogicalAnd, nonempty),
                    new BlockNode([new ReturnStatementNode(Bool(true))])));
            }
        }

        if (track)
        {
            members.Insert(0, new PropertyDeclarationNode(new("_present"), new DictionaryTypeNode(TypeOf("String"), TypeOf("bool")),
                defaultValue: new GDScriptDictionaryExpressionNode()));
            presence.Add(new ReturnStatementNode(Invoke(Id("_present"), "has", Id("field_name"))));
            members.Add(new MethodDeclarationNode(new("has_value"), TypeOf("bool"),
                [new ParameterDeclarationNode(new("field_name"), TypeOf("String"))], new BlockNode(presence),
                documentation: new CommentNode("Checks whether a field was supplied, including explicit false, zero or null.")));
        }
        return new GDScriptFileNode([.. imports, .. members], documentation: new CommentNode(description));
    }

    /// <summary>Resolves model aliases relative to the operation directory and avoids imports in model-free mode.</summary>
    /// <param name="operation">The operation supplying body media information.</param>
    /// <param name="argument">The field being declared.</param>
    /// <param name="imports">The script-local model declarations.</param>
    /// <returns>The narrowest safe hint compatible with the direct method.</returns>
    private TypeNode FieldType(IrOperation operation, GodotArgument argument, List<DeclarationNode> imports)
    {
        if (argument.Parameter is null && GodotRequestBodyAstBuilder.IsBinary(operation.RequestBody!))
            return TypeOf("PackedByteArray");
        if (IrTypeQueries.UnwrapNullableOptional(argument.Type) is IrModelReference reference &&
            document.ModelsByName.TryGetValue(reference.ModelName, out var model) && model.ScalarType is null)
        {
            if (!context.Configuration.GenerateModels)
                return TypeOf(argument.Type is IrNullableType ? "Variant" : "Dictionary");
            return new SimpleTypeNode(Import(model, imports).Identifier);
        }
        if (!context.Configuration.GenerateModels && typeMapper.GetImportTarget(argument.Type) is not null)
            return typeMapper.MapType(argument.Type);
        return GDScriptIrTypeMapper.MapValueType(argument.Type, document, item => Import(item, imports));
    }

    /// <summary>Preloads a body or collection element model without referencing the API client itself.</summary>
    /// <param name="model">The model declaration.</param>
    /// <param name="imports">The script-local preload list.</param>
    /// <returns>The type alias in the declaring script.</returns>
    private IdentifierExpressionNode Import(IrModel model, List<DeclarationNode> imports)
    {
        var alias = "Model" + naming.SanitizeIdentifier(model.Name);
        if (!imports.Any(item => item.Name.Name == alias))
            imports.Add(Preload(alias, "../../" + GDScriptNames.ModelPath(naming, model)));
        return Id(alias);
    }
}
