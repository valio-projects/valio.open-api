using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Builders;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Steps;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Checks composition planning, generated branch APIs and shared HTTP declarations without requiring Godot.</summary>
[TestFixture]
public sealed class UnionTests
{
    /// <summary>Uses the OpenAPI reader to verify public field hints and the distinct cardinality rules.</summary>
    /// <returns>A task completed after rendering the complete contract.</returns>
    [Test]
    public async Task ModelsRetainTypedBranchesAndFlattenCompatibleIntersections()
    {
        var files = (await PipelineTests.GenerateAsync("GDScript/union.yaml"))
            .ToDictionary(file => file.RelativePath, file => file.Content);
        files["models/animal.gd"].Should().Contain("var as_cat: ModelCat")
            .And.Contain("var as_dog: ModelDog").And.Contain("func has_cat() -> bool:")
            .And.Contain("model._matches.size() == 0").And.Contain("model._matches.size() > 1");
        files["models/both.gd"].Should().Contain("model._matches.size() == 0");
        files["models/tagged.gd"].Should().Contain("data.get(\"species\")").And.Contain("\"feline\"")
            .And.Contain("\"canine\"");
        files["models/repeated.gd"].Should().Contain("var as_integer: int").And.Contain("var as_integer_2: int");
        files["models/profile.gd"].Should().Contain("var code: String", Exactly.Once())
            .And.Contain("var lives: int").And.Contain("var alias: Variant");
        files["models/bucket.gd"].Should().Contain("var item: ModelBucketItem")
            .And.Contain("var detail: ModelBucketDetail").And.Contain("var entries: Array[ModelScalar]");
        files["models/bucket_mixed.gd"].Should().Contain("var as_array: Array[ModelCat]");
        files["models/pet_with_identity.gd"].Should().Contain("model._matches.size() != 2");
    }

    /// <summary>Exercises generated diagnostics and isolated branch probes even when Godot is unavailable.</summary>
    /// <returns>A task completed after checking all matching rules and discriminator paths.</returns>
    [Test]
    public async Task ValidationDistinguishesFailedAmbiguousAndConflictingViews()
    {
        var files = (await PipelineTests.GenerateAsync("GDScript/union.yaml"))
            .ToDictionary(file => file.RelativePath, file => file.Content);
        files["models/animal.gd"].Should().Contain("validation.add(path, \"ONE_OF_NO_MATCH\", \"oneOf(Cat, Dog)\")")
            .And.Contain("validation.add(path, \"ONE_OF_AMBIGUOUS\", \"oneOf(Cat, Dog)\")")
            .And.Contain("var validation: Validation = rejected.fork()")
            .And.Contain("validation.merge(_rejected)")
            .And.Contain("func _same_value(");
        files["models/both.gd"].Should().Contain("validation.add(path, \"ANY_OF_NO_MATCH\", \"anyOf(Cat, Dog)\")")
            .And.Contain("validation.add(child_path, \"COMPOSITION_CONFLICT\"");
        files["models/tagged.gd"].Should().Contain("Validation.field(path, \"species\"), \"DISCRIMINATOR_REQUIRED\"")
            .And.Contain("Validation.field(path, \"species\"), \"DISCRIMINATOR_INVALID\"");
        files["models/pet_with_identity.gd"].Should().Contain("validation.add(path, \"ALL_OF_MISMATCH\", \"allOf(Identity, Animal)\")");
    }

    /// <summary>Checks status-specific return types on mixed success and fallback contracts.</summary>
    /// <returns>A task completed once the generated response has been inspected.</returns>
    [Test]
    public async Task MixedAndFallbackStatusesExposeTypedReaders()
    {
        var files = await PipelineTests.GenerateAsync("GDScript/union.yaml");
        files.Single(file => file.RelativePath == "operations/read_result/response.gd").Content.Should()
            .Contain("func as_http_200() -> ModelCat")
            .And.Contain("func as_http_409() -> ModelCat")
            .And.Contain("func as_http_4xx() -> ModelDog")
            .And.Contain("func as_http_default() -> ModelDog");
    }

