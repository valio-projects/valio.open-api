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

/// <summary>Validates parameter shapes and selects the wire representation for query collections.</summary>
/// <param name="document">The declarations used to resolve enums and scalar aliases.</param>
internal sealed class GDScriptParameterAstBuilder(IrDocumentContext document)
{
    /// <summary>Identifies the first unsupported serialization contract before generating a method.</summary>
    /// <param name="operation">The normalized HTTP operation.</param>
    /// <returns>A parameter-specific diagnostic or null for a supported contract.</returns>
    public string? UnsupportedFeature(IrOperation operation)
    {
        if (operation.RequestBody is { } body && GDScriptFormAstBuilder.IsForm(body)
            && !GDScriptFormAstBuilder.HasFields(body, document))
            return $"non-object form body '{body.ContentType}'";

        foreach (var path in operation.PathParameters)
            if (path.Style is not (null or IrParameterStyle.Simple) || !IsScalarOrList(path.Type))
                return Diagnostic("path", path, IrParameterStyle.Simple);

        foreach (var query in operation.QueryParameters)
        {
            var supported = query.Style switch
            {
                null or IrParameterStyle.Form => IsScalarOrList(query.Type),
                IrParameterStyle.SpaceDelimited or IrParameterStyle.PipeDelimited =>
                    query.Explode != true && IrTypeQueries.UnwrapNullableOptional(query.Type) is IrArrayType array
                        && IsScalar(array.ElementType),
                _ => false
            };
            if (!supported)
                return Diagnostic("query", query, IrParameterStyle.Form);
        }

        foreach (var header in operation.HeaderParameters)
            if (header.Style is not (null or IrParameterStyle.Simple) || !IsScalarOrList(header.Type))
                return Diagnostic("header", header, IrParameterStyle.Simple);
        return null;
    }

    /// <summary>Checks each supplied parameter independently before formatting the path, query or headers.</summary>
    /// <param name="arguments">Positional arguments and their diagnostic paths in the request object.</param>
    /// <param name="json">Shared schema checks for scalar values, enum members and array elements.</param>
    /// <param name="statements">The statements before the transport call.</param>
    public static void Validate(IReadOnlyList<GodotArgument> arguments, GDScriptJsonAstBuilder json,
        List<StatementNode> statements)
    {
        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { } parameter)
                continue;

            var type = argument.Type.Constraints is null && parameter.Constraints is not null
                ? argument.Type.WithConstraints(parameter.Constraints) : argument.Type;
            // Check a separate slot so decoding a collection cannot replace the caller's wire values.
            var slot = Id("_checked_" + argument.Name);
            var check = json.DecodeInPlace(type, slot, [GodotRequestAstBuilder.Reject()], Str(argument.Path));
            if (check is null)
                continue;
            var value = Id(argument.Name);
            var declaration = new VariableDeclarationStatementNode(slot.Identifier, TypeOf("Variant"), value);
            if (argument.Required)
            {
                statements.Add(declaration);
                statements.AddRange(check.Statements);
            }
            else
            {
                var supplied = new BinaryExpressionNode(value, BinaryOperator.NotEqual, Null());
                statements.Add(new IfStatementNode(supplied, new BlockNode([declaration, .. check.Statements])));
            }
        }
    }

    /// <summary>Separates array delimiters from item data so reserved characters are encoded exactly once.</summary>
    /// <param name="parameter">The validated query parameter.</param>
    /// <param name="value">The expression yielding the argument supplied by the caller.</param>
    /// <returns>An unmodified scalar or repeated list, or a marker for a delimited list.</returns>
    public static ExpressionNode QueryValue(IrParameter parameter, ExpressionNode value)
    {
        if (IrTypeQueries.UnwrapNullableOptional(parameter.Type) is not IrArrayType)
            return value;
        var separator = parameter.Style switch
        {
            IrParameterStyle.SpaceDelimited => "%20",
            IrParameterStyle.PipeDelimited => "%7C",
            _ when parameter.Explode == false => ",",
            _ => null
        };
        return separator is null ? value : Invoke(Member(Id("Transport"), "QueryList"), "new", value, Str(separator));
    }

    /// <summary>Allows a single scalar or one collection level containing scalars.</summary>
    /// <param name="type">The declared parameter type.</param>
    /// <returns>Whether every emitted item can be converted to HTTP text.</returns>
    private bool IsScalarOrList(IrType type) =>
        IrTypeQueries.UnwrapNullableOptional(type) is IrArrayType array ? IsScalar(array.ElementType) : IsScalar(type);

    /// <summary>Recognizes primitive text representations, enums and primitive aliases.</summary>
    /// <param name="type">The item type with optional wrappers.</param>
    /// <returns>Whether the runtime scalar serializer supports this type.</returns>
    private bool IsScalar(IrType type)
    {
        var item = IrTypeQueries.UnwrapNullableOptional(type);
        if (item is IrModelReference reference)
        {
            if (document.EnumNames.Contains(reference.ModelName))
                return true;
            if (!document.ModelsByName.TryGetValue(reference.ModelName, out var model) || model.ScalarType is null)
                return false;
            item = IrTypeQueries.UnwrapNullableOptional(model.ScalarType);
        }
        return item is IrPrimitiveType { PrimitiveKind: not (IrPrimitiveKind.File or IrPrimitiveKind.Binary
            or IrPrimitiveKind.Any or IrPrimitiveKind.Null or IrPrimitiveKind.Void) };
    }

    /// <summary>Names the original wire parameter and the serialization settings that would be lost.</summary>
    /// <param name="location">The parameter location.</param>
    /// <param name="parameter">The rejected parameter.</param>
    /// <param name="fallback">The default style for its location.</param>
    /// <returns>The warning fragment attached to the skipped operation.</returns>
    private static string Diagnostic(string location, IrParameter parameter, IrParameterStyle fallback) =>
        $"{location} parameter '{parameter.OriginalName}' (style {parameter.Style ?? fallback}, " +
        $"explode {parameter.Explode ?? ((parameter.Style ?? fallback) == IrParameterStyle.Form)}, {parameter.Type.GetType().Name})";
}
