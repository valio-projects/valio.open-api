using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;

namespace ValIO.Generators.CSharp.Tests.TypeMappers;

/// <summary>
/// Exhaustive C# IR type-mapper coverage:
/// - all 14 primitives,
/// - composites (arrays, dictionaries, nullable and optional wrappers),
/// - unions and intersections require a faithful representation,
/// - import-target is always null (C# uses namespaces).
/// </summary>
[TestFixture]
public class CSharpIrTypeMapperTests
{
    /// <summary>Maps normalized types using the canonical C# representation.</summary>
    private readonly CSharpIrTypeMapper _mapper = new();

    /// <summary>Creates a primitive IR type for one mapping case.</summary>
    /// <param name="k">The semantic primitive kind.</param>
    /// <returns>The normalized type.</returns>
    private static IrPrimitiveType Prim(IrPrimitiveKind k) => new() { PrimitiveKind = k };

    /// <summary>Maps semantic primitives to CLR types shared by generated models and clients, including MultipartFile for form data.</summary>
    /// <param name="kind">The semantic primitive kind.</param>
    /// <param name="expected">The C# type name expected in generated source.</param>
    [TestCase(IrPrimitiveKind.String,    "string")]
    [TestCase(IrPrimitiveKind.Integer,   "int")]
    [TestCase(IrPrimitiveKind.Long,      "long")]
    [TestCase(IrPrimitiveKind.Number,    "double")]
    [TestCase(IrPrimitiveKind.Boolean,   "bool")]
    [TestCase(IrPrimitiveKind.Date,      "DateOnly")]
    [TestCase(IrPrimitiveKind.DateTime,  "DateTime")]
    [TestCase(IrPrimitiveKind.Time,      "TimeOnly")]
    [TestCase(IrPrimitiveKind.Uuid,      "Guid")]
    [TestCase(IrPrimitiveKind.File,      "MultipartFile")]
    [TestCase(IrPrimitiveKind.Any,       "object")]
    [TestCase(IrPrimitiveKind.Void,      "void")]
    public void Primitives_MapToExpectedCSharpType(IrPrimitiveKind kind, string expected)
    {
        var t = (SimpleTypeNode)_mapper.MapType(Prim(kind));
        t.Name.Name.Should().Be(expected);
    }

    /// <summary>Preserves numeric widths and signedness through optional and nullable wrappers.</summary>
    /// <param name="kind">The normalized numeric primitive.</param>
    /// <param name="format">The OpenAPI format or alias.</param>
    /// <param name="expected">The exact CLR keyword for the mapped value.</param>
    [TestCase(IrPrimitiveKind.Integer, "int8", "sbyte")]
    [TestCase(IrPrimitiveKind.Integer, "sbyte", "sbyte")]
    [TestCase(IrPrimitiveKind.Integer, "uint8", "byte")]
    [TestCase(IrPrimitiveKind.Integer, "int16", "short")]
    [TestCase(IrPrimitiveKind.Integer, "short", "short")]
    [TestCase(IrPrimitiveKind.Integer, "uint16", "ushort")]
    [TestCase(IrPrimitiveKind.Integer, "ushort", "ushort")]
    [TestCase(IrPrimitiveKind.Integer, "uint32", "uint")]
    [TestCase(IrPrimitiveKind.Integer, "int32", "int")]
    [TestCase(IrPrimitiveKind.Long, "uint64", "ulong")]
    [TestCase(IrPrimitiveKind.Number, "float", "float")]
    [TestCase(IrPrimitiveKind.Number, "decimal", "decimal")]
    [TestCase(IrPrimitiveKind.Number, "double", "double")]
    public void NumericFormats_PreserveTheirClrType(IrPrimitiveKind kind, string format, string expected)
    {
        var type = new IrPrimitiveType { PrimitiveKind = kind, Format = format };
        var wrapped = new IrOptionalType { InnerType = new IrNullableType { InnerType = type } };
        var mapped = _mapper.MapType(wrapped).Should().BeOfType<NullableTypeNode>().Which;
        mapped.InnerType.Should().BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be(expected);
    }