    /// <summary>Ensures request and response scripts share inline models with the generated client.</summary>
    /// <returns>A task completed after checking all method-specific imports.</returns>
    [Test]
    public async Task AnonymousOperationCompositionsUseStableScriptIdentities()
    {
        var files = (await PipelineTests.GenerateAsync("GDScript/union.yaml"))
            .ToDictionary(file => file.RelativePath, file => file.Content);
        files.Keys.Should().Contain(["models/choose_request.gd", "models/choose_response_200.gd"]);
        files["api_client.gd"].Should().Contain("func choose(body: ModelChooseRequest)")
            .And.Contain("const ModelChooseResponse200 = preload(");
        files["response_decoder.gd"].Should().Contain("ModelChooseResponse200.from_dict(decoded");
        files["operations/choose/request.gd"].Should().Contain("var body: ModelChooseRequest");
        files["operations/choose/response.gd"].Should().Contain("var data: ModelChooseResponse200");
    }

    /// <summary>Checks tree rewriting under wrappers without mutating a shared IR or shadowing an existing file.</summary>
    /// <returns>A task completed after rendering two independent generation requests.</returns>
    [Test]
    public async Task LiftingAnonymousUnionsKeepsTheOriginalIrAndAvoidsPathCollisions()
    {
        var union = new IrUnionType
        {
            Kind = IrUnionKind.OneOf,
            Types = [
                new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean },
                new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }
            ]
        };
        var array = new IrArrayType { ElementType = new IrNullableType { InnerType = union } };
        var owned = new IrModel
        {
            Name = "Envelope",
            Properties = [new IrProperty { Name = "items", OriginalName = "items", Type = array, IsRequired = true }]
        };
        var existing = new IrModel { Name = "EnvelopeItemsItem", Properties = [] };
        IrModel[] models = [owned, existing];
        var document = new IrDocument
        {
            Metadata = new(), Models = models, Enums = [], Clients = [],
            TypeDependencies = new IrTypeDependencyGraphBuilder().Build(models, [])
        };
        var first = new GenerationContext { IrDocument = document, Configuration = new() };
        var second = new GenerationContext { IrDocument = document, Configuration = new() };
        var step = new GDScriptModelsStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        await step.ExecuteAsync(first);
        await step.ExecuteAsync(second);
        first.GeneratedFiles.Should().Equal(second.GeneratedFiles);
        first.GeneratedFiles.Should().HaveCount(3);
        first.GeneratedFiles.Single(file => file.RelativePath == "models/envelope.gd").Content.Should()
            .Contain("var items: Array[ModelEnvelopeItemsItem2]")
            .And.Contain("preload(\"envelope_items_item_2.gd\")");
        first.DocumentContext.ModelsByName.Should().HaveCount(2);
        first.IrDocument.Models[0].Properties[0].Type.Should().BeSameAs(array);
        ((IrNullableType)array.ElementType).InnerType.Should().BeSameAs(union);
    }

    /// <summary>Stops a branch that would invoke its own reader indefinitely on the same JSON value.</summary>
    [Test]
    public void DirectCompositionCyclesFailWithTheOffendingSchemaName()
    {
        var recursive = new IrModel
        {
            Name = "Recursive",
            Properties = [],
            Composition = new IrComposition
            {
                Kind = IrCompositionKind.OneOf,
                Types = [new IrModelReference { ModelName = "Recursive" }, new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String }]
            }
        };
        var context = new GenerationContext
        {
            Configuration = new(),
            IrDocument = new IrDocument
            {
                Metadata = new(), Models = [recursive], Enums = [], Clients = [],
                TypeDependencies = new IrTypeDependencyGraphBuilder().Build([recursive], [])
            }
        };
        var step = new GDScriptModelsStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        var action = () => step.ShouldExecute(context);
        action.Should().Throw<InvalidOperationException>().WithMessage("*composition cycle*Recursive*");
        context.GeneratedFiles.Should().BeEmpty();
    }
}
