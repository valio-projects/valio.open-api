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

/// <summary>Exercises the Unreal projection of named alternatives at every reflected boundary.</summary>
[TestFixture]
public sealed class UENamedVariantTests
{
    /// <summary>A concrete string branch that must remain distinct from JSON null.</summary>
    private static readonly IrPrimitiveType Text = new() { PrimitiveKind = IrPrimitiveKind.String };

    /// <summary>Creates a model reference before declaration projection.</summary>
    /// <param name="name">The generated identity of the referenced component.</param>
    /// <returns>A reference using its original wire-independent identity.</returns>
    private static IrModelReference Reference(string name) => new() { ModelName = name };

    /// <summary>Creates a required property that uses the default casing convention.</summary>
    /// <param name="name">The reflected field name.</param>
    /// <param name="type">The property schema.</param>
    /// <returns>A property with a distinct native name and JSON key.</returns>
    private static IrProperty Field(string name, IrType type) => new()
    {
        Name = name, OriginalName = char.ToLowerInvariant(name[0]) + name[1..], Type = type, IsRequired = true
    };

    /// <summary>Checks the discriminator contract, schema affixes, containers and endpoint reflection.</summary>
    /// <param name="kind">The declared rule for counting matching alternatives.</param>
    [TestCase(IrCompositionKind.OneOf)]
    [TestCase(IrCompositionKind.AnyOf)]
    public void ReflectedFieldsUseConcreteJsonAndAliasHeadersRemainNative(IrCompositionKind kind)
    {
        var dog = new IrModel { Name = "DogDto", OriginalName = "Dog", Properties = [Field("Bark", Text)] };
        var cat = new IrModel { Name = "CatDto", OriginalName = "Cat", Properties = [Field("Meow", Text)] };
        var pet = new IrModel
        {
            Name = "PetDto", OriginalName = "Pet", Properties = [],
            Composition = new()
            {
                Kind = kind, Types = [Reference(dog.Name), Reference(cat.Name)],
                DiscriminatorPropertyName = kind == IrCompositionKind.OneOf ? "kind" : null,
                DiscriminatorMapping = kind == IrCompositionKind.OneOf
                    ? new Dictionary<string, string> { ["dog"] = dog.Name, ["cat"] = cat.Name } : null
            }
        };
        var type = Reference(pet.Name);
        var owner = new IrModel
        {
            Name = "Owner", Properties =
            [
                Field("Pet", type), Field("Pets", new IrArrayType { ElementType = type }),
                Field("Lookup", new IrDictionaryType { KeyType = Text, ValueType = type })
            ]
        };
        var operation = new IrOperation
        {
            MethodName = "SavePet", HttpMethod = "POST", Path = "/pets",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            RequestBody = new() { Type = type, IsRequired = true, ContentType = "application/json" },
            Responses = [new() { StatusCode = "200", Type = type, ContentTypes = ["application/json"] }]
        };
        var client = new IrClient { Name = "Pets", Operations = [operation] };
        var context = CppDocumentContextFactory.Create(models: [owner, pet, dog, cat]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        var alias = builder.BuildModelHeader(pet);
        alias.FileName.Should().Be("Pet.h");
        renderer.Render(alias).Should().Contain(UETypeMapper.JsonValueHeader).And.Contain("using FPetDto = FValIOJsonValue;")
            .And.NotContain("USTRUCT(").And.NotContain(".generated.h");
        renderer.Render(builder.BuildModelHeader(owner)).Should()
            .Contain("FValIOJsonValue Pet;").And.Contain("TArray<FValIOJsonValue> Pets;")
            .And.Contain("TMap<FString, FValIOJsonValue> Lookup;").And.Contain("ValIORequiredPresenceX_706574_Pet")
            .And.NotContain("FPetDto").And.NotContain("Pet.h");
        renderer.Render(builder.BuildParamsHeader(operation, client.Name)).Should()
            .Contain("FValIOJsonValue Body;").And.Contain("ValIORequiredPresence_Body");
        renderer.Render(builder.BuildResultHeader(operation, client.Name)).Should()
            .Contain("FValIOJsonValue SuccessBody;").And.Contain("ValIORequiredPresence_SuccessBody");
        renderer.Render(builder.BuildEndpointFiles(client, operation).Source).Should()
            .Contain("SetJsonBodyFromProperty").And.NotContain("SetJsonBodyFromStruct<FPetDto>")
            .And.Contain("FValIOJsonValue DecodedBody");

        operation.RequestBody!.Type.Should().BeSameAs(type);
        owner.Properties[0].Type.Should().BeSameAs(type);
        Action standalone = () => CppTypeReferenceCollector.EnsureSupportedComposition(pet, context.ModelsByName);
        standalone.Should().Throw<NotSupportedException>().WithMessage("*typed variant codec*");
    }

    /// <summary>Checks numeric scalar references, nested aliases and exactly-one null semantics.</summary>
    [Test]
    public void NullableNamedValuesKeepEveryAlternativeAndPreserveScalarWidths()
    {
        var code = new IrModel
        {
            Name = "ActionCode", Properties = [], ScalarType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long }
        };
        var nil = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null };
        var choice = new IrModel
        {
            Name = "CodeOrText", Properties = [],
            Composition = new() { Kind = IrCompositionKind.AnyOf, Types = [Reference(code.Name), Text, nil] }
        };
        var overlap = new IrModel
        {
            Name = "OnlyNonNull", Properties = [],
            Composition = new() { Kind = IrCompositionKind.OneOf, Types = [Reference(choice.Name), nil] }
        };
        var record = new IrModel
        {
            Name = "Action", Properties = [Field("Code", Reference(code.Name)), Field("Value", Reference(choice.Name)),
                Field("Strict", Reference(overlap.Name))]
        };
        var context = CppDocumentContextFactory.Create(models: [record, overlap, choice, code]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        renderer.Render(builder.BuildModelHeader(code)).Should().Contain("using FActionCode = int64;");
        renderer.Render(builder.BuildModelHeader(record)).Should()
            .Contain("int64 Code = 0;").And.Contain("FValIOJsonValue Value;")
            .And.Contain("ValIONullablePresenceX_76616C7565_Value").And.Contain("ValIORequiredPresenceX_737472696374_Strict");
    }

