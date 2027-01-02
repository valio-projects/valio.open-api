using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Interfaces;

namespace ValIO.Generators.CSharp;

/// <summary>
/// Maps IR types to C#-specific AST type nodes.
/// </summary>
/// <param name="useDateTimeOffset">Whether to preserve time zone offsets for date-time values.</param>
/// <param name="externalTypes">Existing CLR contracts keyed by generated schema identifier.</param>
public sealed class CSharpIrTypeMapper(bool useDateTimeOffset = false,
    IReadOnlyDictionary<string, string>? externalTypes = null) : IIrTypeMapper
{
    /// <summary>Tracks use of the checked JSON primitive representation in the mapped declarations.</summary>
    /// <value>True once a model or client requires the shared scalar converter.</value>
    internal bool UsesJsonPrimitive { get; private set; }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">The IR type is null.</exception>
    /// <exception cref="NotSupportedException">The IR type has no C# representation.</exception>
    /// <exception cref="InvalidOperationException">An intersection contains no types.</exception>
    public TypeNode MapType(IrType irType)
    {
        ArgumentNullException.ThrowIfNull(irType);
        return irType switch
        {
            IrPrimitiveType primitive => MapPrimitive(primitive),
            IrArrayType array => MapArray(array),
            IrDictionaryType dictionary => new DictionaryTypeNode(MapType(dictionary.KeyType), MapType(dictionary.ValueType)),
            IrNullableType nullable => MapNullable(nullable),
            IrOptionalType optional => MapType(optional.InnerType),
            IrModelReference reference => new SimpleTypeNode(new IdentifierNode(
                externalTypes?.GetValueOrDefault(reference.ModelName) ?? reference.ModelName)),
            IrUnionType { Types.Count: 1 } union => MapType(union.Types[0]),
            IrUnionType union when IsJsonPrimitive(union) => MapJsonPrimitive(union),
            IrUnionType => throw new NotSupportedException("C# union values require an explicit result type and JSON converter, which are not implemented."),
            IrIntersectionType { Types.Count: 1 } intersection => MapType(intersection.Types[0]),
            IrIntersectionType { Types.Count: 0 } => throw new InvalidOperationException("Intersection type must have at least one type."),
            IrIntersectionType => throw new NotSupportedException("C# intersection values require a composed model, which cannot be represented by selecting one member."),
            _ => throw new NotSupportedException($"IR type {irType.GetType().Name} is not supported by C#.")
        };
    }

    /// <summary>Recognizes inclusive mixed primitive schemas with no independent branch assertions.</summary>
    /// <param name="type">The unwrapped wire type.</param>
    /// <returns>True when the permitted tokens and numeric domains fully describe the alternatives.</returns>
    internal static bool IsJsonPrimitive(IrType type) =>
        type is IrUnionType { Kind: IrUnionKind.AnyOf, Types.Count: >= 2 and <= 4 } union &&
        union.Types.All(member => member is IrPrimitiveType
        {
            Constraints: null, AcceptsNumericString: false,
            PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Boolean or IrPrimitiveKind.Integer
                or IrPrimitiveKind.Long or IrPrimitiveKind.Number
        });

    /// <summary>Encodes the allowed CLR alternatives in one closed type so nested collections keep their converter.</summary>
    /// <param name="union">The inclusive primitive alternatives from the schema.</param>
    /// <returns>A checked JSON value with a tuple of allowed types as its type argument.</returns>
    private GenericTypeNode MapJsonPrimitive(IrUnionType union)
    {
        UsesJsonPrimitive = true;
        var choices = union.Types.Select(MapType).ToArray();
        return new GenericTypeNode(new IdentifierNode("ValioJsonPrimitive"),
            [new GenericTypeNode(new IdentifierNode("global::System.ValueTuple"), choices)]);
    }

    /// <summary>Maps the primitive kind once for every C# generation entry point.</summary>
    /// <param name="p">The normalized primitive type.</param>
    /// <returns>The C# type used by model and client builders.</returns>
    private TypeNode MapPrimitive(IrPrimitiveType p) => p.PrimitiveKind switch
    {
        IrPrimitiveKind.String   => new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
        IrPrimitiveKind.Integer or IrPrimitiveKind.Long =>
            new SimpleTypeNode(new IdentifierNode(IntegerType(p.PrimitiveKind, p.Format).Name), isPrimitive: true),
        IrPrimitiveKind.Number   => new SimpleTypeNode(new IdentifierNode(p.Format switch
        {
            "decimal" => "decimal",
            "float" => "float",
            _ => "double"
        }), isPrimitive: true),
        IrPrimitiveKind.Boolean  => new SimpleTypeNode(new IdentifierNode("bool"), isPrimitive: true),
        IrPrimitiveKind.Date     => new SimpleTypeNode(new IdentifierNode("DateOnly"), isPrimitive: true),
        IrPrimitiveKind.DateTime => new SimpleTypeNode(new IdentifierNode(useDateTimeOffset ? "DateTimeOffset" : "DateTime"), isPrimitive: true),
        IrPrimitiveKind.Time     => new SimpleTypeNode(new IdentifierNode("TimeOnly"), isPrimitive: true),
        IrPrimitiveKind.Uuid     => new SimpleTypeNode(new IdentifierNode("Guid"), isPrimitive: true),
        IrPrimitiveKind.Binary   => new ArrayTypeNode(new SimpleTypeNode(new IdentifierNode("byte"), isPrimitive: true)),
        IrPrimitiveKind.ByteArray => new ArrayTypeNode(new SimpleTypeNode(new IdentifierNode("byte"), isPrimitive: true)),
        IrPrimitiveKind.File     => new SimpleTypeNode(new IdentifierNode("MultipartFile"), isPrimitive: false),
        IrPrimitiveKind.Any      => new SimpleTypeNode(new IdentifierNode("object")),
        IrPrimitiveKind.Void     => new SimpleTypeNode(new IdentifierNode("void"), isPrimitive: true),
        IrPrimitiveKind.Null     => new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("object"))),
        _                        => throw new NotSupportedException($"Primitive kind {p.PrimitiveKind} is not supported by C#.")
    };

    /// <summary>Shares the CLR integer domain between model types, client parameters, validators and literals.</summary>
    /// <param name="kind">The normalized integer or long primitive.</param>
    /// <param name="format">The normalized OpenAPI format, if present.</param>
    /// <returns>The C# keyword, exact inclusive limits and required literal suffix.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The primitive is not an integer.</exception>
    internal static (string Name, decimal Minimum, decimal Maximum, string Suffix) IntegerType(
        IrPrimitiveKind kind, string? format) => (kind, format) switch
    {
        (IrPrimitiveKind.Integer, "int8" or "sbyte") => ("sbyte", sbyte.MinValue, sbyte.MaxValue, ""),
        (IrPrimitiveKind.Integer, "uint8") => ("byte", byte.MinValue, byte.MaxValue, ""),
        (IrPrimitiveKind.Integer, "int16" or "short") => ("short", short.MinValue, short.MaxValue, ""),
        (IrPrimitiveKind.Integer, "uint16" or "ushort") => ("ushort", ushort.MinValue, ushort.MaxValue, ""),
        (IrPrimitiveKind.Integer, "uint32") => ("uint", uint.MinValue, uint.MaxValue, "U"),
        (IrPrimitiveKind.Integer, _) => ("int", int.MinValue, int.MaxValue, ""),
        (IrPrimitiveKind.Long, "uint64") => ("ulong", ulong.MinValue, ulong.MaxValue, "UL"),
        (IrPrimitiveKind.Long, _) => ("long", long.MinValue, long.MaxValue, "L"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Keeps arrays of numeric octets distinct from binary bodies and Base64 strings.</summary>
    /// <remarks>System.Text.Json reserves byte arrays for Base64. Nullable byte elements already avoid that converter.</remarks>
    /// <param name="array">An array schema with a numeric, scalar or composite element type.</param>
    /// <returns>A list for numeric byte elements and ordinary array syntax for every other element.</returns>
    private TypeNode MapArray(IrArrayType array)
    {
        var element = MapType(array.ElementType);
        return element is SimpleTypeNode { IsPrimitive: true, Name.Name: "byte" }
            ? new GenericTypeNode(new IdentifierNode("global::System.Collections.Generic.List"), [element])
            : new ArrayTypeNode(element);
    }

    /// <summary>Builds exactly one nullable wrapper around a mapped type.</summary>
    /// <param name="nullable">The nullable IR type, including nested wrappers.</param>
    /// <returns>A nullable C# type without duplicate question marks.</returns>
    private TypeNode MapNullable(IrNullableType nullable)
    {
        var inner = MapType(nullable.InnerType);
        return inner is NullableTypeNode ? inner : new NullableTypeNode(inner);
    }

    /// <inheritdoc/>
    public bool IsOptionalInLanguage(IrProperty property) =>
        property.Type is IrOptionalType || !property.IsRequired;

    /// <inheritdoc/>
    public string? GetImportTarget(IrType irType) => null; // C# uses namespaces, not imports
}
