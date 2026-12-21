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

/// <summary>Checks native initialization independently of the transport's omission and null semantics.</summary>
[TestFixture]
public sealed class UEInputDefaultTests
{
    /// <summary>Creates a native scalar with a default supplied by the containing property.</summary>
    /// <param name="name">The C++ field name.</param>
    /// <param name="kind">The underlying scalar kind.</param>
    /// <param name="value">The decoded schema default.</param>
    /// <param name="format">The optional width or wire format.</param>
    /// <returns>A property that can be omitted from an outgoing DTO.</returns>
    private static IrProperty Field(string name, IrPrimitiveKind kind, object value, string? format = null) => new()
    {
        Name = name, OriginalName = char.ToLowerInvariant(name[0]) + name[1..], IsRequired = false,
        Type = new IrPrimitiveType { PrimitiveKind = kind, Format = format },
        Constraints = new() { DefaultValue = value }
    };

    /// <summary>Uses the isolated builder to exercise scalar constant expressions before document binding.</summary>
    /// <param name="fields">The complete set of DTO members.</param>
    /// <returns>The rendered header from an isolated builder without a document rule registry.</returns>
    private static string IsolatedHeader(params IrProperty[] fields)
    {
        var model = new IrModel { Name = "Options", Properties = fields };
        var context = CppDocumentContextFactory.Create(models: [model]);
        var naming = new UENamingConvention();
        var builder = new UEModelAstBuilder(new UETypeMapper(naming, context), naming, new CppGenerationOptions(), context);
        return new CppAstRenderer().Render(builder.Build(model));
    }

    /// <summary>Preserves the full integer domain and initializes text and GUID data without locale conversion.</summary>
    [Test, SetCulture("ru-RU")]
    public void ScalarLiteralsPreserveWidthsAndJsonKinds()
    {
        var header = IsolatedHeader(
            Field("Minimum", IrPrimitiveKind.Long, long.MinValue),
            Field("Maximum", IrPrimitiveKind.Long, JsonNode.Parse("18446744073709551615")!, "uint64"),
            Field("Index", IrPrimitiveKind.Integer, uint.MaxValue, "uint32"),
            Field("Ratio", IrPrimitiveKind.Number, 0.125m),
            Field("Enabled", IrPrimitiveKind.Boolean, true),
            Field("Label", IrPrimitiveKind.String, "A \"quoted\" value"),
            Field("Key", IrPrimitiveKind.Uuid, "00112233-4455-6677-8899-aabbccddeeff"));
        header.Should().Contain("int64 Minimum = MIN_int64;")
            .And.Contain("FValIOJsonValue Maximum = FValIOJsonValue::FromUInt64(18446744073709551615ULL);")
            .And.Contain("int64 Index = 4294967295LL;").And.Contain("double Ratio = 0.125;")
            .And.Contain("bool Enabled = true;").And.Contain("FString Label = TEXT(\"A \\\"quoted\\\" value\");")
            .And.Contain("FGuid Key = FGuid(0x00112233u, 0x44556677u, 0x8899aabbu, 0xccddeeffu);")
            .And.Contain("= EValIOFieldPresence::Missing;", Exactly.Times(7));
    }

    /// <summary>Prevents an incorrect literal from silently narrowing to the wrong field value.</summary>
    [Test]
    public void UnrepresentableDefaultsFailBeforeCompilation()
    {
        Action negative = () => IsolatedHeader(Field("Index", IrPrimitiveKind.Integer, -1, "uint32"));
        Action oversized = () => IsolatedHeader(Field("Small", IrPrimitiveKind.Integer, 256, "uint8"));
        Action invalid = () => IsolatedHeader(Field("Enabled", IrPrimitiveKind.Boolean, "false"));
        negative.Should().Throw<NotSupportedException>();
        oversized.Should().Throw<NotSupportedException>();
        invalid.Should().Throw<NotSupportedException>();
    }

    /// <summary>Rejects defaults that would silently change at the native double boundary.</summary>
    /// <param name="token">The original decimal spelling from the contract.</param>
    [TestCase("9007199254740993")]
    [TestCase("-9007199254740993.0")]
    [TestCase("9007199254740993e0")]
    [TestCase("1e-400")]
    public void DoubleDefaultsCannotRoundAnIntegerOrUnderflow(string token)
    {
        Action render = () => IsolatedHeader(Field("Reading", IrPrimitiveKind.Number, JsonNode.Parse(token)!));
        render.Should().Throw<NotSupportedException>();
    }

    /// <summary>Retains exactly representable large doubles and alternate spellings of integer defaults.</summary>
    [Test, SetCulture("ru-RU")]
    public void EquivalentNumericTokensInitializeTheSameNativeValues()
    {
        var header = IsolatedHeader(
            Field("Boundary", IrPrimitiveKind.Number, JsonNode.Parse("9007199254740992.0")!),
            Field("Zero", IrPrimitiveKind.Number, JsonNode.Parse("0e-400")!),
            Field("Count", IrPrimitiveKind.Integer, JsonNode.Parse("4.0")!),
            Field("Index", IrPrimitiveKind.Long, JsonNode.Parse("19e2")!, "uint64"));
        header.Should().Contain("9007199254740992.0").And.Contain("Zero = 0.0;")
            .And.Contain("Count = 4;").And.Contain("FromUInt64(1900ULL)");
    }