    /// <summary>A concrete variant may reuse common fields without inheriting from the dynamic value alias.</summary>
    [Test]
    public void BranchFlattensSharedFieldsWithoutIntroducingRecursiveIncludes()
    {
        var pet = new IrModel
        {
            Name = "Pet", Properties = [Field("Kind", Text)],
            Composition = new() { Kind = IrCompositionKind.OneOf, Types = [Reference("Dog"), Reference("Cat")] }
        };
        var dog = new IrModel
        {
            Name = "Dog", Properties = [Field("Bark", Text), Field("Puppies", new IrArrayType { ElementType = Reference("Pet") })],
            Composition = new() { Kind = IrCompositionKind.AllOf, Types = [Reference("Pet")] }
        };
        var context = CppDocumentContextFactory.Create(models: [pet, dog, new() { Name = "Cat", Properties = [] }]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        new CppAstRenderer().Render(builder.BuildModelHeader(dog)).Should().Contain("FString Kind;")
            .And.Contain("FString Bark;").And.Contain("TArray<FValIOJsonValue> Puppies;")
            .And.NotContain("public FPet").And.NotContain("Pet.h");
    }

    /// <summary>Keeps simple inheritance native and preserves all predicates of a mixed or overlapping allOf.</summary>
    [Test]
    public void IntersectionsRetainConflictingAndNonObjectBranches()
    {
        var basis = new IrModel { Name = "BaseRecord", Properties = [Field("Name", Text)] };
        var derived = new IrModel
        {
            Name = "Detail", Properties = [Field("Note", Text)],
            Composition = new() { Kind = IrCompositionKind.AllOf, Types = [Reference(basis.Name)] }
        };
        var overlap = new IrModel(derived)
        {
            Name = "Overlap", Properties = [new IrProperty(Field("Name", Text)) { IsRequired = false }]
        };
        var mixed = new IrModel
        {
            Name = "Mixed", Properties = [Field("Common", Text)],
            Composition = new()
            {
                Kind = IrCompositionKind.AllOf,
                Types = [Reference(basis.Name), new IrUnionType { Types = [Reference(derived.Name), Reference(overlap.Name)] }]
            }
        };
        var context = CppDocumentContextFactory.Create(models: [mixed, derived, overlap, basis]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        renderer.Render(builder.BuildModelHeader(derived)).Should().Contain("public FBaseRecord").And.Contain("FString Note;");
        renderer.Render(builder.BuildModelHeader(overlap)).Should().Contain("using FOverlap = FValIOJsonValue;");
        renderer.Render(builder.BuildModelHeader(mixed)).Should().Contain("using FMixed = FValIOJsonValue;");
        var operation = new IrOperation
        {
            MethodName = "Read", Path = "/mixed", HttpMethod = "GET",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            Responses = [new() { StatusCode = "200", Type = Reference(mixed.Name), ContentTypes = ["application/json"] }]
        };
        var client = new IrClient { Name = "Readings", Operations = [operation] };
        renderer.Render(builder.BuildEndpointFiles(client, operation).Source).Should()
            .Contain("response.SuccessBody.all_of")
            .And.Contain("FValIOJsonSerializer::TryGetExactField(VariantObject, TEXT(\"common\"))")
            .And.Contain("FValIOJsonSerializer::TryGetExactField(CandidateObject, TEXT(\"name\"))")
            .And.Contain("FValIOJsonSerializer::TryGetExactField(CandidateObject, TEXT(\"note\"))");
    }

    /// <summary>Checks unsigned wire formats using reflected storage that spans the complete domain.</summary>
    /// <param name="kind">The normalized numeric primitive from the IR reader.</param>
    /// <param name="format">The format retained by the reader.</param>
    /// <param name="native">The value type exposed in a Blueprint.</param>
    [TestCase(IrPrimitiveKind.Integer, "uint8", "int32")]
    [TestCase(IrPrimitiveKind.Integer, "uint16", "int32")]
    [TestCase(IrPrimitiveKind.Integer, "ushort", "int32")]
    [TestCase(IrPrimitiveKind.Integer, "uint32", "int64")]
    [TestCase(IrPrimitiveKind.Long, "uint64", "FValIOJsonValue")]
    public void UnsignedFormatsUseTheSameStorageAtEveryBoundary(IrPrimitiveKind kind, string format, string native)
    {
        var primitive = new IrPrimitiveType { PrimitiveKind = kind, Format = format };
        var counter = new IrModel { Name = "Counter", Properties = [], ScalarType = primitive };
        var reference = Reference(counter.Name);
        var model = new IrModel
        {
            Name = "Record", Properties = [Field("Count", reference),
                Field("History", new IrArrayType { ElementType = reference })]
        };
        var operation = new IrOperation
        {
            MethodName = "SaveCount", HttpMethod = "POST", Path = "/counts",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            RequestBody = new() { Type = reference, IsRequired = true, ContentType = "application/json" },
            Responses = [new() { StatusCode = "200", Type = reference, ContentTypes = ["application/json"] }]
        };
        var context = CppDocumentContextFactory.Create(models: [model, counter]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        var initializer = format == "uint64" ? string.Empty : " = 0";
        renderer.Render(builder.BuildModelHeader(counter)).Should().Contain($"using FCounter = {native};");
        renderer.Render(builder.BuildModelHeader(model)).Should()
            .Contain($"{native} Count{initializer};").And.Contain($"TArray<{native}> History;");
        renderer.Render(builder.BuildParamsHeader(operation, "Counts")).Should().Contain($"{native} Body{initializer};");
        renderer.Render(builder.BuildResultHeader(operation, "Counts")).Should().Contain($"{native} SuccessBody{initializer};");
    }

    /// <summary>Includes the concrete item declaration in the standalone alias and in every reflected consumer.</summary>
    /// <param name="dictionary">Whether the alias is a string-keyed dictionary instead of an array.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void NamedCollectionHeadersResolveModelDependenciesBeforeReflection(bool dictionary)
    {
        var item = new IrModel { Name = "EntryDto", OriginalName = "Entry", Properties = [Field("Name", Text)] };
        var reference = Reference(item.Name);
        var collection = new IrModel
        {
            Name = "EntriesDto", OriginalName = "Entries", Properties = [],
            ScalarType = dictionary
                ? new IrDictionaryType { KeyType = Text, ValueType = reference }
                : new IrArrayType { ElementType = reference },
            Constraints = dictionary ? new() { MinProperties = 1 } : new() { MinItems = 2 }
        };
        var envelope = new IrModel { Name = "Envelope", Properties = [Field("Entries", Reference(collection.Name))] };
        var context = CppDocumentContextFactory.Create([envelope, collection, item]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        var native = dictionary ? "TMap<FString, FEntryDto>" : "TArray<FEntryDto>";
        renderer.Render(builder.BuildModelHeader(collection)).Should()
            .Contain("#include \"Entry.h\"").And.NotContain("EntryDto.h")
            .And.Contain($"using FEntriesDto = {native};").And.NotContain("USTRUCT(").And.NotContain(".generated.h");
        renderer.Render(builder.BuildModelHeader(envelope)).Should()
            .Contain("#include \"Entry.h\"").And.Contain($"{native} Entries;")
            .And.NotContain("#include \"Entries.h\"").And.NotContain("FEntriesDto Entries;")
            .And.Contain(dictionary ? "ValIOMinProperties = \"1\"" : "ValIOMinItems = \"2\"");
        renderer.Render(builder.BuildModelHeader(item)).Should().Contain("FString Name;").And.Contain("Entry.generated.h");
    }

    /// <summary>Uses the enum header only when the alias stores a native enum whose wire spelling survives reflection.</summary>
    /// <param name="token">The actual string sent by the server.</param>
    /// <param name="native">The storage selected for each map value.</param>
    /// <param name="include">The header declaring that storage type.</param>
    [TestCase("InUse", "EModeDto", "../Enums/Mode.h")]
    [TestCase("in-use", "FValIOJsonValue", "Serialization/ValIOJsonValue.h")]
    public void NamedDictionariesResolveWireEnumsBeforeSelectingIncludes(string token, string native, string include)
    {
        var mode = new IrEnum
        {
            Name = "ModeDto", OriginalName = "Mode", BaseType = IrEnumBaseType.String,
            Values = [new() { Name = "InUse", Value = token }]
        };
        var map = new IrModel
        {
            Name = "Modes", Properties = [],
            ScalarType = new IrDictionaryType { KeyType = Text, ValueType = Reference(mode.Name) }
        };
        var context = CppDocumentContextFactory.Create([map], [mode]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        new CppAstRenderer().Render(builder.BuildModelHeader(map)).Should()
            .Contain($"#include \"{include}\"").And.Contain($"using FModes = TMap<FString, {native}>;")
            .And.NotContain("ModeDto.h").And.NotContain(".generated.h");
    }

    /// <summary>Checks both rule getters and reflected consumers against macro expansion in scoped enum names.</summary>
    /// <param name="token">The exact wire text, also used as the enum default.</param>
    /// <param name="macro">Whether the platform preprocessor can replace the emitted identifier.</param>
    [TestCase("PI", true)]
    [TestCase("NULL", true)]
    [TestCase("EOF", true)]
    [TestCase("TRUE", true)]
    [TestCase("FALSE", true)]
    [TestCase("Pi", false)]
    [TestCase("True", false)]
    [TestCase("False", false)]
    public void EnumDefaultsNeverReferencePreprocessorMacros(string token, bool macro)
    {
        var constant = new IrEnum
        {
            Name = "Constant", BaseType = IrEnumBaseType.String, Constraints = new() { DefaultValue = token },
            Values = [new() { Name = token, Value = token }, new() { Name = "Other", Value = "Other" }]
        };
        var reference = Reference(constant.Name);
        var model = new IrModel
        {
            Name = "Payload",
            Properties = [new IrProperty(Field("Choice", reference)) { Constraints = new() { DefaultValue = token } }]
        };
        var operation = new IrOperation
        {
            MethodName = "Check", HttpMethod = "GET", Path = "/check", PathParameters = [], HeaderParameters = [],
            QueryParameters = [new() { Name = "Mode", Type = reference, IsRequired = false, DefaultValue = token }],
            Responses = [new() { StatusCode = "200", Type = reference, ContentTypes = ["application/json"] }]
        };
        var context = CppDocumentContextFactory.Create([model], [constant]);
        var document = new IrDocument(context.Document)
        {
            Clients = [new IrClient { Name = "Values", Operations = [operation] }]
        };
        var builder = new CppAstBuilder(new CppGenerationOptions(), new(document));
        var renderer = new CppAstRenderer();
        var files = builder.Build(document).Files.ToDictionary(pair => pair.Key, pair => renderer.Render(pair.Value));
        var all = string.Join("\n", files.Values);
        var native = macro ? "FValIOJsonValue" : "EConstant";
        files["Public/Rules/MODULERules.h"].Should()
            .Contain($"Constant_Value_DefaultJson = TEXT(\"\\\"{token}\\\"\")");
        files["Public/Rules/MODULERulesLibrary.h"].Should().Contain($"static {native} GetConstant_ValueDefaultValue();");
        all.Should().Contain($"{native} Choice").And.Contain($"{native} Mode").And.Contain($"{native} SuccessBody");
        if (macro)
            all.Should().Contain("using EConstant = FValIOJsonValue;").And.NotContain("EConstant::")
                .And.NotContain("enum class EConstant").And.Contain($"TEXT(\"{token}\")");
        else
            all.Should().Contain("enum class EConstant").And.Contain($"Constant_Value_DefaultValue = EConstant::{token};");
    }

    /// <summary>Stores an inner collection as JSON at the UHT boundary, including through a nullable named alias.</summary>
    [Test]
    public void NestedNamedCollectionsResolveBeforeChoosingTheRuntimeHeader()
    {
        var row = new IrModel { Name = "Row", Properties = [], ScalarType = new IrArrayType { ElementType = Text } };
        var rows = new IrModel
        {
            Name = "Rows", Properties = [],
            ScalarType = new IrNullableType { InnerType = new IrArrayType { ElementType = Reference(row.Name) } }
        };
        var table = new IrModel { Name = "Table", Properties = [Field("Data", Reference(rows.Name))] };
        var context = CppDocumentContextFactory.Create([table, rows, row]);
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var renderer = new CppAstRenderer();
        renderer.Render(builder.BuildModelHeader(rows)).Should()
            .Contain("#include \"Serialization/ValIOJsonValue.h\"").And.Contain("using FRows = TArray<FValIOJsonValue>;")
            .And.NotContain("Row.h");
        renderer.Render(builder.BuildModelHeader(table)).Should()
            .Contain("TArray<FValIOJsonValue> Data;").And.Contain("ValIONullablePresenceX_64617461_Data")
            .And.NotContain("TArray<TArray<");
    }

    /// <summary>Rejects recursive alternatives that never reach a concrete object boundary.</summary>
    [Test]
    public void AliasCyclesProduceAnExplicitDiagnostic()
    {
        var choice = new IrModel
        {
            Name = "Loop", Properties = [],
            Composition = new() { Kind = IrCompositionKind.AnyOf, Types = [Reference("Loop"), Text] }
        };
        var context = CppDocumentContextFactory.Create(models: [choice]);
        Action build = () => _ = new CppAstBuilder(new CppGenerationOptions(), context);
        build.Should().Throw<NotSupportedException>().WithMessage("*recursive value alias*Loop*");
    }
}
