using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Interfaces;

namespace ValIO.Generators.Php;

/// <summary>
/// Maps IR types to PHP 8.2-flavoured AST type nodes.
/// </summary>
public sealed class PhpIrTypeMapper : IIrTypeMapper
{
    /// <summary>Finds model aliases and enums in the document owning a PHP type reference.</summary>
    private readonly IrDocumentContext? _document;

    /// <summary>Qualifies references from generated clients outside the model namespace.</summary>
    private readonly string? _modelNamespace;

    /// <summary>Initializes a standalone mapper for AST callers that do not have a document.</summary>
    public PhpIrTypeMapper()
    {
    }

    /// <summary>Creates a mapper for one document and target namespace.</summary>
    /// <param name="document">The indexed document, when available.</param>
    /// <param name="modelNamespace">The namespace used to qualify externally emitted model references.</param>
    private PhpIrTypeMapper(IrDocumentContext? document, string? modelNamespace)
    {
        _document = document;
        _modelNamespace = modelNamespace;
    }

    /// <summary>Binds named value resolution to the current document.</summary>
    /// <param name="document">The indexed declarations of the current generation.</param>
    /// <returns>A mapper local to this generation.</returns>
    internal PhpIrTypeMapper WithDocument(IrDocumentContext document) => new(document, _modelNamespace);

    /// <summary>Qualifies model and enum references from an API namespace.</summary>
    /// <param name="modelNamespace">The generated models' namespace.</param>
    /// <returns>A mapper that emits fully qualified model names.</returns>
    internal PhpIrTypeMapper WithModelNamespace(string modelNamespace) => new(_document, modelNamespace);

    /// <summary>Follows named value aliases until a native PHP representation is reached.</summary>
    /// <param name="type">The input IR type or named value reference.</param>
    /// <returns>The resolved value type with the nearest declared constraints.</returns>
    /// <exception cref="NotSupportedException">The chain of scalar aliases is recursive.</exception>
    internal IrType ResolveAlias(IrType type)
    {
        if (type is not IrModelReference reference || _document is not { ModelsByName: var models } ||
            models.GetValueOrDefault(reference.ModelName)?.ScalarType is null)
            return type;

        var constraints = type.Constraints;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (type is IrModelReference current &&
            models.GetValueOrDefault(current.ModelName) is { ScalarType: { } scalar } model)
        {
            if (!visited.Add(current.ModelName))
                throw new NotSupportedException($"Recursive PHP value alias '{current.ModelName}'.");
            constraints ??= current.Constraints ?? model.Constraints;
            type = scalar;
        }
        return constraints is null ? type : type.WithConstraints(constraints);
    }

    /// <summary>Checks whether the given reference names a generated PHP backed enum.</summary>
    /// <param name="type">The resolved wire type.</param>
    /// <returns>Whether callers must project the enum to its backing value for scalar wire formats.</returns>
    internal bool IsBackedEnum(IrType type) =>
        type is IrModelReference reference && _document?.EnumNames.Contains(reference.ModelName) == true;

    /// <summary>Resolves a scalar wire type after peeling its presence wrappers.</summary>
    /// <param name="type">The operation argument or body schema.</param>
    /// <returns>The underlying native scalar, enum, object or container type.</returns>
    internal IrType ResolveWireType(IrType type) => ResolveAlias(type) switch
    {
        IrNullableType nullable => ResolveWireType(nullable.InnerType),
        IrOptionalType optional => ResolveWireType(optional.InnerType),
        var wire => wire
    };

    /// <inheritdoc />
    public TypeNode MapType(IrType irType) => ResolveAlias(irType) switch
    {
        IrPrimitiveType p     => MapPrimitive(p),
        IrArrayType _         => new SimpleTypeNode(new IdentifierNode("array"), isPrimitive: true),
        IrDictionaryType _    => new SimpleTypeNode(new IdentifierNode("array"), isPrimitive: true),
        IrNullableType n      => new NullableTypeNode(MapType(n.InnerType)),
        IrOptionalType o      => MapType(o.InnerType),
        IrModelReference r    => new SimpleTypeNode(new IdentifierNode(
            _modelNamespace is null ? r.ModelName : $@"\{_modelNamespace}\{r.ModelName}")),
        IrUnionType u         => new UnionTypeNode([.. u.Types.Select(MapType)]),
        IrIntersectionType i  => new IntersectionTypeNode([.. i.Types.Select(MapType)]),
        _                     => new SimpleTypeNode(new IdentifierNode("mixed"), isPrimitive: true),
    };

