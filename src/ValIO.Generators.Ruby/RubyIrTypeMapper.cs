using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Ruby.Options;

namespace ValIO.Generators.Ruby;

/// <summary>
/// Maps IR types to Ruby AST type nodes. Ruby is duck-typed, so the rendered
/// type strings are mostly used for YARD-style documentation comments.
/// </summary>
/// <param name="options">The configuration to retain for document-specific type mappings.</param>
public sealed class RubyIrTypeMapper(RubyGenerationOptions? options = null) : IIrTypeMapper
{
    /// <summary>Holds the generator configuration shared across invocations.</summary>
    private readonly RubyGenerationOptions _options = options ?? new RubyGenerationOptions();

    /// <summary>Resolves named scalar and collection aliases for the current document.</summary>
    /// <value>The local document index, or null for a standalone mapper.</value>
    private IrDocumentContext? Context { get; init; }

    /// <summary>Creates a document-scoped mapper without mutating the shared registration.</summary>
    /// <param name="context">The declarations used by model and operation types.</param>
    /// <returns>A mapper which expands named wire values rather than referring to empty classes.</returns>
    internal RubyIrTypeMapper ForDocument(IrDocumentContext context) => new(_options) { Context = context };

    /// <summary>Looks up the type represented by a named wire value.</summary>
    /// <param name="reference">The nominal schema reference.</param>
    /// <returns>The alias target, or null for an object, enum or unknown declaration.</returns>
    internal IrType? ResolveAlias(IrModelReference reference) =>
        Context?.ModelsByName.GetValueOrDefault(reference.ModelName)?.ScalarType;

    /// <summary>Resolves named scalar and list aliases before choosing a path serialization style.</summary>
    /// <param name="type">The declared parameter or array element.</param>
    /// <returns>The unwrapped wire schema.</returns>
    /// <exception cref="NotSupportedException">A path alias refers to itself.</exception>
    internal IrType ResolvePathType(IrType type)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (IrTypeQueries.UnwrapNullableOptional(type) is IrModelReference reference && ResolveAlias(reference) is { } alias)
        {
            if (!visited.Add(reference.ModelName))
                throw new NotSupportedException($"Recursive Ruby path parameter alias '{reference.ModelName}'.");
            type = alias;
        }
        return IrTypeQueries.UnwrapNullableOptional(type);
    }

    /// <summary>Distinguishes an object model from a scalar enum after resolving aliases.</summary>
    /// <param name="type">The resolved wire schema.</param>
    /// <returns>True when the parameter would require object-specific encoding.</returns>
    internal bool IsObjectModel(IrType type) =>
        type is IrModelReference reference && Context?.ModelsByName.ContainsKey(reference.ModelName) == true;

    /// <inheritdoc />
    public TypeNode MapType(IrType irType) => irType switch
    {
        IrPrimitiveType p     => MapPrimitive(p),
        IrArrayType arr       => new GenericTypeNode(new IdentifierNode("Array"), [MapType(arr.ElementType)]),
        IrDictionaryType dict => new GenericTypeNode(new IdentifierNode("Hash"), [MapType(dict.KeyType), MapType(dict.ValueType)]),
        IrNullableType n      => new NullableTypeNode(MapType(n.InnerType)),
        IrOptionalType o      => MapType(o.InnerType),
        IrModelReference r when ResolveAlias(r) is { } alias => MapType(alias),
        IrModelReference r    => new SimpleTypeNode(new IdentifierNode(r.ModelName)),
        // Ruby has no native union / intersection types — fall back to Object.
        IrUnionType        => AnyType(),
        IrIntersectionType => AnyType(),
        _                  => AnyType(),
    };

    /// <summary>Maps a primitive value to its Ruby documentation type.</summary>
    /// <param name="p">The primitive schema.</param>
    /// <returns>The Ruby class or conventional YARD type name.</returns>
    private static SimpleTypeNode MapPrimitive(IrPrimitiveType p) => p.PrimitiveKind switch
    {
        IrPrimitiveKind.String    => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        IrPrimitiveKind.Integer   => new SimpleTypeNode(new IdentifierNode("Integer"), isPrimitive: true),
        IrPrimitiveKind.Long      => new SimpleTypeNode(new IdentifierNode("Integer"), isPrimitive: true),
        IrPrimitiveKind.Number    => new SimpleTypeNode(new IdentifierNode("Float"),   isPrimitive: true),
        IrPrimitiveKind.Boolean   => new SimpleTypeNode(new IdentifierNode("Boolean"), isPrimitive: true),
        IrPrimitiveKind.Date      => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        IrPrimitiveKind.DateTime  => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        IrPrimitiveKind.Time      => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        IrPrimitiveKind.Uuid      => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        // Ruby doesn't have a typed equivalent for raw bytes — fall back to String.
        IrPrimitiveKind.Binary    => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        IrPrimitiveKind.ByteArray => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        IrPrimitiveKind.File      => new SimpleTypeNode(new IdentifierNode("String"),  isPrimitive: true),
        IrPrimitiveKind.Any       => AnyType(),
        IrPrimitiveKind.Void      => new SimpleTypeNode(new IdentifierNode("NilClass"), isPrimitive: true),
        IrPrimitiveKind.Null      => new SimpleTypeNode(new IdentifierNode("NilClass"), isPrimitive: true),
        _                         => AnyType(),
    };

    /// <summary>Represents a value whose type cannot be narrowed.</summary>
    /// <returns>The Ruby Object type.</returns>
    private static SimpleTypeNode AnyType() =>
        new SimpleTypeNode(new IdentifierNode("Object"), isPrimitive: true);

    /// <inheritdoc />
    public bool IsOptionalInLanguage(IrProperty property) =>
        property.Type is IrOptionalType || !property.IsRequired;

    /// <summary>
    /// Returns the model/enum name referenced by this IR type (for <c>require</c>
    /// collection), or null when no require is required.
    /// </summary>
    /// <param name="irType">The value whose referenced declaration should be imported.</param>
    /// <returns>The file's declaration name or null for built-in values.</returns>
    public string? GetImportTarget(IrType irType) => irType switch
    {
        IrModelReference r when ResolveAlias(r) is { } alias => GetImportTarget(alias),
        IrModelReference r    => r.ModelName,
        IrArrayType arr       => GetImportTarget(arr.ElementType),
        IrDictionaryType dict => GetImportTarget(dict.ValueType) ?? GetImportTarget(dict.KeyType),
        IrNullableType n      => GetImportTarget(n.InnerType),
        IrOptionalType o      => GetImportTarget(o.InnerType),
        _ => null,
    };
}
