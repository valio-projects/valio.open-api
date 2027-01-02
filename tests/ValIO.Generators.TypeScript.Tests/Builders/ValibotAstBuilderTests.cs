using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Valibot.Ast.Builders;

namespace ValIO.Generators.TypeScript.Tests.Builders;

/// <summary>
/// Direct tests for <see cref="ValibotAstBuilder"/> — exercises every
/// primitive/composite shape and verifies the rendered <c>v.string()</c>-style
/// chain matches what we expect.
/// </summary>
[TestFixture]
public class ValibotAstBuilderTests
{
    /// <summary>Builds the validator expressions under test.</summary>
    private ValibotAstBuilder _sut = null!;
    /// <summary>Renders schema expressions exactly as in a generated module.</summary>
    private TypeScriptAstRenderer _renderer = null!;

    /// <summary>Creates fresh builder and renderer instances for each assertion.</summary>
    [SetUp]
    public void Setup()
    {
        _sut = new ValibotAstBuilder();
        _renderer = new TypeScriptAstRenderer();
    }

    /// <summary>Creates an unformatted primitive.</summary>
    /// <param name="k">The requested kind.</param>
    /// <returns>The initial primitive type.</returns>
    private static IrPrimitiveType Prim(IrPrimitiveKind k) => new() { PrimitiveKind = k };

    /// <summary>Builds and prints a validator for an arbitrary type.</summary>
    /// <param name="ir">The input type.</param>
    /// <returns>The TypeScript expression.</returns>
    private string Render(IrType ir) =>
        _renderer.Visit(_sut.BuildSchemaFromIrType(ir));

    /// <summary>Verifies primitives that require no additional checks.</summary>
    /// <param name="kind">The primitive kind.</param>
    /// <param name="expected">Its direct Valibot expression.</param>
    [TestCase(IrPrimitiveKind.String,  "v.string()")]
    [TestCase(IrPrimitiveKind.Boolean, "v.boolean()")]
    [TestCase(IrPrimitiveKind.Any,     "v.unknown()")]
    [TestCase(IrPrimitiveKind.Void,    "v.undefined()")]
    [TestCase(IrPrimitiveKind.Null,    "v.null()")]
    public void Primitives_RenderToExpectedCall(IrPrimitiveKind kind, string expected)
    {
        Render(Prim(kind)).Should().Be(expected);
    }

    /// <summary>Verifies numeric values are valid JSON numbers and integers remain exactly representable.</summary>
    /// <param name="kind">The numeric primitive.</param>
    /// <param name="action">The check appropriate to its runtime representation.</param>
    [TestCase(IrPrimitiveKind.Integer, "v.safeInteger()")]
    [TestCase(IrPrimitiveKind.Long, "v.safeInteger()")]
    [TestCase(IrPrimitiveKind.Number, "v.finite()")]
    public void Numbers_RejectUnrepresentableValues(IrPrimitiveKind kind, string action)
    {
        var rendered = Render(Prim(kind));
        rendered.Should().Contain("v.pipe(").And.Contain("v.number()").And.Contain(action);
    }

    /// <summary>Verifies each string format uses the validator action matching its wire representation.</summary>
    /// <param name="kind">The formatted primitive kind.</param>
    /// <param name="expectedRefiner">The expected Valibot refinement action.</param>
    [TestCase(IrPrimitiveKind.Uuid,     "v.check(")]
    [TestCase(IrPrimitiveKind.DateTime, "v.check(")]
    [TestCase(IrPrimitiveKind.Date,     "v.check(")]
    [TestCase(IrPrimitiveKind.Time,     "v.check(")]
    public void StringRefinements_PipeStringWithRefiner(IrPrimitiveKind kind, string expectedRefiner)
    {
        var rendered = Render(Prim(kind));
        rendered.Should().Contain("v.pipe(").And.Contain("v.string()").And.Contain(expectedRefiner);
    }

    /// <summary>Verifies date-time validation retains calendar checks and explicit RFC 3339 offset syntax.</summary>
    [Test]
    public void DateTime_UsesTimestampAndCalendarOffsetPredicate()
    {
        var rendered = Render(Prim(IrPrimitiveKind.DateTime));
        rendered.Should().Contain("v.check(")
            .And.Contain("valioWireTime.dateTime,")
            .And.Contain("\"FORMAT\"")
            .And.NotContain("Date.parse(")
            .And.NotContain("v.isoDateTime()")
            .And.NotContain("v.isoTimestamp()");
    }

    /// <summary>Verifies array elements retain their own schemas.</summary>
    [Test]
    public void Array_BecomesVArrayOfInner()
    {
        var ir = new IrArrayType { ElementType = Prim(IrPrimitiveKind.String) };
        Render(ir).Should().Be("v.array(v.string())");
    }

    /// <summary>Rejects array-shaped dictionary inputs before applying record validation.</summary>
    [Test]
    public void Dictionary_BecomesVRecord()
    {
        var ir = new IrDictionaryType
        {
            KeyType = Prim(IrPrimitiveKind.String),
            ValueType = Prim(IrPrimitiveKind.Integer),
        };
        var rendered = Render(ir);
        // Multi-arg calls get a multiline layout — just check structure.
        rendered.Should().Contain("!Array.isArray(value)").And.Contain("v.record(");
        rendered.Should().Contain("v.string()");
        rendered.Should().Contain("v.safeInteger()");
    }