    /// <summary>Separates required null from optional null and an ordinary zero with no annotation.</summary>
    [Test]
    public void ExplicitNullInitializesPresenceWithoutInventingAValue()
    {
        var field = new IrProperty
        {
            Name = "Limit", OriginalName = "limit", IsRequired = true,
            Type = new IrNullableType { InnerType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer } },
            Constraints = new() { IsExplicitNullDefault = true }
        };
        IsolatedHeader(field).Should().Contain("_Limit = EValIOFieldPresence::Null;");
        IsolatedHeader(new IrProperty(field) { IsRequired = false }).Should().Contain("_Limit = EValIOFieldPresence::Missing;");
        IsolatedHeader(new IrProperty(field) { IsRequired = false, Constraints = null }).Should()
            .Contain("_Limit = EValIOFieldPresence::Auto;");
    }

    /// <summary>Uses the reference-specific initializer while retaining the shared scalar's editor bounds.</summary>
    [Test]
    public void ScalarAliasWithALocalDefaultRetainsNamedRulesAcrossProjections()
    {
        var scalar = new IrModel
        {
            Name = "PageSize", Properties = [],
            ScalarType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer },
            Constraints = new() { Min = 1, Max = 100, DefaultValue = 10 }
        };
        var options = new IrModel
        {
            Name = "Options", Properties = [new()
            {
                Name = "Size", OriginalName = "size", IsRequired = false,
                Type = new IrModelReference { ModelName = scalar.Name, Constraints = new() { DefaultValue = 20 } }
            }]
        };
        var context = CppDocumentContextFactory.Create(models: [scalar, options]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        new CppAstRenderer().Render(builder.BuildModelHeader(options)).Should()
            .Contain("int32 Size = FMODULERules::Options_Size_DefaultValue;")
            .And.Contain("ClampMin = \"1\"").And.Contain("ClampMax = \"100\"")
            .And.Contain("_Size = EValIOFieldPresence::Missing;");
    }

    /// <summary>Prevents an embedded zero in a source regex from truncating the UHT declaration.</summary>
    [Test]
    public void RawNullCharactersInEditorMetadataFailWithADiagnostic()
    {
        var field = new IrProperty(Field("Label", IrPrimitiveKind.String, "label"))
        {
            Constraints = new() { Pattern = "x\0y" }
        };
        Action render = () => IsolatedHeader(field);
        render.Should().Throw<NotSupportedException>().WithMessage("*control character*");
    }

    /// <summary>Checks that normal generation references named model and parameter constants before the UHT include.</summary>
    [Test]
    public void CompleteGenerationUsesNamedRuleConstantsAndPreservesOmission()
    {
        var model = new IrModel { Name = "Options", Properties = [Field("Label", IrPrimitiveKind.String, "ready")] };
        var operation = new IrOperation
        {
            MethodName = "ReadItem", Path = "/items", HttpMethod = "GET",
            PathParameters = [], HeaderParameters = [], Responses = [],
            QueryParameters =
            [
                new()
                {
                    Name = "Limit", OriginalName = "limit", IsRequired = false,
                    Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer },
                    DefaultValue = 8, Constraints = new() { Min = 0, Max = 100, DefaultValue = 8 }
                },
                new()
                {
                    Name = "Offset", OriginalName = "offset", IsRequired = false,
                    Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Constraints = new() { DefaultValue = 4 } },
                    Constraints = new() { Min = 0 }
                }
            ]
        };
        var client = new IrClient { Name = "Items", Operations = [operation] };
        var context = CppDocumentContextFactory.Create(models: [model]);
        var document = new IrDocument(context.Document) { Clients = [client] };
        var builder = new CppAstBuilder(new CppGenerationOptions(), new IrDocumentContext(document));
        var renderer = new CppAstRenderer();
        var modelHeader = renderer.Render(builder.BuildModelHeader(model));
        var paramsHeader = renderer.Render(builder.BuildParamsHeader(operation, client.Name));
        modelHeader.Should().Contain("#include \"../Rules/MODULERules.h\"")
            .And.Contain("FString Label = FMODULERules::Options_Label_DefaultValue;")
            .And.NotContain("TEXT(\"ready\")").And.Contain("_Label = EValIOFieldPresence::Missing;");
        paramsHeader.Should().Contain("#include \"../../Rules/MODULERules.h\"")
            .And.Contain("int32 Limit = FMODULERules::ReadItem_Query_Limit_DefaultValue;")
            .And.Contain("int32 Offset = FMODULERules::ReadItem_Query_Offset_Type_DefaultValue;")
            .And.NotContain("Limit = 8;").And.Contain("ValIOOptionalPresence_Limit = EValIOFieldPresence::Missing;");
        foreach (var header in new[] { modelHeader, paramsHeader })
            header.IndexOf("/Rules/", StringComparison.Ordinal).Should().BeLessThan(header.IndexOf(".generated.h", StringComparison.Ordinal));
    }
}
