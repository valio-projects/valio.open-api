using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using static ValIO.Generators.GDScript.Ast.Builders.GodotRequestAstBuilder;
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
    /// <param name="trackPresence">Whether the grouped request can distinguish omitted and explicitly null JSON.</param>
    /// <returns>The transport payload, preserving absence separately from a required JSON null.</returns>
    public ExpressionNode Build(IrRequestBody? request, List<StatementNode> statements, bool trackPresence)
    {
        if (request is null)
            return Null();
        if (IsBinary(request))
        {
            if (!RequiresValue(request))
                statements.Add(new IfStatementNode(BodyPresent(), new BlockNode([
                    Guard(new UnaryExpressionNode(UnaryOperator.LogicalNot, Is(Id("body"), "PackedByteArray")),
                        "request.body", "TYPE_MISMATCH", "PackedByteArray")
                ])));
            return Id("body");
        }

        var target = typeMapper.GetImportTarget(request.Type);
        var model = generateModels && target is not null ? document.ModelsByName.GetValueOrDefault(target) : null;
        var direct = model is { ScalarType: null } && IrTypeQueries.UnwrapNullableOptional(request.Type) is IrModelReference;
        if (direct && RequiresValue(request))
            statements.Add(Guard(new BinaryExpressionNode(Id("body"), BinaryOperator.Equal, Null()),
                "request.body", "TYPE_MISMATCH", model!.Name));

        var payload = Id("payload");
        var prepare = new List<StatementNode>();
        if (model is { ScalarType: null })
        {
            prepare.Add(direct
                ? Assign(payload, Invoke(Id("body"), "to_dict", Id("validation"), Str("request.body")))
                : json.Encode(request.Type, Id("body"), payload, Str("request.body")));
            prepare.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Member(Id("validation"), "ok")),
                new BlockNode([Reject()])));
        }
        else
        {
            prepare.Add(Assign(payload, Id("body")));
        }

        if (direct)
        {
            var decoded = Invoke(modelScript(model!), "from_dict", payload, Id("validation"), Str("request.body"));
            prepare.Add(new IfStatementNode(new BinaryExpressionNode(decoded, BinaryOperator.Equal, Null()),
                new BlockNode([Reject()])));
        }
        else if (generateModels || target is null || document.EnumNames.Contains(target))
        {
            ValidateValue(request, payload, prepare);
        }

        if (GDScriptFormAstBuilder.IsForm(request))
            GDScriptFormAstBuilder.Prepare(request, payload, document, prepare);

        statements.Add(new VariableDeclarationStatementNode(new("payload"), TypeOf("Variant"), Null()));
        if (RequiresValue(request))
            statements.AddRange(prepare);
        else
        {
            // A nullable JSON body can be mandatory even when its value is null.
            BlockNode? explicitNull = null;
            if (request.IsRequired && !GDScriptFormAstBuilder.IsForm(request) || trackPresence)
            {
                var sendNull = new BlockNode([Assign(payload, Invoke(Str("null"), "to_utf8_buffer"))]);
                explicitNull = trackPresence
                    ? new BlockNode([new IfStatementNode(Id("_body_present"), sendNull)])
                    : sendNull;
            }
            statements.Add(new IfStatementNode(BodyPresent(), new BlockNode(prepare), explicitNull));
        }
        return payload;
    }

    /// <summary>Validates an independent local so conversion never replaces the outgoing JSON with a model.</summary>
    /// <param name="request">The declared scalar or collection schema.</param>
    /// <param name="value">The wire payload, evaluated only when supplied.</param>
    /// <param name="statements">The statements preceding the transport call.</param>
    private void ValidateValue(IrRequestBody request, ExpressionNode value, List<StatementNode> statements)
    {
        if (json.DecodeInPlace(request.Type, Id("_checked_payload"), [Reject()], Str("request.body")) is not { } check)
            return;
        statements.Add(new VariableDeclarationStatementNode(new("_checked_payload"), TypeOf("Variant"), value));
        statements.AddRange(check.Statements);
    }

    /// <summary>Tests for a caller-provided value without treating zero or false as absent.</summary>
    /// <returns>The non-null check used by optional wire representations.</returns>
    public static BinaryExpressionNode BodyPresent() => new(Id("body"), BinaryOperator.NotEqual, Null());

    /// <summary>Finds optional JSON bodies that can represent both omission and an explicit null value.</summary>
    /// <param name="request">The selected request representation.</param>
    /// <returns>Whether a grouped entry point must forward its body assignment flag.</returns>
    public static bool TracksBodyPresence(IrRequestBody? request) =>
        request is { IsRequired: false, IsJson: true, Type: IrNullableType or IrOptionalType { InnerType: IrNullableType } }
        && !IsBinary(request);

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