    /// <summary>Maps a primitive schema to its native PHP declaration type.</summary>
    /// <param name="p">The primitive schema.</param>
    /// <returns>A PHP type name.</returns>
    private static SimpleTypeNode MapPrimitive(IrPrimitiveType p) => p.PrimitiveKind switch
    {
        IrPrimitiveKind.String    => new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
        IrPrimitiveKind.Integer   => new SimpleTypeNode(new IdentifierNode("int"), isPrimitive: true),
        IrPrimitiveKind.Long      => new SimpleTypeNode(new IdentifierNode("int"), isPrimitive: true),
        IrPrimitiveKind.Number    => new SimpleTypeNode(new IdentifierNode("float"), isPrimitive: true),
        IrPrimitiveKind.Boolean   => new SimpleTypeNode(new IdentifierNode("bool"), isPrimitive: true),
        IrPrimitiveKind.Date      => new SimpleTypeNode(new IdentifierNode("\\DateTimeImmutable"), isPrimitive: false),
        IrPrimitiveKind.DateTime  => new SimpleTypeNode(new IdentifierNode("\\DateTimeImmutable"), isPrimitive: false),
        IrPrimitiveKind.Time      => new SimpleTypeNode(new IdentifierNode("\\DateTimeImmutable"), isPrimitive: false),
        IrPrimitiveKind.Uuid      => new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
        IrPrimitiveKind.Binary    => new SimpleTypeNode(new IdentifierNode("\\SplFileInfo"), isPrimitive: false),
        IrPrimitiveKind.ByteArray => new SimpleTypeNode(new IdentifierNode("\\SplFileInfo"), isPrimitive: false),
        IrPrimitiveKind.File      => new SimpleTypeNode(new IdentifierNode("\\SplFileInfo"), isPrimitive: false),
        IrPrimitiveKind.Any       => new SimpleTypeNode(new IdentifierNode("mixed"), isPrimitive: true),
        IrPrimitiveKind.Void      => new SimpleTypeNode(new IdentifierNode("void"), isPrimitive: true),
        IrPrimitiveKind.Null      => new SimpleTypeNode(new IdentifierNode("null"), isPrimitive: true),
        _                         => new SimpleTypeNode(new IdentifierNode("mixed"), isPrimitive: true),
    };

    /// <inheritdoc />
    public bool IsOptionalInLanguage(IrProperty property) =>
        property.Type is IrOptionalType || !property.IsRequired;

    /// <inheritdoc />
    public string? GetImportTarget(IrType irType) =>
        ResolveAlias(irType) is IrModelReference r ? r.ModelName : null;

    /// <summary>
    /// Returns a PHPDoc fragment for an array/dict IR type, or null if there is none to add.
    /// </summary>
    /// <param name="irType">The potentially wrapped collection type.</param>
    /// <returns>The PHPDoc collection type when the input describes a collection.</returns>
    public string? GetPhpDocArrayType(IrType irType) => ResolveAlias(irType) switch
    {
        IrArrayType arr        => $"array<{GetPhpDocType(arr.ElementType)}>",
        IrDictionaryType dict  => $"array<{GetPhpDocType(dict.KeyType)}, {GetPhpDocType(dict.ValueType)}>",
        IrNullableType n       => GetPhpDocArrayType(n.InnerType),
        IrOptionalType o       => GetPhpDocArrayType(o.InnerType),
        _ => null,
    };

    /// <summary>Formats the nested value type of a PHPDoc collection.</summary>
    /// <param name="irType">A nested value schema.</param>
    /// <returns>The PHPDoc type expression.</returns>
    private string GetPhpDocType(IrType irType) => ResolveAlias(irType) switch
    {
        IrPrimitiveType p      => GetPhpDocPrimitive(p.PrimitiveKind),
        IrArrayType arr        => $"array<{GetPhpDocType(arr.ElementType)}>",
        IrDictionaryType dict  => $"array<{GetPhpDocType(dict.KeyType)}, {GetPhpDocType(dict.ValueType)}>",
        IrNullableType n       => $"{GetPhpDocType(n.InnerType)}|null",
        IrOptionalType o       => GetPhpDocType(o.InnerType),
        IrModelReference r     => r.ModelName,
        IrUnionType u          => string.Join("|", u.Types.Select(GetPhpDocType)),
        IrIntersectionType i   => string.Join("&", i.Types.Select(GetPhpDocType)),
        _ => "mixed",
    };

    /// <summary>Maps a primitive kind to its PHPDoc representation.</summary>
    /// <param name="kind">The primitive kind.</param>
    /// <returns>The type written in PHPDoc.</returns>
    private static string GetPhpDocPrimitive(IrPrimitiveKind kind) => kind switch
    {
        IrPrimitiveKind.String                                          => "string",
        IrPrimitiveKind.Integer or IrPrimitiveKind.Long                 => "int",
        IrPrimitiveKind.Number                                          => "float",
        IrPrimitiveKind.Boolean                                         => "bool",
        IrPrimitiveKind.Date or IrPrimitiveKind.DateTime or IrPrimitiveKind.Time
                                                                        => "\\DateTimeImmutable",
        IrPrimitiveKind.Uuid                                            => "string",
        IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File
                                                                        => "\\SplFileInfo",
        IrPrimitiveKind.Any                                             => "mixed",
        IrPrimitiveKind.Void                                            => "void",
        IrPrimitiveKind.Null                                            => "null",
        _ => "mixed",
    };
}
