using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Tests.Builders;

/// <summary>
/// Regression tests for typing <c>property.Constraints.DefaultValue</c> by the DECLARED schema
/// type rather than the CLR runtime type of the parsed value. <c>IrBuilder.ExtractDefaultValue</c>
/// can hand back a numeric/boolean default as a plain boxed primitive, as a <c>JsonNode</c>, or
/// (as observed in a real generated client) as a bare string ("0") — typing the literal by
/// <c>value switch</c> made a numeric default render as a quoted string literal assigned to a
/// non-string property (<c>public int Offset { get; set; } = "0";</c> → CS0029).
/// </summary>
[TestFixture]
public class CSharpAstBuilderDefaultValueTests
{
    /// <summary>Builds property declarations with the default generator profile.</summary>
    private CSharpAstBuilder _builder = null!;
    /// <summary>Produces the C# source examined by each regression case.</summary>
    private CSharpAstRenderer _renderer = null!;

    /// <summary>Creates a renderer and a builder with the explicit fragment document context.</summary>
    [SetUp]
    public void Setup()
    {
        _builder = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context([], []));
        _renderer = new CSharpAstRenderer();
    }

    /// <summary>Creates the paging property shared by the integer regression cases.</summary>
    /// <param name="defaultValue">The raw token supplied by the schema reader.</param>
    /// <returns>An optional integer property with the supplied default.</returns>
    private static IrProperty IntProperty(object defaultValue) => new()
    {
        OriginalName = "offset",
        Name = "Offset",
        Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer },
        IsRequired = false,
        Constraints = new IrPropertyConstraints { DefaultValue = defaultValue },
    };

    /// <summary>Projects textual digits onto a numeric property without quoting them.</summary>
    [Test]
    public void IntegerDefault_AsString_RendersUnquotedNumber()
    {
        // Real-world regression: ExtractDefaultValue handed back "0" (a string) for an integer schema default.
        var code = _renderer.Render(_builder.BuildProperty(IntProperty("0")));

        code.Should().Contain("public int Offset { get; set; } = 0;");
        code.Should().NotContain("\"0\"");
    }

    /// <summary>Handles the boxed JSON element returned by the document reader.</summary>
    [Test]
    public void IntegerDefault_AsJsonElement_RendersUnquotedNumber()
    {
        // The ACTUAL real-world shape: IrBuilder.ExtractDefaultValue calls JsonValue.GetValue<object>()
        // on a JsonNode.Parse(...)-backed node, which returns a boxed System.Text.Json.JsonElement —
        // not a plain string or int. Verified empirically; this is what broke PagingQuery.offset/take
        // in production (talent.e2e Pin.E2E.ApiClient generation).
        var jsonElement = JsonNode.Parse("0")!.AsValue().GetValue<object>();

        var code = _renderer.Render(_builder.BuildProperty(IntProperty(jsonElement)));

        code.Should().Contain("public int Offset { get; set; } = 0;");
        code.Should().NotContain("\"0\"");
    }

    /// <summary>Preserves the numeric representation of native integers.</summary>
    [Test]
    public void IntegerDefault_AsBoxedInt_RendersUnquotedNumber()
    {
        var code = _renderer.Render(_builder.BuildProperty(IntProperty(30)));

        code.Should().Contain("public int Offset { get; set; } = 30;");
    }

    /// <summary>Emits an explicit signed long suffix for 64-bit values.</summary>
    [Test]
    public void LongDefault_GetsLSuffix()
    {
        var property = new IrProperty
        {
            OriginalName = "version",
            Name = "Version",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long },
            IsRequired = false,
            Constraints = new IrPropertyConstraints { DefaultValue = "9000000000" },
        };

        var code = _renderer.Render(_builder.BuildProperty(property));

        code.Should().Contain("public long Version { get; set; } = 9000000000L;");
    }

    /// <summary>Uses double precision for an unformatted number.</summary>
    [Test]
    public void NumberDefault_GetsDSuffix()
    {
        var property = new IrProperty
        {
            OriginalName = "rate",
            Name = "Rate",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number },
            IsRequired = false,
            Constraints = new IrPropertyConstraints { DefaultValue = "1.5" },
        };

        var code = _renderer.Render(_builder.BuildProperty(property));

        code.Should().Contain("public double Rate { get; set; } = 1.5d;");
    }

    /// <summary>Emits a decimal property with the exact decimal default and inclusive bound beyond JavaScript's safe integer range.</summary>
    [Test]
    public void DecimalDefault_UsesDecimalAndExactRange()
    {
        var property = new IrProperty
        {
            OriginalName = "amount",
            Name = "Amount",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number, Format = "decimal" },
            IsRequired = false,
            Constraints = new IrPropertyConstraints
            {
                DefaultValue = JsonNode.Parse("9007199254740993.1234567890")!.AsValue().GetValue<object>(),
                Min = 0.0000000001m,
                Max = 999999999999999999.9999999999m
            }
        };

        var model = new IrModel { Name = "Payment", Properties = [property] };
        var builder = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context([model], []),
            new CSharpGenerationOptions { GenerateValidationAttributes = true });
        var code = _renderer.Render(builder.BuildProperty(property, model));

        code.Should().Contain("public decimal Amount { get; set; } = 9007199254740993.1234567890m;")
            .And.Contain("typeof(decimal), \"0.0000000001\", \"999999999999999999.9999999999\"");
    }

    /// <summary>Leaves the property without an initializer when the schema default exceeds the exact precision of CLR decimal.</summary>
    [Test]
    public void DecimalDefault_DoesNotEmitRoundedInitializer()
    {
        var property = new IrProperty
        {
            OriginalName = "amount",
            Name = "Amount",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number, Format = "decimal" },
            IsRequired = false,
            Constraints = new IrPropertyConstraints { DefaultValue = "1234567890123.123456789012345678" }
        };

        _builder.BuildProperty(property).DefaultValue.Should().BeNull();
    }

    /// <summary>Emits the unsigned suffix for the maximum unsigned 64-bit default so the generated literal keeps its full range.</summary>
    [Test]
    public void UInt64Default_UsesUnsignedLiteral()
    {
        var property = new IrProperty
        {
            OriginalName = "sequence",
            Name = "Sequence",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long, Format = "uint64" },
            IsRequired = false,
            Constraints = new IrPropertyConstraints { DefaultValue = "18446744073709551615" }
        };

        _renderer.Render(_builder.BuildProperty(property)).Should()
            .Contain("public ulong Sequence { get; set; } = 18446744073709551615UL;");
    }

    /// <summary>Creates a schema property with constraints held directly on its scalar type.</summary>
    /// <param name="kind">The normalized primitive.</param>
    /// <param name="format">The optional width or wire format.</param>
    /// <param name="constraints">The default and any numeric limits to exercise.</param>
    /// <returns>A property that uses the type-level constraints fallback.</returns>
    private static IrProperty Scalar(IrPrimitiveKind kind, string? format, IrPropertyConstraints constraints) => new()
    {
        OriginalName = "value",
        Name = "Value",
        Type = new IrPrimitiveType { PrimitiveKind = kind, Format = format, Constraints = constraints },
        IsRequired = false
    };

    /// <summary>Renders both the public initializer and its nested validation metadata.</summary>
    /// <param name="property">The scalar under test.</param>
    /// <param name="preserveOffset">Whether the profile emits DateTimeOffset.</param>
    /// <returns>The generated C# declaration with attributes and validation constants.</returns>
    private string RenderModel(IrProperty property, bool preserveOffset = false)
    {
        var model = new IrModel { Name = "Entry", Properties = [property] };
        var builder = new CSharpAstBuilder(new CSharpNamingConverter(), CSharpDocumentFixture.Context([model], []),
            new CSharpGenerationOptions
            {
                UseDateTimeOffset = preserveOffset,
                GenerateValidationConstants = true,
                GenerateValidationAttributes = true
            });
        return _renderer.Render(builder.BuildCompilationUnit(model, "Example"));
    }

    /// <summary>Checks exact CLR limits, C# suffixes and the annotation type for every integer width.</summary>
    /// <param name="format">A numeric format from an integer schema.</param>
    /// <param name="keyword">The expected C# type.</param>
    /// <param name="lower">The effective minimum.</param>
    /// <param name="upper">The effective maximum, also used as the default.</param>
    /// <param name="suffix">The suffix required on the largest permitted literal.</param>
    [TestCase("int8", "sbyte", "-128", "127", "")]
    [TestCase("uint8", "byte", "0", "255", "")]
    [TestCase("short", "short", "-32768", "32767", "")]
    [TestCase("uint16", "ushort", "0", "65535", "")]
    [TestCase("uint32", "uint", "0", "4294967295", "U")]
    [TestCase("uint64", "ulong", "0", "18446744073709551615", "UL")]
    public void IntegerWidth_ConstrainsBoundsAndDefaults(string format, string keyword, string lower, string upper, string suffix)
    {
        var property = Scalar(format == "uint64" ? IrPrimitiveKind.Long : IrPrimitiveKind.Integer, format,
            new IrPropertyConstraints { Min = decimal.MinValue, Max = decimal.MaxValue, DefaultValue = JsonNode.Parse(upper) });
        RenderModel(property).Should().Contain($"typeof({keyword}), \"{lower}\", \"{upper}\"")
            .And.Contain($"public {keyword} Value {{ get; set; }} = {upper}{suffix};")
            .And.Contain($"const {keyword} DefaultValue = {upper}{suffix};");
    }

    /// <summary>Retains the first integer outside binary64's consecutive whole-number domain.</summary>
    [Test]
    public void LongDefault_UsesOriginalTokenWithoutDoubleRounding()
    {
        var property = Scalar(IrPrimitiveKind.Long, "int64",
            new IrPropertyConstraints { DefaultValue = JsonNode.Parse("9007199254740993") });
        RenderModel(property).Should().Contain("= 9007199254740993L;");
    }

    /// <summary>Checks width, precision, finiteness and integral value before emitting a source initializer.</summary>
    /// <param name="kind">The normalized schema type.</param>
    /// <param name="format">The schema width annotation.</param>
    /// <param name="token">A value that cannot be preserved by the selected type.</param>
    [TestCase(IrPrimitiveKind.Integer, "int8", "-129")]
    [TestCase(IrPrimitiveKind.Integer, "uint8", "256")]
    [TestCase(IrPrimitiveKind.Integer, "int16", "-32769")]
    [TestCase(IrPrimitiveKind.Integer, "ushort", "-1")]
    [TestCase(IrPrimitiveKind.Integer, "uint32", "4294967296")]
    [TestCase(IrPrimitiveKind.Integer, "int32", "1e-40")]
    [TestCase(IrPrimitiveKind.Long, "int64", "9007199254740993.000000000000000000001")]
    [TestCase(IrPrimitiveKind.Long, "uint64", "18446744073709551616")]
    [TestCase(IrPrimitiveKind.Number, "decimal", "1e-40")]
    [TestCase(IrPrimitiveKind.Number, "float", "16777217")]
    [TestCase(IrPrimitiveKind.Number, "float", "1e-60")]
    [TestCase(IrPrimitiveKind.Number, "float", "1e40")]
    [TestCase(IrPrimitiveKind.Number, "double", "9007199254740993")]
    public void LossyDefaults_AreNotEmitted(IrPrimitiveKind kind, string format, string token)
    {
        var property = Scalar(kind, format, new IrPropertyConstraints { DefaultValue = JsonNode.Parse(token) });
        _builder.BuildProperty(property).DefaultValue.Should().BeNull();
    }

    /// <summary>Prevents an annotation from rounding its lower endpoint down across the declared minimum.</summary>
    [Test]
    public void SingleRange_RoundsInwardBetweenRepresentableValues()
    {
        var property = Scalar(IrPrimitiveKind.Number, "float", new IrPropertyConstraints
        {
            Min = 16777217, Max = 16777219, DefaultValue = 16777218
        });
        RenderModel(property).Should().Contain("typeof(float), \"16777218\", \"16777218\"");
    }

    /// <summary>Uses the finite single-precision domain while allowing subnormal defaults.</summary>
    [Test]
    public void SingleRange_UsesFloatEndpointsAndAcceptsSubnormals()
    {
        var property = Scalar(IrPrimitiveKind.Number, "float", new IrPropertyConstraints
        {
            ExclusiveMin = 0, DefaultValue = JsonNode.Parse("1e-40")
        });
        RenderModel(property).Should().Contain("typeof(float), \"0\", \"3.4028235E+38\"")
            .And.Contain("public float Value { get; set; } = 1E-40f;");
    }

    /// <summary>Adapts strict integer bounds to inclusive endpoints and rejects an excluded default.</summary>
    [Test]
    public void ExclusiveBounds_ExcludeInvalidDefaults()
    {
        var property = Scalar(IrPrimitiveKind.Integer, "uint8", new IrPropertyConstraints
        {
            ExclusiveMin = 4, ExclusiveMax = 7.5m, DefaultValue = 4
        });
        RenderModel(property).Should().Contain("typeof(byte), \"5\", \"7\"").And.NotContain("DefaultValue =");
        _builder.BuildProperty(property).DefaultValue.Should().BeNull();
    }

    /// <summary>Rejects schemas whose range cannot contain even one value of the mapped type.</summary>
    [Test]
    public void EmptyIntegerDomain_FailsAtGeneration()
    {
        var property = Scalar(IrPrimitiveKind.Integer, "sbyte", new IrPropertyConstraints { ExclusiveMin = 127 });
        var render = () => RenderModel(property);
        render.Should().Throw<InvalidOperationException>().WithMessage("*no permitted integer*");
    }

    /// <summary>Projects identical types onto path, query and header arguments.</summary>
    [Test]
    public void NumericWidths_AppearInMethodSignatures()
    {
        var operation = new IrOperation
        {
            MethodName = "Read", Path = "/items/{id}", HttpMethod = "GET",
            PathParameters = [new() { Name = "id", IsRequired = true,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Format = "uint32" } }],
            QueryParameters = [new() { Name = "ratio", IsRequired = false,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number, Format = "float" } }],
            HeaderParameters = [new() { Name = "limit", IsRequired = false,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Format = "uint8" } }],
            Responses = [new() { StatusCode = "204" }]
        };
        _renderer.Render(_builder.BuildMethod(operation)).Should()
            .Contain("uint id").And.Contain("float? ratio").And.Contain("byte? limit");
    }

    /// <summary>Uses framework constructors for validated scalars in both properties and readonly metadata.</summary>
    /// <param name="kind">The wire primitive.</param>
    /// <param name="token">A valid string value.</param>
    /// <param name="type">The expected C# type.</param>
    /// <param name="arguments">The exact constructor arguments.</param>
    [TestCase(IrPrimitiveKind.Uuid, "65160247-367e-4411-983d-2d18a32b54bb", "Guid", "\"65160247-367e-4411-983d-2d18a32b54bb\"")]
    [TestCase(IrPrimitiveKind.Date, "2024-02-29", "DateOnly", "2024, 2, 29")]
    [TestCase(IrPrimitiveKind.Time, "00:00:00.1234567", "TimeOnly", "1234567L")]
    public void StructuredDefaults_UseTypedConstructors(IrPrimitiveKind kind, string token, string type, string arguments)
    {
        var property = Scalar(kind, null, new IrPropertyConstraints { DefaultValue = JsonValue.Create(token) });
        var initializer = $"new global::System.{type}({arguments});";
        RenderModel(property).Should().Contain($"public {type} Value {{ get; set; }} = {initializer}")
            .And.Contain($"static readonly {type} DefaultValue = {initializer}");
    }

    /// <summary>Keeps all seven tick digits and chooses UTC or the original offset according to the profile.</summary>
    [Test]
    public void DateTimeDefault_PreservesTheInstantAndConfiguredOffset()
    {
        var stamp = new DateTimeOffset(2026, 12, 21, 12, 30, 45, TimeSpan.FromMinutes(330)).AddTicks(1234567);
        var property = Scalar(IrPrimitiveKind.DateTime, "date-time",
            new IrPropertyConstraints { DefaultValue = "2026-12-21T12:30:45.1234567+05:30" });
        RenderModel(property).Should().Contain($"new global::System.DateTime({stamp.UtcTicks}L, global::System.DateTimeKind.Utc)");
        RenderModel(property, preserveOffset: true).Should()
            .Contain($"new global::System.DateTimeOffset({stamp.Ticks}L, new global::System.TimeSpan({stamp.Offset.Ticks}L))");
    }

    /// <summary>Skips malformed structured defaults without emitting runtime parsing failures.</summary>
    /// <param name="kind">The schema's scalar type.</param>
    /// <param name="value">An invalid or unrepresentable wire token.</param>
    [TestCase(IrPrimitiveKind.Uuid, "not-a-guid")]
    [TestCase(IrPrimitiveKind.Date, "2025-02-29")]
    [TestCase(IrPrimitiveKind.Time, "24:00:00")]
    [TestCase(IrPrimitiveKind.Time, "12:00:00.12345678")]
    [TestCase(IrPrimitiveKind.DateTime, "2026-12-21T12:30:45")]
    [TestCase(IrPrimitiveKind.DateTime, "2026-12-21T12:30:45+15:00")]
    public void InvalidStructuredDefaults_AreNotEmitted(IrPrimitiveKind kind, string value)
    {
        var property = Scalar(kind, null, new IrPropertyConstraints { DefaultValue = value });
        _builder.BuildProperty(property).DefaultValue.Should().BeNull();
    }

    /// <summary>Uses C# boolean syntax for a text-backed true value.</summary>
    [Test]
    public void BooleanDefault_AsString_RendersLowercaseUnquoted()
    {
        var property = new IrProperty
        {
            OriginalName = "isActive",
            Name = "IsActive",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean },
            IsRequired = false,
            Constraints = new IrPropertyConstraints { DefaultValue = "true" },
        };

        var code = _renderer.Render(_builder.BuildProperty(property));

        code.Should().Contain("public bool IsActive { get; set; } = true;");
        code.Should().NotContain("\"true\"");
    }

    /// <summary>Retains the quotes required by a text property.</summary>
    [Test]
    public void StringDefault_StaysQuoted()
    {
        var property = new IrProperty
        {
            OriginalName = "status",
            Name = "Status",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
            IsRequired = false,
            Constraints = new IrPropertyConstraints { DefaultValue = "pending" },
        };

        var code = _renderer.Render(_builder.BuildProperty(property));

        code.Should().Contain("public string Status { get; set; } = \"pending\";");
    }

    /// <summary>Skips invalid numeric initializers instead of producing uncompilable source.</summary>
    [Test]
    public void UnparseableNumericDefault_OmitsInitializer_DoesNotEmitBrokenLiteral()
    {
        var property = IntProperty("not-a-number");

        var code = _renderer.Render(_builder.BuildProperty(property));

        // Non-nullable value-type property with no parseable default and no "required" keyword —
        // safest output is simply no initializer (property defaults to 0), never a mistyped literal.
        code.Should().Contain("public int Offset { get; set; }");
        code.Should().NotContain("=");
    }

    /// <summary>Maps text-backed enum numbers to integer constants.</summary>
    [Test]
    public void IntegerEnumMember_ValueAsString_RendersUnquotedNumber()
    {
        // Mirrors IrBuilder's raw (un-normalized) enum value extraction.
        var enumIr = new IrEnum
        {
            Name = "Priority",
            BaseType = IrEnumBaseType.Integer,
            Values = [new IrEnumValue { Name = "High", Value = "2" }],
        };

        var code = _renderer.Render(_builder.BuildCompilationUnit(enumIr, "Test.Ns"));

        code.Should().Contain("High = 2");
        code.Should().NotContain("\"2\"");
    }

    /// <summary>Maps a raw JSON enum member to its numeric literal.</summary>
    [Test]
    public void IntegerEnumMember_ValueAsRawJsonNode_RendersUnquotedNumber()
    {
        // Real shape: IrBuilder.BuildEnum stores schema.Enum items directly (JsonNode), never
        // unwrapped via GetValue<object>() the way property defaults are.
        var enumIr = new IrEnum
        {
            Name = "Priority",
            BaseType = IrEnumBaseType.Integer,
            Values = [new IrEnumValue { Name = "High", Value = JsonNode.Parse("2")! }],
        };

        var code = _renderer.Render(_builder.BuildCompilationUnit(enumIr, "Test.Ns"));

        code.Should().Contain("High = 2");
        code.Should().NotContain("\"2\"");
    }

    /// <summary>Preserves string tokens extracted from parsed JSON documents.</summary>
    [Test]
    public void StringDefault_AsJsonElement_StaysQuoted()
    {
        var jsonElement = JsonNode.Parse("\"pending\"")!.AsValue().GetValue<object>();
        var property = new IrProperty
        {
            OriginalName = "status",
            Name = "Status",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
            IsRequired = false,
            Constraints = new IrPropertyConstraints { DefaultValue = jsonElement },
        };

        var code = _renderer.Render(_builder.BuildProperty(property));

        code.Should().Contain("public string Status { get; set; } = \"pending\";");
    }
}
