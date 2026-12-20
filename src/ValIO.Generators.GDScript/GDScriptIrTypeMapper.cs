using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript;

/// <summary>Maps OpenAPI values to Godot's built-in JSON-compatible types.</summary>
/// <remarks>
/// Nullable and optional values use Variant because Godot value types cannot hold null.
/// Script references are resolved by the owning builder to avoid cyclic type dependencies.
/// </remarks>
public sealed class GDScriptIrTypeMapper : IIrTypeMapper
{
    /// <inheritdoc />
    public TypeNode MapType(IrType irType) => MapBuiltIn(irType);

    /// <summary>Maps a stored field or decoded value using script aliases available to the owning file.</summary>
    /// <param name="type">The expected value type after successful JSON conversion.</param>
    /// <param name="document">The model and enum index of the current request.</param>
    /// <param name="modelScript">Resolves local aliases or runtime loads for recursive references.</param>
    /// <returns>The narrowest safe hint, preserving nullable object references and typed collection elements.</returns>
    internal static TypeNode MapValueType(IrType type, IrDocumentContext document, Func<IrModel, ExpressionNode> modelScript)
    {
        if (type is IrOptionalType optional)
            return MapValueType(optional.InnerType, document, modelScript);

        if (IrTypeQueries.UnwrapNullableOptional(type) is IrModelReference reference &&
            document.ModelsByName.TryGetValue(reference.ModelName, out var model))
        {
            if (model.ScalarType is not null)
                return type is IrNullableType ? TypeOf("Variant") : MapBuiltIn(model.ScalarType);
            if (model.Properties.Count == 0 && model.Composition is null)
                return TypeOf("Variant");
            return modelScript(model) is IdentifierExpressionNode alias
                ? new SimpleTypeNode(alias.Identifier)
                : TypeOf("RefCounted");
        }

        return type switch
        {
            IrArrayType array => new ArrayTypeNode(MapValueType(array.ElementType, document, modelScript)),
            IrDictionaryType dictionary => new DictionaryTypeNode(TypeOf("String"),
                MapValueType(dictionary.ValueType, document, modelScript)),
            IrModelReference named when document.EnumsByName.TryGetValue(named.ModelName, out var enumeration) =>
                TypeOf(enumeration.BaseType == IrEnumBaseType.Integer ? "int" : "String"),
            _ => MapBuiltIn(type)
        };
    }

    /// <summary>Resolves hints that require no local import or declaration lookup.</summary>
    /// <param name="irType">The underlying IR type.</param>
    /// <returns>A Godot built-in type or the Variant fallback.</returns>
    private static SimpleTypeNode MapBuiltIn(IrType irType) => irType switch
    {
        IrArrayType => TypeOf("Array"),
        IrDictionaryType => TypeOf("Dictionary"),
        IrPrimitiveType primitive => TypeOf(primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.String or IrPrimitiveKind.Date or IrPrimitiveKind.DateTime
                or IrPrimitiveKind.Time or IrPrimitiveKind.Uuid or IrPrimitiveKind.ByteArray => "String",
            IrPrimitiveKind.Integer or IrPrimitiveKind.Long => "int",
            IrPrimitiveKind.Number => "float",
            IrPrimitiveKind.Boolean => "bool",
            IrPrimitiveKind.Binary => "PackedByteArray",
            // Multipart values may also carry a filename and a content type supplied by the transport.
            IrPrimitiveKind.File => "Variant",
            IrPrimitiveKind.Void => "void",
            _ => "Variant"
        }),
        _ => TypeOf("Variant")
    };

    /// <inheritdoc />
    public bool IsOptionalInLanguage(IrProperty property) =>
        !property.IsRequired || property.Type is IrOptionalType;

    /// <inheritdoc />
    public string? GetImportTarget(IrType irType) => irType switch
    {
        IrModelReference reference => reference.ModelName,
        IrArrayType array => GetImportTarget(array.ElementType),
        IrDictionaryType dictionary => GetImportTarget(dictionary.ValueType),
        IrNullableType nullable => GetImportTarget(nullable.InnerType),
        IrOptionalType optional => GetImportTarget(optional.InnerType),
        _ => null
    };
}