    /// <summary>Checks that JSON null uses the nullable wrapper.</summary>
    [Test]
    public void Nullable_BecomesVNullable()
    {
        var ir = new IrNullableType { InnerType = Prim(IrPrimitiveKind.String) };
        Render(ir).Should().Be("v.nullable(v.string())");
    }

    /// <summary>Checks that missing fields use the optional wrapper.</summary>
    [Test]
    public void Optional_BecomesVOptional()
    {
        var ir = new IrOptionalType { InnerType = Prim(IrPrimitiveKind.String) };
        Render(ir).Should().Be("v.optional(v.string())");
    }

    /// <summary>Retains distinct alternatives in an inclusive union.</summary>
    [Test]
    public void Union_WithMultipleTypes_BecomesVUnionArray()
    {
        var ir = new IrUnionType { Types = [Prim(IrPrimitiveKind.String), Prim(IrPrimitiveKind.Number)] };
        var rendered = Render(ir);
        rendered.Should().StartWith("v.union(");
        rendered.Should().Contain("v.string()").And.Contain("v.number()");
    }

    /// <summary>Elides the union wrapper around a single schema.</summary>
    [Test]
    public void Union_WithSingleType_CollapsesToInner()
    {
        var ir = new IrUnionType { Types = [Prim(IrPrimitiveKind.String)] };
        // Single-element union → just the inner schema, no v.union wrapper.
        Render(ir).Should().Be("v.string()");
    }

    /// <summary>Verifies an intersection keeps every branch.</summary>
    [Test]
    public void Intersection_WithMultipleTypes_BecomesVIntersect()
    {
        var ir = new IrIntersectionType
        {
            Types = [Prim(IrPrimitiveKind.String), Prim(IrPrimitiveKind.Number)]
        };
        Render(ir).Should().StartWith("v.intersect(");
    }

    /// <summary>Elides a redundant single-branch intersection.</summary>
    [Test]
    public void Intersection_WithSingleType_CollapsesToInner()
    {
        var ir = new IrIntersectionType { Types = [Prim(IrPrimitiveKind.String)] };
        Render(ir).Should().Be("v.string()");
    }

    /// <summary>Checks that outer constraints and local alternatives independently restrict the same input.</summary>
    [Test]
    public void NamedUnion_PreservesOuterAndLocalRules()
    {
        var model = new IrModel
        {
            Name = "Choice",
            Properties = [],
            Constraints = new IrPropertyConstraints { MinLength = 1, MinItems = 2 },
            Composition = new IrComposition
            {
                Kind = IrCompositionKind.AnyOf,
                Types = [
                    Prim(IrPrimitiveKind.String).WithConstraints(new IrPropertyConstraints { MaxLength = 5 }),
                    new IrArrayType { ElementType = Prim(IrPrimitiveKind.Number) }
                ]
            }
        };
        var result = _renderer.Visit(_sut.BuildSchemaFromIrModel(model));
        result.Should().Contain("valioConstraints.minLength(1)").And.Contain("valioConstraints.maxLength(5)")
            .And.Contain("v.minLength(2)").And.Contain("v.finite()");
    }

    /// <summary>References independent model schemas directly.</summary>
    [Test]
    public void ModelReference_RendersAsBareIdent_WhenNotSelfRef()
    {
        var ir = new IrModelReference { ModelName = "Pet" };
        _renderer.Visit(_sut.BuildSchemaFromIrType(ir)).Should().Be("PetSchema");
    }

    /// <summary>Defers recursive bindings until the outer model has initialized.</summary>
    [Test]
    public void SelfReference_WrapsInVLazy()
    {
        var ir = new IrModelReference { ModelName = "TreeNode" };
        var rendered = _renderer.Visit(_sut.BuildSchemaFromIrType(ir, currentModelName: "TreeNode"));
        rendered.Should().StartWith("v.lazy(");
        rendered.Should().Contain("TreeNodeSchema");
    }

    /// <summary>Checks a model with no declared fields still expects an object.</summary>
    [Test]
    public void EmptyModel_BecomesVObjectOfEmptyLiteral()
    {
        var model = new IrModel
        {
            Name = "Empty",
            Properties = Array.Empty<IrProperty>(),
        };
        var rendered = _renderer.Visit(_sut.BuildSchemaFromIrModel(model));
        rendered.Should().Contain("v.object(");
    }

    /// <summary>Ensures enum validation references the original values export.</summary>
    [Test]
    public void EnumModel_BecomesVPicklistOfValuesArray()
    {
        var e = new IrEnum
        {
            Name = "Status",
            BaseType = IrEnumBaseType.String,
            Values = Array.Empty<IrEnumValue>(),
        };
        var rendered = _renderer.Visit(_sut.BuildEnumSchema(e));
        rendered.Should().Be("v.picklist(StatusValues)");
    }
}