    /// <summary>Maps date-time to DateTimeOffset when the profile preserves the original UTC offset.</summary>
    [Test]
    public void DateTimeOffsetOption_UsesOffsetPreservingClrType()
    {
        var type = (SimpleTypeNode)new CSharpIrTypeMapper(useDateTimeOffset: true).MapType(Prim(IrPrimitiveKind.DateTime));
        type.Name.Name.Should().Be("DateTimeOffset");
    }

    /// <summary>Reuses an external closed generic wherever a mapped schema is referenced.</summary>
    [Test]
    public void ExternalTypeBinding_UsesClosedGenericClrType()
    {
        const string schemaName = "RestApiSuccessResponseOfShipment";
        const string clrType = "global::Contracts.RestApiSuccessResponse<global::Generated.Shipment>";
        var mapper = new CSharpIrTypeMapper(externalTypes: new Dictionary<string, string> { [schemaName] = clrType });

        var type = (SimpleTypeNode)mapper.MapType(new IrModelReference { ModelName = schemaName });

        type.Name.Name.Should().Be(clrType);
    }

    /// <summary>Represents byte arrays structurally so visitors can traverse their element type.</summary>
    /// <param name="kind">The binary schema kind.</param>
    [TestCase(IrPrimitiveKind.Binary)]
    [TestCase(IrPrimitiveKind.ByteArray)]
    public void Binary_UsesArraySyntax(IrPrimitiveKind kind)
    {
        var mapped = _mapper.MapType(Prim(kind)).Should().BeOfType<ArrayTypeNode>().Subject;

        mapped.ElementType.Should().BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be("byte");
    }

    /// <summary>Prevents a numeric array from entering byte-array Base64 or multipart file converters.</summary>
    [Test]
    public void UInt8Array_UsesANumericListWhileNullableElementsKeepArraySyntax()
    {
        var octet = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Format = "uint8" };
        var list = _mapper.MapType(new IrArrayType { ElementType = octet }).Should().BeOfType<GenericTypeNode>().Which;
        list.Name.Name.Should().Be("global::System.Collections.Generic.List");
        list.TypeArguments.Single().Should().BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be("byte");

