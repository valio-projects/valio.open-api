using ValIO.Core.Ast.Nodes;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Validates parameter shapes and selects the wire representation for path and query values.</summary>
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
            if (path.Style is not (null or IrParameterStyle.Simple or IrParameterStyle.Label or IrParameterStyle.Matrix)
                || !IsScalarOrList(path.Type))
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

    /// <summary>Encodes one path substitution using the declared style and the original matrix key.</summary>
    /// <param name="parameter">The validated parameter matched to this occurrence in the route template.</param>
    /// <param name="value">The expression yielding the scalar or array supplied by the caller.</param>
    /// <returns>A call to the transport encoder with the default simple style or explicit label or matrix settings.</returns>
    /// <exception cref="NotSupportedException">The parameter uses a style that is invalid for a route.</exception>
    public static ExpressionNode PathValue(IrParameter parameter, ExpressionNode value)
    {
        var transport = Id("Transport");
        var style = Member(transport, "PathStyle");
        var explode = Bool(parameter.Explode == true);
        return parameter.Style switch
        {
            null or IrParameterStyle.Simple => Invoke(transport, "encode_path_segment", value),
            IrParameterStyle.Label => Invoke(transport, "encode_path_segment", value, Member(style, "LABEL"), explode),
            IrParameterStyle.Matrix => Invoke(transport, "encode_path_segment", value, Member(style, "MATRIX"), explode,
                Str(parameter.OriginalName)),
            _ => throw new NotSupportedException($"Unsupported path style '{parameter.Style}' for '{parameter.OriginalName}'.")
        };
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
