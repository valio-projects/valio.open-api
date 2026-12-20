using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Prepares one outgoing representation and validates JSON with the same readers used for responses.</summary>
/// <param name="document">The operation's model and enum declarations.</param>
/// <param name="typeMapper">The shared mapper for nested model references.</param>
/// <param name="generateModels">Whether generated model factories can be called.</param>
/// <param name="json">The JSON conversion builder shared with successful responses.</param>
/// <param name="modelScript">The script alias for a request model.</param>
internal sealed class GodotRequestBodyAstBuilder(
    IrDocumentContext document, GDScriptIrTypeMapper typeMapper, bool generateModels,
    GDScriptJsonAstBuilder json, Func<IrModel, ExpressionNode> modelScript)
{
    /// <summary>Encodes a body once and rejects invalid model fields or collection elements before dispatch.</summary>
    /// <param name="request">The representation to send, if present.</param>
    /// <param name="statements">The statements preceding the transport call.</param>
    /// <returns>The transport payload, preserving absence separately from a required JSON null.</returns>
    public ExpressionNode Build(IrRequestBody? request, List<StatementNode> statements)
    {
        if (request is null)
            return Null();
        if (IsBinary(request))
            return Id("body");

        var target = typeMapper.GetImportTarget(request.Type);
        var model = generateModels && target is not null ? document.ModelsByName.GetValueOrDefault(target) : null;
        var direct = model is { ScalarType: null } && IrTypeQueries.UnwrapNullableOptional(request.Type) is IrModelReference;
        ExpressionNode value = Id("body");
        if (direct)
        {
            if (RequiresValue(request))
                statements.Add(new IfStatementNode(new BinaryExpressionNode(Id("body"), BinaryOperator.Equal, Null()),
                    new BlockNode([Reject()])));
            value = Invoke(Id("body"), "to_dict");
        }
        else if (model is { ScalarType: null })
        {
            statements.Add(new VariableDeclarationStatementNode(new("payload"), TypeOf("Variant")));
            statements.Add(json.Encode(request.Type, Id("body"), Id("payload")));
            value = Id("payload");
        }

        if (GDScriptFormAstBuilder.IsForm(request))
        {
            var form = GDScriptFormAstBuilder.Body(request, value, document);
            return RequiresValue(request) ? form : IfBodyPresent(form, Null());
        }

        if (!RequiresValue(request))
        {
            // The transport treats null as no body. A required nullable schema needs the JSON literal.
            value = IfBodyPresent(value, request.IsRequired ? Invoke(Str("null"), "to_utf8_buffer") : Null());
        }

        if (direct)
        {
            statements.Add(new VariableDeclarationStatementNode(new("payload"), TypeOf("Variant"), value));
            value = Id("payload");
            ExpressionNode invalid = new BinaryExpressionNode(Invoke(modelScript(model!), "from_dict", value),
                BinaryOperator.Equal, Null());
            if (!RequiresValue(request))
                invalid = new BinaryExpressionNode(BodyPresent(), BinaryOperator.LogicalAnd, invalid);
            statements.Add(new IfStatementNode(invalid, new BlockNode([Reject()])));
        }
        else if (generateModels || target is null || document.EnumNames.Contains(target))
        {
            ValidateValue(request, value, statements);
        }
        return value;
    }

    /// <summary>Validates an independent local so conversion never replaces the outgoing JSON with a model.</summary>
    /// <param name="request">The declared scalar or collection schema.</param>
    /// <param name="value">The wire payload, evaluated only when supplied.</param>
    /// <param name="statements">The statements preceding the transport call.</param>
    private void ValidateValue(IrRequestBody request, ExpressionNode value, List<StatementNode> statements)
    {
        if (json.DecodeInPlace(request.Type, Id("_checked_payload"), [Reject()]) is not { } check)
            return;

        StatementNode[] validation = [
            new VariableDeclarationStatementNode(new("_checked_payload"), TypeOf("Variant"), value),
            .. check.Statements
        ];
        if (RequiresValue(request))
            statements.AddRange(validation);
        else
            statements.Add(new IfStatementNode(BodyPresent(), new BlockNode(validation)));
    }

    /// <summary>Returns the client's common request error without entering the HTTP transport.</summary>
    /// <returns>An early return statement for the direct method.</returns>
    private static ReturnStatementNode Reject() => new(Call("_invalid_request"));

    /// <summary>Tests for a caller-provided value without treating zero or false as absent.</summary>
    /// <returns>The non-null check used by optional wire representations.</returns>
    private static BinaryExpressionNode BodyPresent() => new(Id("body"), BinaryOperator.NotEqual, Null());

    /// <summary>Selects the payload or media type according to body presence.</summary>
    /// <param name="value">The expression for a supplied value.</param>
    /// <param name="fallback">The representation of a null argument.</param>
    /// <returns>A conditional that only evaluates the selected branch.</returns>
    public static ConditionalExpressionNode IfBodyPresent(ExpressionNode value, ExpressionNode fallback) =>
        new(BodyPresent(), value, fallback);

    /// <summary>Distinguishes a mandatory non-null argument from an optional or nullable request.</summary>
    /// <param name="request">The declared body schema and presence flag.</param>
    /// <returns>Whether a null argument must be rejected before encoding.</returns>
    public static bool RequiresValue(IrRequestBody request) =>
        request.IsRequired && request.Type is not (IrNullableType or IrOptionalType);

    /// <summary>Recognizes request representations carried as unmodified bytes.</summary>
    /// <param name="request">The selected request-body contract.</param>
    /// <returns>Whether the generated argument should accept raw bytes.</returns>
    public static bool IsBinary(IrRequestBody request) =>
        request.ContentType?.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) == true ||
        IrTypeQueries.UnwrapNullableOptional(request.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.File };
}