        var nullable = new IrArrayType { ElementType = new IrNullableType { InnerType = octet } };
        var array = _mapper.MapType(nullable).Should().BeOfType<ArrayTypeNode>().Which;
        array.ElementType.Should().BeOfType<NullableTypeNode>().Which.InnerType.Should()
            .BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be("byte");
    }

    /// <summary>Preserves the array representation emitted by generated C# models.</summary>
    [Test]
    public void Array_UsesTheGeneratedArrayRepresentation()
    {
        var t = new IrArrayType { ElementType = Prim(IrPrimitiveKind.String) };
        var array = (ArrayTypeNode)_mapper.MapType(t);
        ((SimpleTypeNode)array.ElementType).Name.Name.Should().Be("string");
    }

    /// <summary>Uses the shared dictionary syntax node with both mapped argument types.</summary>
    [Test]
    public void Dictionary_UsesTheSharedDictionaryNode()
    {
        var t = new IrDictionaryType
        {
            KeyType = Prim(IrPrimitiveKind.String),
            ValueType = new IrModelReference { ModelName = "Pet" },
        };
        var dictionary = (DictionaryTypeNode)_mapper.MapType(t);
        ((SimpleTypeNode)dictionary.KeyType).Name.Name.Should().Be("string");
        ((SimpleTypeNode)dictionary.ValueType).Name.Name.Should().Be("Pet");
    }

    /// <summary>Preserves an explicitly nullable value type.</summary>
    [Test]
    public void Nullable_WrapsAsNullableType()
    {
        var t = new IrNullableType { InnerType = Prim(IrPrimitiveKind.Integer) };
        _mapper.MapType(t).Should().BeOfType<NullableTypeNode>();
    }

    /// <summary>Keeps optionality separate from the C# value type.</summary>
    [Test]
    public void Optional_StripsWrapper()
    {
        var t = new IrOptionalType { InnerType = Prim(IrPrimitiveKind.Boolean) };
        ((SimpleTypeNode)_mapper.MapType(t)).Name.Name.Should().Be("bool");
    }

    /// <summary>Preserves the normalized model identifier.</summary>
    [Test]
    public void ModelReference_KeepsClassName()
    {
        var t = new IrModelReference { ModelName = "Pet" };
        ((SimpleTypeNode)_mapper.MapType(t)).Name.Name.Should().Be("Pet");
    }

    /// <summary>Maps inclusive primitive choices through a checked wrapper whose type records the alternatives.</summary>
    [Test]
    public void InclusivePrimitiveUnionPreservesTheDeclaredAlternatives()
    {
        var t = new IrUnionType { Types = [Prim(IrPrimitiveKind.String), Prim(IrPrimitiveKind.Integer)] };
        var type = _mapper.MapType(t).Should().BeOfType<GenericTypeNode>().Subject;
        type.Name.Name.Should().Be("ValioJsonPrimitive");
        var choices = type.TypeArguments.Single().Should().BeOfType<GenericTypeNode>().Subject;
        choices.Name.Name.Should().Be("global::System.ValueTuple");
        choices.TypeArguments.Cast<SimpleTypeNode>().Select(member => member.Name.Name).Should().Equal("string", "int");
    }

    /// <summary>Preserves the exclusive matching requirement for overlapping oneOf alternatives.</summary>
    [Test]
    public void ExclusiveUnionRequiresAJsonValueRepresentation()
    {
        var t = new IrUnionType { Kind = IrUnionKind.OneOf, Types = [Prim(IrPrimitiveKind.Number), Prim(IrPrimitiveKind.Integer)] };
        var map = () => _mapper.MapType(t);
        map.Should().Throw<NotSupportedException>().WithMessage("*JSON converter*");
    }

    /// <summary>Rejects an intersection instead of silently dropping its second member.</summary>
    [Test]
    public void Intersection_RequiresAComposedModel()
    {
        var t = new IrIntersectionType
        {
            Types = [new IrModelReference { ModelName = "A" }, new IrModelReference { ModelName = "B" }]
        };
        var map = () => _mapper.MapType(t);
        map.Should().Throw<NotSupportedException>().WithMessage("*composed model*");
    }

    /// <summary>Avoids file imports for C# namespace-based references.</summary>
    [Test]
    public void GetImportTarget_AlwaysNull_CSharpUsesNamespaces()
    {
        _mapper.GetImportTarget(new IrModelReference { ModelName = "Pet" }).Should().BeNull();
        _mapper.GetImportTarget(Prim(IrPrimitiveKind.Uuid)).Should().BeNull();
        _mapper.GetImportTarget(new IrArrayType { ElementType = Prim(IrPrimitiveKind.String) }).Should().BeNull();
    }

    /// <summary>Recognizes explicitly optional schema properties.</summary>
    [Test]
    public void IsOptionalInLanguage_OptionalType_True()
    {
        var p = new IrProperty
        {
            Name = "x", OriginalName = "x",
            Type = new IrOptionalType { InnerType = Prim(IrPrimitiveKind.String) },
            IsRequired = true,
        };
        _mapper.IsOptionalInLanguage(p).Should().BeTrue();
    }

    /// <summary>Recognizes properties omitted from the schema required set.</summary>
    [Test]
    public void IsOptionalInLanguage_NotRequired_True()
    {
        var p = new IrProperty
        {
            Name = "x", OriginalName = "x",
            Type = Prim(IrPrimitiveKind.String), IsRequired = false,
        };
        _mapper.IsOptionalInLanguage(p).Should().BeTrue();
    }

    /// <summary>Retains required properties without optional wrappers.</summary>
    [Test]
    public void IsOptionalInLanguage_RequiredAndPlain_False()
    {
        var p = new IrProperty
        {
            Name = "x", OriginalName = "x",
            Type = Prim(IrPrimitiveKind.String), IsRequired = true,
        };
        _mapper.IsOptionalInLanguage(p).Should().BeFalse();
    }
}
