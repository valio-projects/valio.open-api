using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Steps;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Checks Godot model generation independently of the parser and transport.</summary>
[TestFixture]
public sealed class ModelTests
{
    /// <summary>Exercises composition, optional values and recursive references with stable output paths.</summary>
    /// <returns>A task completed after rendering both model scripts.</returns>
    [Test]
    public async Task ModelsFlattenBasesAndKeepWireNamesAcrossNestedCollections()
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var parent = new IrModel { Name = "Base", Properties = [Property("class", text), Property("user-ID", text)] };
        var children = new IrDictionaryType
        {
            KeyType = text,
            ValueType = new IrArrayType { ElementType = new IrModelReference { ModelName = "ApiTree" } }
        };
        var tree = new IrModel
        {
            Name = "ApiTree",
            OriginalName = "Tree",
            Composition = new IrComposition { Kind = IrCompositionKind.AllOf, Types = [new IrModelReference { ModelName = "Base" }] },
            Properties =
            [
                Property("user_id", text),
                Property("get", new IrNullableType { InnerType = text }, required: false),
                Property("children", children),
                Property("links", new IrArrayType { ElementType = new IrModelReference { ModelName = "Base" } }),
                Property("parent", new IrNullableType { InnerType = new IrModelReference { ModelName = "Base" } }),
                Property("enabled", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean })
            ]
        };
        var context = Context([parent, tree], []);
        var step = new GDScriptModelsStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        await step.ExecuteAsync(context);

        var source = context.GeneratedFiles.Single(file => file.RelativePath == "models/tree.gd").Content;
        source.Should().StartWith("@tool\nextends RefCounted\n")
            .And.Contain("static func parse(data: Variant, path: String = \"$\") -> Validation:")
            .And.Contain("func serialize(path: String = \"$\") -> Validation:")
            .And.Contain("## JSON model for ApiTree.")
            .And.Contain("## Required JSON field \"user-ID\".")
            .And.Contain("## Optional JSON field \"get\". Accepts String or null.")
            .And.Contain("var class_: String")
            .And.Contain("result[\"user-ID\"] = self.user_id")
            .And.Contain("result[\"user_id\"] = self.user_id_2")
            .And.Contain("_present[\"get\"] = true")
            .And.Contain("if _present.has(\"get\"):")
            .And.Contain("model.get_ = null")
            .And.Contain("data[\"enabled\"] is bool")
            .And.Contain("var links: Array[ModelBase]")
            .And.Contain("var parent: ModelBase")
            .And.Contain("const ModelBase = preload(\"base.gd\")")
            .And.Contain("path_join(\"tree.gd\")")
            .And.Contain("for _item_1 in data[\"children\"][_item_0]")
            .And.NotContain("preload(\"tree.gd\")");
    }

    /// <summary>Preserves the generated model API when shared IR supplies a collection on a named component.</summary>
    /// <returns>A task completed after comparing both projections of the same model declarations.</returns>
    [Test]
    public async Task NamedCollectionMetadataKeepsTheExistingGodotModelContract()
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var entry = new IrModel { Name = "Entry", Properties = [Property("label", text)] };
        var reference = new IrModelReference { ModelName = entry.Name };
        var rows = new IrModel { Name = "Rows", Properties = [] };
        var lookup = new IrModel { Name = "Lookup", Properties = [] };
        var owner = new IrModel
        {
            Name = "Report",
            Properties = [Property("rows", new IrModelReference { ModelName = rows.Name }),
                Property("lookup", new IrModelReference { ModelName = lookup.Name })]
        };
        var legacy = Context([entry, rows, lookup, owner], []);
        var list = new IrArrayType { ElementType = reference };
        var map = new IrNullableType { InnerType = new IrDictionaryType { KeyType = text, ValueType = reference } };
        var current = Context([entry, new IrModel(rows) { ScalarType = list }, new IrModel(lookup) { ScalarType = map }, owner], []);
        var step = new GDScriptModelsStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());

        await step.ExecuteAsync(legacy);
        await step.ExecuteAsync(current);

        current.GeneratedFiles.Select(file => (file.RelativePath, file.Content)).Should()
            .Equal(legacy.GeneratedFiles.Select(file => (file.RelativePath, file.Content)));
        current.DocumentContext.ModelsByName[rows.Name].ScalarType.Should().BeSameAs(list);
        current.DocumentContext.ModelsByName[lookup.Name].ScalarType.Should().BeSameAs(map);
    }

    /// <summary>Rejects defaults that would recursively create new instances before parsing the first field.</summary>
    /// <returns>A task completed after checking the field-specific diagnostic.</returns>
    [Test]
    public async Task RecursiveObjectDefaultsFailAtGeneration()
    {
        var children = new IrArrayType { ElementType = new IrModelReference { ModelName = "Tree" } };
        var property = new IrProperty(Property("children", children, required: false))
        {
            Constraints = new IrPropertyConstraints { DefaultValue = new[] { new Dictionary<string, object>() } }
        };
        var context = Context([new IrModel { Name = "Tree", Properties = [property] }], []);
        var step = new GDScriptModelsStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        Func<Task> generate = () => step.ExecuteAsync(context);
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Recursive*Tree.children*");
        context.GeneratedFiles.Should().BeEmpty();
    }

    /// <summary>Checks that an invalid object literal cannot become a silent null default.</summary>
    /// <param name="amount">An absent or out-of-range value for the required field.</param>
    /// <returns>A task completed after checking the field-specific diagnostic.</returns>
    [TestCase(null)]
    [TestCase(-1)]
    [TestCase(256)]
    [TestCase(42)]
    public async Task InvalidObjectDefaultsReportTheirOwner(int? amount)
    {
        var integer = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Format = "uint8" };
        var child = new IrModel
        {
            Name = "Child",
            Properties = [new IrProperty(Property("amount", integer))
            {
                Constraints = new IrPropertyConstraints { ExclusiveMax = 42 }
            }]
        };
        var fields = new Dictionary<string, object>();
        if (amount.HasValue)
            fields["amount"] = amount.Value;
        var property = new IrProperty(Property("child", new IrModelReference { ModelName = "Child" }, required: false))
        {
            Constraints = new IrPropertyConstraints { DefaultValue = fields }
        };
        var context = Context([child, new IrModel { Name = "Parent", Properties = [property] }], []);
        var step = new GDScriptModelsStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        Func<Task> generate = () => step.ExecuteAsync(context);
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Unsupported*Parent.child*");
    }

    /// <summary>Verifies that string and integer enums retain their distinct wire representations.</summary>
    /// <returns>A task completed after rendering the enum scripts.</returns>
    [Test]
    public async Task EnumsKeepExactLiteralsAndDisambiguateNormalizedNames()
    {
        var state = new IrEnum
        {
            Name = "ApiState",
            OriginalName = "State",
            BaseType = IrEnumBaseType.String,
            Values =
            [
                new IrEnumValue { Name = "InProgress", Value = "in-progress" },
                new IrEnumValue { Name = "In_Progress", Value = "in_progress" },
                new IrEnumValue { Name = "Done", Value = "done\"now", Description = "Completed by the player." }
            ]
        };
        var status = new IrEnum
        {
            Name = "Status",
            BaseType = IrEnumBaseType.Integer,
            Values = [new IrEnumValue { Name = "Unknown", Value = -1 }]
        };
        var context = Context([], [state, status]);
        await new GDScriptEnumsStep(new NamingConverter(), new GDScriptAstRenderer()).ExecuteAsync(context);

        context.GeneratedFiles.Single(file => file.RelativePath == "enums/state.gd").Content.Should()
            .Contain("const IN_PROGRESS = \"in-progress\"")
            .And.Contain("## JSON value \"in_progress\" for ApiState.")
            .And.Contain("## Completed by the player.")
            .And.Contain("const IN_PROGRESS_2 = \"in_progress\"")
            .And.Contain("const DONE = \"done\\\"now\"");
        context.GeneratedFiles.Single(file => file.RelativePath == "enums/status.gd").Content.Should()
            .Contain("const UNKNOWN = -1");
    }

    /// <summary>Constructs an IR property with both its normalized name and its actual wire key.</summary>
    /// <param name="wire">The original JSON key.</param>
    /// <param name="type">The property value type.</param>
    /// <param name="required">Whether the key must be supplied.</param>
    /// <returns>The property as it would appear after IR allocation.</returns>
    private static IrProperty Property(string wire, IrType type, bool required = true) => new()
    {
        Name = new NamingConverter().SanitizeIdentifier(wire),
        OriginalName = wire,
        Type = type,
        IsRequired = required
    };

    /// <summary>Provides the smallest document with the requested declarations and no operations.</summary>
    /// <param name="models">The models used for lookup and generation.</param>
    /// <param name="enums">The enum declarations used by the enum step.</param>
    /// <returns>An isolated output collection and document index.</returns>
    private static GenerationContext Context(IReadOnlyList<IrModel> models, IReadOnlyList<IrEnum> enums) => new()
    {
        Configuration = new(),
        IrDocument = new IrDocument
        {
            Metadata = new(),
            Models = models,
            Enums = enums,
            Clients = [],
            TypeDependencies = new IrTypeDependencyGraph
            {
                Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = []
            }
        }
    };
}
