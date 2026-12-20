using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Marks object payloads for form serialization after model field names have been restored.</summary>
internal static class GDScriptFormAstBuilder
{
    /// <summary>Identifies form media types independently of case and media parameters.</summary>
    /// <param name="request">The representation selected by the IR builder.</param>
    /// <returns>Whether the runtime form codec owns this body.</returns>
    public static bool IsForm(IrRequestBody request) =>
        MediaType(request) is "application/x-www-form-urlencoded" or "multipart/form-data";

    /// <summary>Requires a dictionary or an object model for the set of named parts.</summary>
    /// <param name="request">The selected form representation.</param>
    /// <param name="document">The model declarations in this generation.</param>
    /// <returns>Whether the payload can be represented as named form fields.</returns>
    public static bool HasFields(IrRequestBody request, IrDocumentContext document) =>
        IrTypeQueries.UnwrapNullableOptional(request.Type) switch
        {
            IrDictionaryType => true,
            IrModelReference model => document.ModelsByName.TryGetValue(model.ModelName, out var schema)
                && schema.ScalarType is null,
            _ => false
        };

    /// <summary>Checks each part before dispatch, leaving final boundary creation to the wire codec.</summary>
    /// <param name="request">The form's media type and schema.</param>
    /// <param name="payload">The writable slot containing original field names and values.</param>
    /// <param name="document">The model index supplying file requirements.</param>
    /// <param name="statements">The statements to emit in the non-null body branch.</param>
    public static void Prepare(IrRequestBody request, ExpressionNode payload, IrDocumentContext document, List<StatementNode> statements)
    {
        statements.Add(new VariableDeclarationStatementNode(new("form"), TypeOf("Transport.Form"), Body(request, payload, document)));
        var check = Invoke(Id("form"), "validate", Id("validation"), Str("request.body"));
        statements.Add(new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, check),
            new BlockNode([GodotRequestAstBuilder.Reject()])));
        statements.Add(Assign(payload, Id("form")));
    }

    /// <summary>Constructs the typed runtime marker that owns the payload and its content type.</summary>
    /// <param name="request">The form's media type and schema.</param>
    /// <param name="value">The dictionary of original wire keys and values, including binary file parts.</param>
    /// <param name="document">The model index used to identify file fields, including inherited ones.</param>
    /// <returns>A call that defers encoding until after transport middleware has run.</returns>
    private static CallExpressionNode Body(IrRequestBody request, ExpressionNode value, IrDocumentContext document)
    {
        var form = Member(Id("Transport"), "Form");
        var multipart = MediaType(request) == "multipart/form-data";
        var files = new List<(ExpressionNode, ExpressionNode)>();
        if (multipart && IrTypeQueries.UnwrapNullableOptional(request.Type) is IrModelReference reference
            && document.ModelsByName.TryGetValue(reference.ModelName, out var model))
        {
            foreach (var field in IrInheritancePlan.FlattenProperties(model, document.ModelsByName))
            {
                var type = IrTypeQueries.UnwrapNullableOptional(field.Type);
                var item = type is IrArrayType array ? IrTypeQueries.UnwrapNullableOptional(array.ElementType) : type;
                if (item is not IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.File or IrPrimitiveKind.Binary })
                    continue;

                var required = field.IsRequired && field.Type is not (IrOptionalType or IrNullableType);
                files.Add((Str(field.OriginalName), Invoke(Member(form, "FileField"), "new",
                    Bool(required), Bool(type is IrArrayType))));
            }
        }
        return files.Count == 0
            ? Invoke(form, "new", value, Bool(multipart))
            : Invoke(form, "new", value, Bool(true), new GDScriptDictionaryExpressionNode(files));
    }

    /// <summary>Extracts the media type without an optional charset or boundary.</summary>
    /// <param name="request">The selected HTTP request representation.</param>
    /// <returns>The lowercase type and subtype, or null when absent.</returns>
    private static string? MediaType(IrRequestBody request) =>
        request.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
}
