using System.Text;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Services;
using ValIO.Generators.Cpp.Tests.TestHelpers;

namespace ValIO.Generators.Cpp.Tests.Services;

/// <summary>Exercises the shared reflected field contract used by generated native DTOs and Blueprint inputs.</summary>
[TestFixture]
public sealed class UEFieldPresenceTests
{
    /// <summary>A scalar with a meaningful zero value.</summary>
    private static readonly IrPrimitiveType Integer = new() { PrimitiveKind = IrPrimitiveKind.Integer };

    /// <summary>A dynamic value whose JSON kind must survive round trips.</summary>
    private static readonly IrPrimitiveType Any = new() { PrimitiveKind = IrPrimitiveKind.Any };

    /// <summary>Builds a reflected model with a finalized dependency graph.</summary>
    /// <param name="fields">The complete set of properties in source order.</param>
    /// <returns>The generated Unreal header.</returns>
    private static string Model(params IrProperty[] fields)
    {
        var model = new IrModel { Name = "Example", Properties = fields };
        var context = CppDocumentContextFactory.Create(models: [model]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        return new CppAstRenderer().Render(builder.BuildModelHeader(model));
    }

    /// <summary>Creates one property with an independently specified JSON key and required flag.</summary>
    /// <param name="name">The final Unreal field name.</param>
    /// <param name="wire">The exact JSON property name.</param>
    /// <param name="type">The input IR type.</param>
    /// <param name="required">Whether the schema requires this key.</param>
    /// <returns>The property declaration to render.</returns>
    private static IrProperty Field(string name, string wire, IrType type, bool required = true) =>
        new() { Name = name, OriginalName = wire, Type = type, IsRequired = required };

    /// <summary>Checks each allowed field state and preserves the original aggregate value positions.</summary>
    [Test]
    public void ModelKeepsNativeFieldsAheadOfTransientPresencePins()
    {
        var nullable = new IrNullableType { InnerType = Integer };
        var header = Model(
            Field("Id", "id", Integer),
            Field("Count", "count", Integer, required: false),
            Field("Limit", "limit", nullable),
            Field("Offset", "offset", new IrOptionalType { InnerType = nullable }),
            Field("Payload", "payload", Any));
        header.Should().Contain("int32 Count = 0;").And.Contain("int32 Limit = 0;")
            .And.Contain("FValIOJsonValue Payload;")
            .And.Contain("UPROPERTY(Transient, BlueprintReadWrite", Exactly.Times(4))
            .And.Contain("DisplayAfter = \"Count\"")
            .And.Contain("EValIOFieldPresence ValIOOptionalPresenceX_636F756E74_Count = EValIOFieldPresence::Auto;")
            .And.Contain("ValIONullablePresenceX_6C696D6974_Limit").And.Contain("ValIOOptionalNullablePresenceX_6F6666736574_Offset")
            .And.Contain("Null sends an explicit JSON null.")
            .And.Contain("ValIORequiredPresenceX_7061796C6F6164_Payload")
            .And.Contain("ValIORequiredPresenceX_6964_Id").And.Contain("UPROPERTY(Transient)", Exactly.Once())
            .And.NotContain("TOptional<");
        header.IndexOf("FValIOJsonValue Payload;", StringComparison.Ordinal)
            .Should().BeLessThan(header.IndexOf("EValIOFieldPresence", StringComparison.Ordinal));
        var includes = header.Split('\n').Where(line => line.StartsWith("#include", StringComparison.Ordinal)).ToArray();
        includes.Should().ContainSingle(line => line.Contains(UETypeMapper.JsonValueHeader, StringComparison.Ordinal));
        includes.Last().Trim().Should().EndWith(".generated.h\"");
        Model(Field("Id", "id", Integer)).Should().Contain(UETypeMapper.JsonValueHeader);
        Model().Should().NotContain(UETypeMapper.JsonValueHeader);
    }

    /// <summary>Keeps the declared enum type and initializes it to the first generated Unreal value.</summary>
    [Test]
    public void OptionalEnumsHaveDeterministicNativeDefaults()
    {
        var mode = new IrEnum
        {
            Name = "Mode", BaseType = IrEnumBaseType.String,
            Values = [new() { Name = "First", Value = "first" }]
        };
        var model = new IrModel
        {
            Name = "Example",
            Properties = [Field("Mode", "mode", new IrModelReference { ModelName = "Mode" }, required: false)]
        };
        var context = CppDocumentContextFactory.Create(models: [model], enums: [mode]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        new CppAstRenderer().Render(builder.BuildModelHeader(model)).Should()
            .Contain("EMode Mode = EMode::First;").And.Contain("ValIOOptionalPresenceX_6D6F6465_Mode");
    }

    /// <summary>Rejects dictionary keys that cannot be reflected as hashable Unreal types.</summary>
    [Test]
    public void DynamicMapKeysHaveAnExplicitDiagnostic()
    {
        var map = new IrDictionaryType { KeyType = Any, ValueType = Integer };
        Action render = () => Model(Field("Lookup", "lookup", map));
        render.Should().Throw<NotSupportedException>().WithMessage("*TMap keys*");
    }

    /// <summary>Checks reversible shipped names independently of editor metadata and platform case folding.</summary>
    /// <param name="field">The sanitized native identifier.</param>
    /// <param name="key">The original JSON key.</param>
    [TestCase("UserID", "user_ID")]
    [TestCase("OwnerID", "ownerId")]
    [TestCase("HttpStatus", "httpStatus")]
    [TestCase("AssetURL", "asset-url")]
    [TestCase("DisplayName", "имя_игрока")]
    [TestCase("Code", "a.b/🎮")]
    public void WireNamesRoundTripWithoutEditorMetadata(string field, string key)
    {
        var encoded = Convert.ToHexString(Encoding.UTF8.GetBytes(key));
        var header = Model(Field(field, key, new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Uuid }));
        header.Should().Contain($"FGuid {field};").And.Contain($"ValIORequiredPresenceX_{encoded}_{field}");
        UETypeMapper.PresenceName(field, Integer, true).Should().BeNull();
    }

    /// <summary>Rejects lossy name conversions and collisions before Unreal Header Tool runs.</summary>
    [Test]
    public void UnrepresentableNamesProduceExplicitDiagnostics()
    {
        Action duplicate = () => Model(Field("UserID", "ID", Integer), Field("UserId", "id", Integer));
        duplicate.Should().Throw<NotSupportedException>().WithMessage("*Unreal property*");
        Action tooLong = () => UETypeMapper.PresenceName("Value", Integer, true, new string('a', 510));
        tooLong.Should().Throw<NotSupportedException>().WithMessage("*FName*");
        Action invalid = () => UETypeMapper.PresenceName("Value", Integer, true, "\ud800");
        invalid.Should().Throw<NotSupportedException>().WithMessage("*surrogate*");
    }

    /// <summary>Checks that only unsupported collection slots fall back to a dynamic JSON value.</summary>
    [Test]
    public void NestedContainersAndNullableElementsRetainTheirJsonValues()
    {
        var inner = new IrArrayType { ElementType = Integer };
        var map = new IrDictionaryType
        {
            KeyType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
            ValueType = new IrNullableType { InnerType = Integer }
        };
        var header = Model(Field("Numbers", "numbers", inner), Field("Grid", "grid", new IrArrayType { ElementType = inner }),
            Field("Lookup", "lookup", map), Field("Values", "values", new IrArrayType { ElementType = Any }));
        header.Should().Contain("TArray<int32> Numbers;").And.Contain("TArray<FValIOJsonValue> Grid;")
            .And.Contain("TMap<FString, FValIOJsonValue> Lookup;").And.Contain("TArray<FValIOJsonValue> Values;")
            .And.NotContain("TArray<TArray").And.Contain("UPROPERTY(Transient)", Exactly.Times(4));
    }

    /// <summary>Preserves the native scalar type for a single concrete branch with an explicit null alternative.</summary>
    [Test]
    public void NullableUnionUsesConcreteScalarAndIndependentNullState()
    {
        var union = new IrUnionType { Types = [new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null }, Integer] };
        var same = new IrIntersectionType { Types = [Integer, new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }] };
        Model(Field("Size", "size", union), Field("Total", "total", same)).Should()
            .Contain("int32 Size = 0;").And.Contain("ValIONullablePresenceX_73697A65_Size")
            .And.Contain("int32 Total = 0;").And.Contain("ValIORequiredPresenceX_746F74616C_Total");
    }

    /// <summary>Checks that grouped forms and scalar inputs use the same contract as flat payloads.</summary>
    [Test]
    public void FlatAndGroupedParametersUseTheReflectedMemberName()
    {
        var builder = new CppAstBuilder(new CppGenerationOptions(), CppDocumentContextFactory.Create());
        var renderer = new CppAstRenderer();
        var operation = new IrOperation
        {
            MethodName = "Save", Path = "/records", HttpMethod = "POST",
            PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = [],
            RequestBody = new() { Type = Any, IsRequired = false, ContentType = "application/json" }
        };
        renderer.Render(builder.BuildParamsHeader(operation, "Records")).Should()
            .Contain("FValIOJsonValue Body;").And.Contain("ValIOOptionalPresence_Body")
            .And.Contain("UPROPERTY(Transient, EditAnywhere, BlueprintReadWrite");
        var grouped = new IrOperation(operation)
        {
            HeaderParameters = [new() { Name = "Trace", OriginalName = "X-Trace",
                Type = new IrNullableType { InnerType = Integer }, IsRequired = false }],
            RequestBody = new() { Type = new IrModelReference { ModelName = "Fields" },
                IsRequired = false, ContentType = "application/x-www-form-urlencoded" }
        };
        renderer.Render(builder.BuildParamsHeader(grouped, "Records")).Should()
            .Contain("ValIOOptionalPresence_Form").And.Contain("ValIOOptionalNullablePresence_Trace")
            .And.Contain("This input cannot represent JSON null.")
            .And.NotContain("ValIOOptionalPresenceX_");
    }
}
