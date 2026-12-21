using System.Text;
using System.Text.Json.Nodes;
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
            Values = [new() { Name = "First", Value = "First" }]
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

    /// <summary>Verifies exact OpenAPI tokens in JSON while preserving typed, explicitly encoded route parameters.</summary>
    /// <param name="kind">The declared wire type of the enum.</param>
    /// <param name="json">The literal carried by the OpenAPI reader.</param>
    /// <param name="member">The generated member name.</param>
    /// <param name="text">The original spelling used for HTTP substitution.</param>
    [TestCase(IrEnumBaseType.String, "\"in-use\"", "InUse", "in-use")]
    [TestCase(IrEnumBaseType.Integer, "404", "NotFound", "404")]
    public void NonNativeEnumValuesKeepTheirJsonTypeAndWireSpelling(IrEnumBaseType kind, string json, string member, string text)
    {
        var type = new IrModelReference { ModelName = "Status" };
        var declaration = new IrEnum
        {
            Name = type.ModelName, BaseType = kind, Values = [new() { Name = member, Value = JsonNode.Parse(json)! }]
        };
        var model = new IrModel { Name = "Envelope", Properties = [Field("Status", "status", type),
            Field("History", "history", new IrArrayType { ElementType = type })] };
        var operation = new IrOperation
        {
            MethodName = "Write", HttpMethod = "POST", Path = "/jobs/{status}",
            PathParameters = [new() { Name = "Status", OriginalName = "status", Type = type, IsRequired = true }],
            QueryParameters = [], HeaderParameters = [],
            RequestBody = new() { Type = type, IsRequired = true, ContentType = "application/json" },
            Responses = [new() { StatusCode = "200", Type = type, ContentTypes = ["application/json"] }]
        };
        var context = CppDocumentContextFactory.Create(models: [model], enums: [declaration]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        var client = new IrClient { Name = "Jobs", Operations = [operation] };
        renderer.Render(builder.BuildModelHeader(model)).Should()
            .Contain("FValIOJsonValue Status;").And.Contain("TArray<FValIOJsonValue> History;");
        renderer.Render(builder.BuildParamsHeader(operation, client.Name)).Should()
            .Contain($"EStatus Status = EStatus::{member};").And.Contain("FValIOJsonValue Body;");
        renderer.Render(builder.BuildResultHeader(operation, client.Name)).Should().Contain("FValIOJsonValue SuccessBody;");
        renderer.Render(builder.BuildEndpointFiles(client, operation).Source).Should()
            .Contain($"EStatus::{member} ? TEXT(\"{text}\")").And.Contain("request.body.enum_value")
            .And.Contain("response.SuccessBody.enum_value");
        if (kind == IrEnumBaseType.Integer)
            UETypeMapper.EnumNumber(declaration.Values[0]).Should().Be(404);
    }

    /// <summary>A byte-sized reflected enum cannot encode more than 255 values and UHT's maximum sentinel.</summary>
    [Test]
    public void OversizedEnumsUseNativeAliasesAndConcreteJsonProperties()
    {
        var declaration = new IrEnum
        {
            Name = "Large", BaseType = IrEnumBaseType.String,
            Values = Enumerable.Range(0, 256).Select(index => new IrEnumValue
                { Name = $"State{index}", Value = $"State{index}" }).ToArray()
        };
        var context = CppDocumentContextFactory.Create(enums: [declaration]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        renderer.Render(builder.BuildEnumHeader(declaration)).Should()
            .Contain("using ELarge = FValIOJsonValue;").And.NotContain(".generated.h").And.NotContain("UENUM(");
    }

    /// <summary>Checks native editor limits and escaped validation metadata on model fields.</summary>
    [Test, SetCulture("ru-RU")]
    public void ModelControlsExposeExactConstraintMetadata()
    {
        var amount = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number };
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var header = Model(
            new IrProperty(Field("Ratio", "ratio", amount)) { Constraints = new() { Min = 0.25m, Max = 4.5m, MultipleOf = 0.25m } },
            new IrProperty(Field("Label", "label", text)) { Constraints = new() { MinLength = 2, MaxLength = 8, Pattern = @"^\d+$" } },
            new IrProperty(Field("Tags", "tags", new IrArrayType { ElementType = text }))
                { Constraints = new() { MinItems = 0, MaxItems = 4, UniqueItems = true } },
            new IrProperty(Field("Map", "map", new IrDictionaryType { KeyType = text, ValueType = Integer }))
                { Constraints = new() { MinProperties = 1, MaxProperties = 3 } });
        var date = Model(new IrProperty(Field("Day", "day", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Date }))
            { Constraints = new() { MaxLength = 10 } });
        date.Should().Contain(", MaxLength = \"10\"");
        header.Should().Contain("ClampMin = \"0.25\"").And.Contain("UIMin = \"0.25\"")
            .And.Contain("ClampMax = \"4.5\"").And.Contain("UIMax = \"4.5\"").And.Contain("Delta = \"0.25\"")
            .And.Contain("ValIOMinLength = \"2\"").And.Contain("ValIOMaxLength = \"8\"")
            .And.NotContain(", MaxLength = \"8\"")
            .And.Contain("ValIOPattern = \"^\\\\d+$\"")
            .And.Contain("ValIOMinItems = \"0\"").And.Contain("ValIOMaxItems = \"4\"").And.Contain("ValIOUniqueItems = \"true\"")
            .And.Contain("ValIOMinProperties = \"1\"").And.Contain("ValIOMaxProperties = \"3\"");
    }

    /// <summary>Checks that UHT accepts the native controls for both sides of zero and very large limits.</summary>
    [Test, SetCulture("ru-RU")]
    public void EditorClampLiteralsAvoidExponentsWithoutRoundingOpenBoundsToZero()
    {
        var number = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number };
        var header = Model(
            new IrProperty(Field("Positive", "positive", number)) { Constraints = new() { ExclusiveMin = 0, Max = 1e22m } },
            new IrProperty(Field("Negative", "negative", number)) { Constraints = new() { Min = -1.23e-7m, ExclusiveMax = 0 } });
        var epsilon = "0." + new string('0', 323) + "5";
        header.Should().Contain($"ClampMin = \"{epsilon}\"").And.Contain($"UIMax = \"-{epsilon}\"")
            .And.Contain("ClampMax = \"10000000000000000000000\"").And.Contain("UIMin = \"-0.000000123\"");
    }

    /// <summary>Checks integer open bounds, including the native limits of unsigned HTTP parameters.</summary>
    [Test]
    public void QueryParametersExposeTheNearestInclusiveIntegerEditorBounds()
    {
        var parameters = new IrOperation
        {
            MethodName = "List", Path = "/jobs", HttpMethod = "GET",
            PathParameters = [], HeaderParameters = [], Responses = [],
            QueryParameters =
            [
                new() { Name = "Limit", Type = Integer, IsRequired = false,
                    Constraints = new() { ExclusiveMin = 0, ExclusiveMax = 8.5m } },
                new() { Name = "Index", IsRequired = true,
                    Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Format = "uint32" } }
            ]
        };
        var builder = new CppAstBuilder(new CppGenerationOptions(), CppDocumentContextFactory.Create());
        new CppAstRenderer().Render(builder.BuildParamsHeader(parameters, "Jobs")).Should()
            .Contain("ValIOExclusiveMinimum = \"0\"").And.Contain("ValIOExclusiveMaximum = \"8.5\"")
            .And.Contain("ClampMin = \"1\"").And.Contain("ClampMax = \"8\"")
            .And.Contain("UIMin = \"0\"").And.Contain("UIMax = \"4294967295\"");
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
