using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Exercises the shared symbol contract between UHT headers, DTO fields and native validation.</summary>
[TestFixture]
public sealed class UEContractRulesTests
{
    /// <summary>Verifies raw, rounded and excluded bounds for both reflected controls and integer guards.</summary>
    [Test]
    [SetCulture("ru-RU")]
    public void QueryUsesTheSameRuleInNativeCodeAndBlueprint()
    {
        var limit = new IrParameter
        {
            Name = "limit", IsRequired = false, Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer },
            DefaultValue = 8, Constraints = new IrPropertyConstraints
            {
                Min = 0, ExclusiveMin = 2.5m, Max = 100.9m, ExclusiveMax = 99.1m, MultipleOf = 2, DefaultValue = 8
            }
        };
        var document = Document([], [limit]);
        var files = Render(document);
        var constants = files["Public/Rules/PROBERules.h"];
        constants.Should().Contain("List_Query_Limit_MinExact = TEXT(\"0\")")
            .And.Contain("List_Query_Limit_IntegerMin = 0;")
            .And.Contain("List_Query_Limit_IntegerExclusiveMin = 2;")
            .And.Contain("List_Query_Limit_IntegerMax = 100;")
            .And.Contain("List_Query_Limit_IntegerExclusiveMax = 100;")
            .And.Contain("List_Query_Limit_MultipleOf = TEXT(\"2\")")
            .And.Contain("List_Query_Limit_DefaultValue = 8;")
            .And.Contain("List_Query_Limit_DefaultJson = TEXT(\"8\")")
            .And.NotContain("generated.h");
        var api = files["Private/Endpoints/List.cpp"];
        api.Should().Contain("FPROBERules::List_Query_Limit_IntegerExclusiveMin")
            .And.Contain("FPROBERules::List_Query_Limit_MultipleOf")
            .And.NotContain("Params.Limit <= 2");
        files["Public/Endpoints/List/ListParams.h"].Should().Contain("FPROBERules::List_Query_Limit_DefaultValue")
            .And.Contain("EValIOFieldPresence::Missing");
        files["Public/Rules/PROBERulesLibrary.h"].Should().Contain("class PROBE_API UPROBERulesLibrary")
            .And.Contain("UFUNCTION(BlueprintPure")
            .And.Contain("static FValIOFieldRules GetList_Query_LimitRules();")
            .And.Contain("static int32 GetList_Query_LimitDefaultValue();")
            .And.Contain("PROBERulesLibrary.generated.h");
        files["Private/Rules/PROBERulesLibrary.cpp"].Should()
            .Contain("Result.SetMin(FPROBERules::List_Query_Limit_MinExact);")
            .And.Contain("Result.SetDefaultJson(FPROBERules::List_Query_Limit_DefaultJson);")
            .And.Contain("Result.bRequired = FPROBERules::List_Query_Limit_Required;");
    }

    /// <summary>Checks presence and exact defaults including empty values and JSON composites.</summary>
    [Test]
    public void ModelDefaultsRetainWireKindsAndEscapePatterns()
    {
        var document = Document([
            Property("enabled", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean }, new() { DefaultValue = false }),
            Property("code", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
                new() { MinLength = 0, MaxLength = 16, Pattern = @"^\d{0,16}$", DefaultValue = "" }),
            Property("note", new IrNullableType { InnerType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } },
                new() { IsExplicitNullDefault = true }),
            Property("rows", new IrArrayType
            {
                ElementType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Constraints = new() { Min = 0 } }
            }, new() { MinItems = 0, MaxItems = 6, UniqueItems = false, DefaultValue = JsonSerializer.SerializeToElement(new[] { 1, 2 }) }),
            Property("metadata", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Any },
                new() { MinProperties = 0, MaxProperties = 10 })
        ], []);
        var files = Render(document);
        var native = files["Public/Rules/PROBERules.h"];
        native.Should().Contain("Payload_Enabled_DefaultValue = false;")
            .And.Contain("Payload_Code_DefaultValue = TEXT(\"\")")
            .And.Contain("Payload_Code_Pattern = TEXT(\"^\\\\d{0,16}$\")")
            .And.Contain("Payload_Note_DefaultJson = TEXT(\"null\")")
            .And.Contain("Payload_Note_Nullable = true;")
            .And.Contain("Payload_Rows_DefaultJson = TEXT(\"[1,2]\")")
            .And.Contain("Payload_Rows_Item_IntegerMin = 0;")
            .And.Contain("Payload_Rows_UniqueItems = false;")
            .And.Contain("Payload_Metadata_HasDefault = false;")
            .And.NotContain("Payload_Metadata_DefaultValue");
        files["Private/Rules/PROBERulesLibrary.cpp"].Should()
            .Contain("SetUniqueItems(FPROBERules::Payload_Rows_UniqueItems)")
            .And.Contain("SetMinProperties(FPROBERules::Payload_Metadata_MinProperties)")
            .And.Contain("SetPattern(FPROBERules::Payload_Code_Pattern)");
        files["Public/Models/Payload.h"].Should().Contain("FPROBERules::Payload_Enabled_DefaultValue");
        files["Public/Rules/PROBERulesLibrary.h"].Should()
            .Contain("static bool GetPayload_EnabledDefaultValue();")
            .And.Contain("static FString GetPayload_CodeDefaultValue();")
            .And.Contain("static FValIOJsonValue GetPayload_RowsDefaultValue();")
            .And.Contain("static FValIOJsonValue GetPayload_NoteDefaultValue();")
            .And.NotContain("GetPayload_MetadataDefaultValue");
    }

    /// <summary>Ensures value-equal parameters from different operations do not accidentally share an owner.</summary>
    [Test]
    public void EqualParameterValuesUseTheirOwnOperationSymbols()
    {
        var count = new IrParameter
        {
            Name = "count", IsRequired = false,
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }, DefaultValue = 0
        };
        var first = Document([], [count]);
        var list = first.Clients[0].Operations[0];
        var search = new IrOperation(list)
        {
            MethodName = "Search", OriginalMethodName = "Search", Path = "/search",
            QueryParameters = [new IrParameter(count)]
        };
        var document = new IrDocument(first)
        {
            Clients = [new IrClient { Name = "Items", Operations = [list, search] }]
        };
        var files = Render(document);
        foreach (var name in new[] { "List", "Search" })
            files[$"Public/Endpoints/{name}/{name}Params.h"].Should()
                .Contain($"FPROBERules::{name}_Query_Count_DefaultValue");
    }

    /// <summary>Verifies that no unrelated generation can rename rules or import a conflicting module.</summary>
    [Test]
    public void ModuleIsolationAndOwnerCollisionsAreDeterministic()
    {
        var document = Document([
            Property("some-id", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long }, new() { Min = long.MinValue }),
            Property("some_id", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long }, new() { Min = -7 })
        ], []);
        var builder = new CppAstBuilder(new CppGenerationOptions { ModuleApiMacro = "MOBILE_API" }, new(document));
        var renderer = new CppAstRenderer();
        var constants = renderer.Render(builder.BuildRules()["Public/Rules/MOBILERules.h"]);
        constants.Should().Contain("Payload_SomeId_IntegerMin = MIN_int64;")
            .And.Contain("Payload_SomeId_2_IntegerMin = -7;");
        var other = new CppAstBuilder(new CppGenerationOptions { ModuleApiMacro = "SERVER_API" }, new(document));
        renderer.Render(other.BuildRules()["Public/Rules/SERVERRules.h"]).Should().Contain("FSERVERRules")
            .And.NotContain("FMOBILERules");
        renderer.Render(builder.BuildRules()["Public/Rules/MOBILERules.h"]).Should().Be(constants);
    }

    /// <summary>Exports presence without inventing validation metadata on a field or its anonymous children.</summary>
    [Test]
    public void PlainFieldsAndParametersExposePresenceEvenWithoutValidationAttributes()
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var label = new IrProperty
        {
            Name = "Label", OriginalName = "label", IsRequired = true,
            Type = new IrNullableType { InnerType = text }
        };
        var filters = new IrParameter
        {
            Name = "Tags", OriginalName = "tags", IsRequired = false, Type = new IrArrayType { ElementType = text }
        };

        var files = Render(Document([label], [filters]));
        files["Public/Rules/PROBERules.h"].Should()
            .Contain("Payload_Label_Required = true;")
            .And.Contain("Payload_Label_Nullable = true;")
            .And.Contain("Payload_Label_HasDefault = false;")
            .And.Contain("List_Query_Tags_Required = false;")
            .And.Contain("List_Query_Tags_Nullable = false;")
            .And.NotContain("List_Query_Tags_Item_")
            .And.NotContain("Payload_Label_MaxLength");
        files["Public/Rules/PROBERulesLibrary.h"].Should()
            .Contain("GetPayload_LabelRules()")
            .And.Contain("GetList_Query_TagsRules()");
    }

    /// <summary>Verifies that a document with no applicable metadata stays free of rule dependencies.</summary>
    [Test]
    public void NoAnnotationsDoNotEmitAnEmptyLibrary()
    {
        var files = Render(Document([], []));
        files.Keys.Should().NotContain(path => path.Contains("/Rules/"));
        files.Values.Should().NotContain(text => text.Contains("Rules.h"));
    }

    /// <summary>Builds a field with a distinct wire name and explicit range metadata.</summary>
    /// <param name="name">Name in the schema.</param>
    /// <param name="type">Underlying schema and presence.</param>
    /// <param name="rules">Constraints to export.</param>
    /// <returns>A property suitable for the document fixture.</returns>
    private static IrProperty Property(string name, IrType type, IrPropertyConstraints rules) =>
        new() { Name = name, OriginalName = name, Type = type, IsRequired = false, Constraints = rules };

    /// <summary>Constructs a complete operation and model without a dependency on parser behavior.</summary>
    /// <param name="fields">The model fields.</param>
    /// <param name="query">The query contract.</param>
    /// <returns>A closed document that can be used by all generation stages.</returns>
    private static IrDocument Document(IReadOnlyList<IrProperty> fields, IReadOnlyList<IrParameter> query) =>
        new()
        {
            Metadata = new(), Enums = [],
            Models = [new IrModel { Name = "Payload", Properties = fields }],
            Clients = [new IrClient
            {
                Name = "Items", Operations = [new IrOperation
                {
                    MethodName = "List", Path = "/items", HttpMethod = "GET",
                    PathParameters = [], HeaderParameters = [], QueryParameters = query,
                    Responses = [new IrResponse { StatusCode = "204" }]
                }]
            }],
            TypeDependencies = new()
            {
                Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = ["Payload"]
            }
        };

    /// <summary>Renders all files with the same renderer used in the generator plugin.</summary>
    /// <param name="document">The fixture to emit.</param>
    /// <returns>Module-relative paths and C++ source contents.</returns>
    private static IReadOnlyDictionary<string, string> Render(IrDocument document)
    {
        var builder = new CppAstBuilder(new CppGenerationOptions { ModuleApiMacro = "PROBE_API" }, new(document));
        var renderer = new CppAstRenderer();
        return builder.Build(document).Files.ToDictionary(pair => pair.Key, pair => renderer.Render(pair.Value));
    }
}
