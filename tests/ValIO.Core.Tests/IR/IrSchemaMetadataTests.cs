using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Builders;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Services;
using ValIO.Parsers.Services;
using ValIO.Tests.Fixtures;

namespace ValIO.Core.Tests.IR;

/// <summary>Checks that production parsing and IR translation preserve schema metadata at every HTTP use site.</summary>
[TestFixture]
public sealed class IrSchemaMetadataTests
{
    /// <summary>Checks that explicit YAML kinds override quoting before enum inference and default extraction.</summary>
    /// <returns>The production parser and IR assertions for the tagged values.</returns>
    [Test]
    public async Task YamlTagsPreserveDefaultAndEnumKinds()
    {
        const string input = """
            openapi: 3.1.0
            info: { title: Defaults, version: '1' }
            paths: {}
            components:
              schemas:
                Flag: { type: boolean, default: !!bool "false" }
                Counter: { type: integer, default: !!int "9007199254740993" }
                Rate: { type: number, default: !!float '0.01234567890123456789123456789' }
                Note: { type: [string, 'null'], default: !!null 'null' }
                Tokens: { enum: [!!str false, !!str 123] }
                Codes: { type: integer, enum: [!!int "9", !!int "10"] }
            """;

        var ir = await ReadAsync("tagged.yaml", input: input);
        var models = ir.Models.ToDictionary(model => model.Name);
        DefaultJson(models["Flag"].Constraints!).Should().Be("false");
        DefaultJson(models["Counter"].Constraints!).Should().Be("9007199254740993");
        DefaultJson(models["Rate"].Constraints!).Should().Be("0.01234567890123456789123456789");
        models["Note"].Constraints!.IsExplicitNullDefault.Should().BeTrue();
        ir.Enums.Single(item => item.Name == "Tokens").Values.Select(item => JsonSerializer.Serialize(item.Value))
            .Should().Equal("\"false\"", "\"123\"");
        ir.Enums.Single(item => item.Name == "Codes").Values.Select(item => JsonSerializer.Serialize(item.Value))
            .Should().Equal("9", "10");
    }

    /// <summary>Prevents a constrained value reference from becoming object inheritance after schema normalization.</summary>
    /// <returns>The alias, dependency and initialization assertions after name affixing.</returns>
    [Test]
    public async Task ReferenceSiblingsPreserveNamedValueAliases()
    {
        const string input = """
            {
              "openapi":"3.1.0", "info":{"title":"Value aliases","version":"1"}, "paths":{},
              "components":{"schemas":{
                "Code":{"type":"string","maxLength":5,"default":"old"},
                "ShortCode":{"$ref":"#/components/schemas/Code","minLength":1,"default":"new"},
                "SelectedCode":{"$ref":"#/components/schemas/ShortCode","default":"OK"},
                "Codes":{"type":["array","null"],"items":{"$ref":"#/components/schemas/Code"},"minItems":1},
                "ShortList":{"$ref":"#/components/schemas/Codes","maxItems":4,"default":["new"]},
                "Base":{"type":"object","properties":{"label":{"type":"string"}}},
                "Derived":{"allOf":[{"$ref":"#/components/schemas/Base"}]}
              }}
            }
            """;

        var ir = await ReadAsync("aliases.json", new NameAffixOptions { ModelPrefix = "Api" }, input);
        var models = ir.Models.ToDictionary(model => model.Name);
        var code = models["ApiShortCode"];
        code.Composition.Should().BeNull();
        code.ScalarType.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiCode");
        code.Constraints!.MinLength.Should().Be(1);
        code.Constraints.MaxLength.Should().Be(5);
        DefaultJson(code.Constraints).Should().Be("\"new\"");
        DefaultJson(models["ApiCode"].Constraints!).Should().Be("\"old\"");
        var selected = models["ApiSelectedCode"];
        selected.Composition.Should().BeNull();
        selected.ScalarType.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiShortCode");
        selected.Constraints!.MinLength.Should().Be(1);
        selected.Constraints.MaxLength.Should().Be(5);
        DefaultJson(selected.Constraints).Should().Be("\"OK\"");
        ir.TypeDependencies.Dependencies["ApiSelectedCode"].Should().Equal("ApiShortCode");
        var list = models["ApiShortList"];
        list.Composition.Should().BeNull();
        list.ScalarType.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiCodes");
        list.Constraints!.MinItems.Should().Be(1);
        list.Constraints.MaxItems.Should().Be(4);
        DefaultJson(list.Constraints).Should().Be("[\"new\"]");
        ir.TypeDependencies.Dependencies["ApiShortList"].Should().Equal("ApiCodes");
        models["ApiCodes"].ScalarType.Should().BeOfType<IrNullableType>();
        models["ApiDerived"].ScalarType.Should().BeNull();
        models["ApiDerived"].Composition!.Kind.Should().Be(IrCompositionKind.AllOf);
    }

    /// <summary>Combines required lists across inline allOf arms for both models and flattened multipart requests.</summary>
    /// <returns>The required and nullable field assertions.</returns>
    [Test]
    public async Task RequiredNamesApplyToFieldsDeclaredByOtherAllOfMembers()
    {
        const string input = """
            {
              "openapi":"3.1.0", "info":{"title":"Presence","version":"1"},
              "paths":{"/file":{"post":{
                "operationId":"upload",
                "requestBody":{"content":{"multipart/form-data":{"schema":{"$ref":"#/components/schemas/Form"}}}},
                "responses":{"204":{"description":"Uploaded"}}
              }}},
              "components":{"schemas":{
                "Form":{"type":"object","required":["upload-file"],"allOf":[
                  {"type":"object","required":["note"],"properties":{
                    "upload-file":{"type":"string","format":"binary"},
                    "optional":{"type":"string"}
                  }}
                ],"properties":{"note":{"type":["string","null"],"default":null}}}
              }}
            }
            """;

        var ir = await ReadAsync("required.json", input: input);
        var form = ir.Clients.Single().Operations.Single().RequestBody!.Type.Should().BeOfType<IrModelReference>().Which;
        form.ModelName.Should().NotBe("Form");
        foreach (var name in new[] { "Form", form.ModelName })
        {
            var fields = ir.Models.Single(model => model.Name == name).Properties.ToDictionary(field => field.OriginalName);
            fields["upload-file"].IsRequired.Should().BeTrue();
            fields["optional"].IsRequired.Should().BeFalse();
            fields["note"].IsRequired.Should().BeTrue();
            fields["note"].Type.Should().BeOfType<IrNullableType>();
            fields["note"].Constraints!.IsExplicitNullDefault.Should().BeTrue();
        }
    }

    /// <summary>Strengthens an inherited field without changing its type, metadata or the base model.</summary>
    /// <returns>The forward-reference, derived declaration and flattened inheritance checks.</returns>
    [Test]
    public async Task RequiredNamesNarrowInheritedOptionalFields()
    {
        const string input = """
            openapi: 3.1.0
            info: { title: Inherited presence, version: '1' }
            paths: {}
            components:
              schemas:
                Derived:
                  allOf: [{ $ref: '#/components/schemas/Base' }]
                  required: [user-id]
                Child:
                  allOf: [{ $ref: '#/components/schemas/Intermediate' }, { required: [user-id] }]
                Adjacent: { $ref: '#/components/schemas/Base', required: [user-id] }
                Intermediate: { allOf: [{ $ref: '#/components/schemas/Base' }] }
                Base:
                  type: object
                  properties:
                    user-id: { type: [string, 'null'], minLength: 2, default: null }
                    label: { type: string }
            """;

        var ir = await ReadAsync("inherited.yaml", new NameAffixOptions { ModelPrefix = "Api" }, input);
        var models = ir.Models.ToDictionary(model => model.Name);
        var parent = models["ApiBase"].Properties.First();
        parent.IsRequired.Should().BeFalse();
        IrInheritancePlan.Resolve(models["ApiIntermediate"], models).BaseModelName.Should().Be("ApiBase");
        foreach (var name in new[] { "ApiDerived", "ApiChild", "ApiAdjacent" })
        {
            var model = models[name];
            var field = model.Properties.Should().ContainSingle().Which;
            field.OriginalName.Should().Be("user-id");
            field.IsRequired.Should().BeTrue();
            field.Type.Should().BeOfType<IrNullableType>();
            field.Constraints!.MinLength.Should().Be(2);
            field.Constraints.IsExplicitNullDefault.Should().BeTrue();
            var plan = IrInheritancePlan.Resolve(model, models);
            plan.UseInheritance.Should().BeFalse();
            plan.EffectiveProperties.Select(item => item.IsRequired).Should().Equal(true, false);
            IrInheritancePlan.FlattenProperties(model, models).Should().Equal(plan.EffectiveProperties);
        }
    }

    /// <summary>Ensures use-site assertions on octet streams never select the string or JSON codec.</summary>
    /// <returns>The request, response and alternative representation checks.</returns>
    [Test]
    public async Task OctetStreamsLowerConstrainedReferencesWithoutChangingJsonAliases()
    {
        const string input = """
            openapi: 3.1.0
            info: { title: Bytes, version: '1' }
            paths:
              /dump:
                post:
                  operationId: dumpData
                  requestBody:
                    required: true
                    content:
                      application/octet-stream:
                        schema: { $ref: '#/components/schemas/Bytes', maxLength: 8 }
                  responses:
                    '201':
                      description: Result
                      content:
                        application/octet-stream:
                          schema: { $ref: '#/components/schemas/Bytes', maxLength: 8 }
                        application/json:
                          schema: { $ref: '#/components/schemas/Bytes', maxLength: 8 }
                        application/octet-stream; version=2:
                          schema: { $ref: '#/components/schemas/ShortBytes' }
            components:
              schemas:
                Bytes: { type: string, minLength: 1 }
                ShortBytes: { $ref: '#/components/schemas/Bytes', maxLength: 8 }
            """;

        var ir = await ReadAsync("bytes.yaml", input: input);
        var operation = ir.Clients.Single().Operations.Single();
        var response = operation.Responses.Single();
        foreach (var type in new[] { operation.RequestBody!.Type, response.Type!, response.MediaTypes[2].Type! })
        {
            type.Should().BeOfType<IrPrimitiveType>().Which.PrimitiveKind.Should().Be(IrPrimitiveKind.Binary);
            type.Constraints!.MinLength.Should().Be(1);
            type.Constraints.MaxLength.Should().Be(8);
        }
        response.MediaTypes[1].Type.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("Bytes");
        ir.Models.Single(model => model.Name == "Bytes").ScalarType.Should().BeOfType<IrPrimitiveType>()
            .Which.PrimitiveKind.Should().Be(IrPrimitiveKind.String);
    }

    /// <summary>Keeps JSON null out of enum declarations while preserving its effect on typed references.</summary>
    /// <returns>The production reader, literal description and nested reference checks.</returns>
    [Test]
    public async Task NullableEnumReferencesPreserveNullAndDescriptionPositions()
    {
        const string input = """
            {
              "openapi":"3.1.0", "info":{"title":"Nullable enum","version":"1"}, "paths":{},
              "components":{"schemas":{
                "State":{"type":["string","null"],"enum":["off",null,"on"],
                  "x-enum-descriptions":["Disabled","Missing","Enabled"]},
                "Code":{"type":["integer","null"],"enum":[null,0,1]},
                "Strict":{"type":["string","null"],"enum":["off","on"]},
                "Record":{"type":"object","required":["state"],"properties":{
                  "state":{"$ref":"#/components/schemas/State"},
                  "codes":{"type":"array","items":{"$ref":"#/components/schemas/Code"}},
                  "strict":{"$ref":"#/components/schemas/Strict"}
                }}
              }}
            }
            """;

        var ir = await ReadAsync("enum.json", new NameAffixOptions { EnumPrefix = "Api" }, input);
        var state = ir.Enums.Single(item => item.Name == "ApiState");
        state.Values.Select(item => item.Value.ToString()).Should().Equal("off", "on");
        state.Values.Select(item => item.Description).Should().Equal("Disabled", "Enabled");
        var fields = ir.Models.Single().Properties.ToDictionary(item => item.OriginalName);
        fields["state"].IsRequired.Should().BeTrue();
        fields["state"].Type.Should().BeOfType<IrNullableType>().Which.InnerType.Should()
            .BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiState");
        fields["codes"].IsRequired.Should().BeFalse();
        var element = fields["codes"].Type.Should().BeOfType<IrArrayType>().Which.ElementType;
        element.Should().BeOfType<IrNullableType>().Which.InnerType.Should()
            .BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiCode");
        fields["strict"].Type.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiStrict");
    }

    /// <summary>Preserves signed numbers, whitespace and explicitly keyed descriptions across identifier collisions.</summary>
    /// <returns>The wire literal and deterministic identifier assertions.</returns>
    [Test]
    public async Task CollidingEnumNamesKeepDistinctWireValuesAndReserveExistingNames()
    {
        const string input = """
            {
              "openapi":"3.1.0", "info":{"title":"Enum names","version":"1"}, "paths":{},
              "components":{"schemas":{
                "Direction":{"type":"integer","enum":[-1,1,0],"x-enum-descriptions":{"-1":"Down","1":"Up"}},
                "Flags":{"enum":["test-test","test_test","test_test_2","test test"," test ","test"],
                  "x-enum-descriptions":{"test-test":"Dash","test_test":"Underscore"," test ":"Padded","test":"Plain"}}
              }}
            }
            """;

        var ir = await ReadAsync("enum-names.json", input: input);
        var directions = ir.Enums.Single(item => item.Name == "Direction").Values;
        directions.Select(item => item.Name).Should().Equal("_1", "_1_2", "_0");
        directions.Select(item => JsonSerializer.Serialize(item.Value)).Should().Equal("-1", "1", "0");
        directions.Select(item => item.Description).Should().Equal("Down", "Up", null);
        var flags = ir.Enums.Single(item => item.Name == "Flags").Values;
        flags.Select(item => item.Name).Should().Equal("test_test", "test_test_3", "test_test_2", "test_test_4", "_test_", "test");
        flags.Select(item => item.Value.ToString()).Should().Equal("test-test", "test_test", "test_test_2", "test test", " test ", "test");
        flags.Select(item => item.Description).Should().Equal("Dash", "Underscore", null, null, "Padded", "Plain");
    }

    /// <summary>Infers strings only from homogeneous scalar sets and preserves references and descriptions.</summary>
    /// <returns>The asynchronous document parsing and declaration assertions.</returns>
    [Test]
    public async Task EnumWithoutTypePreservesOnlyUnambiguousStringDeclarations()
    {
        var ir = await ReadAsync("CoreIR/string-enum-without-type.json");

        var direction = ir.Enums.Should().ContainSingle().Which;
        direction.Name.Should().Be("OrderByDirection");
        direction.BaseType.Should().Be(IrEnumBaseType.String);
        direction.Values.Select(item => item.Value?.ToString()).Should().Equal("ascending", "descending");
        direction.Values.Select(item => item.Description).Should().Equal("Smaller values first", "Larger values first");
        ir.Models.Select(item => item.Name).Should().BeEquivalentTo(
            "Sort", "Mixed", "Uncertain", "ObjectWithMetadata", "Constrained");
        var field = ir.Models.Single(item => item.Name == "Sort").Properties.Single();
        field.Type.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be(direction.Name);
    }

    /// <summary>Verifies copied rules remain equal and every new keyword contributes to value semantics.</summary>
    [Test]
    public void ConstraintEqualityIncludesEveryCollectionRuleAndExplicitNull()
    {
        var source = new IrPropertyConstraints
        {
            MultipleOf = 0.125m,
            MinItems = 0,
            MaxItems = 3,
            UniqueItems = false,
            MinProperties = 0,
            MaxProperties = 2,
            IsExplicitNullDefault = true
        };
        var copy = new IrPropertyConstraints(source);
        copy.Should().Be(source);
        copy.GetHashCode().Should().Be(source.GetHashCode());
        var variants = new HashSet<IrPropertyConstraints>
        {
            source, copy,
            new(source) { MultipleOf = null },
            new(source) { MinItems = null },
            new(source) { MaxItems = null },
            new(source) { UniqueItems = null },
            new(source) { MinProperties = null },
            new(source) { MaxProperties = null },
            new(source) { IsExplicitNullDefault = false }
        };
        variants.Should().HaveCount(8);
    }

    /// <summary>Distinguishes local overrides, inherited annotations, explicit null, and omitted defaults.</summary>
    /// <returns>The asynchronous assertion operation.</returns>
    [Test]
    public async Task ModelsPreserveReferencesAndExplicitDefaultsWithoutMutatingTheComponent()
    {
        var ir = await ReadAsync("constraints-3.1.json");
        var priority = ir.Enums.Single(item => item.Name == "Priority");
        priority.Constraints!.MultipleOf.Should().Be(2);
        DefaultJson(priority.Constraints).Should().Be("0");
        var amount = ir.Models.Single(model => model.Name == "Amount");
        amount.Constraints!.Min.Should().Be(0);
        amount.Constraints.ExclusiveMin.Should().BeNull();
        amount.Constraints.ExclusiveMax.Should().Be(100);
        amount.Constraints.MultipleOf.Should().Be(0.25m);
        DefaultJson(amount.Constraints).Should().Be("0");
        amount.ScalarType!.Constraints!.MultipleOf.Should().Be(0.25m);

        var order = ir.Models.Single(model => model.Name == "Order");
        order.Constraints!.MinProperties.Should().Be(0);
        order.Constraints.MaxProperties.Should().Be(10);
        var fields = order.Properties.ToDictionary(field => field.OriginalName);
        var subtotal = fields["subtotal"];
        subtotal.Type.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("Amount");
        subtotal.Type.Constraints!.Max.Should().Be(12.5m);
        subtotal.Constraints!.MultipleOf.Should().Be(0.25m);
        DefaultJson(subtotal.Constraints).Should().Be("2.5");
        DefaultJson(fields["charge"].Constraints!).Should().Be("0");
        fields["charge"].Constraints!.Max.Should().BeNull();

        fields["note"].Constraints!.IsExplicitNullDefault.Should().BeTrue();
        fields["note"].Constraints!.HasDefault.Should().BeTrue();
        fields["note"].Constraints!.DefaultValue.Should().BeNull();
        fields["comment"].Constraints!.HasDefault.Should().BeFalse();
        var metadata = fields["metadata"].Type.Should().BeOfType<IrModelReference>().Which;
        var key = ir.Models.Single(model => model.Name == metadata.ModelName).Properties.Single();
        key.OriginalName.Should().Be("key");
        key.Constraints!.MaxLength.Should().Be(15);
        DefaultJson(key.Constraints).Should().Be("\"\"");
    }

    /// <summary>Checks named container aliases, their element dependencies, and ordinary recursive object declarations.</summary>
    /// <returns>The asynchronous assertion operation.</returns>
    [Test]
    public async Task NamedContainersRetainElementRulesAndAffixedReferences()
    {
        var ir = await ReadAsync("constraints-3.1.json", new NameAffixOptions { ModelPrefix = "Api" });
        var models = ir.Models.ToDictionary(model => model.Name);
        var prices = models["ApiPrices"].ScalarType.Should().BeOfType<IrArrayType>().Which;
        prices.Constraints!.MinItems.Should().Be(1);
        prices.Constraints.UniqueItems.Should().BeTrue();
        prices.ElementType.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiAmount");
        prices.ElementType.Constraints!.MultipleOf.Should().Be(0.25m);
        var book = models["ApiPriceBook"].ScalarType.Should().BeOfType<IrNullableType>().Which;
        book.Constraints!.MaxProperties.Should().Be(5);
        var value = book.InnerType.Should().BeOfType<IrDictionaryType>().Which.ValueType;
        value.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiPrices");
        value.Constraints!.MinItems.Should().Be(1);
        ir.TypeDependencies.Dependencies["ApiPriceBook"].Should().Equal("ApiPrices");
        ir.TypeDependencies.Dependencies["ApiPrices"].Should().Equal("ApiAmount");
        models["ApiTree"].ScalarType.Should().BeNull();
        models["ApiChildren"].ScalarType.Should().BeOfType<IrArrayType>();
        models["ApiExtensible"].ScalarType.Should().BeNull();
        models["ApiExtensible"].Properties.Single().OriginalName.Should().Be("name");
    }

    /// <summary>Stops pure container cycles before backends attempt unbounded alias expansion.</summary>
    /// <returns>The asynchronous assertion operation.</returns>
    [Test]
    public async Task RecursiveAliasWithoutObjectBoundaryReportsItsName()
    {
        const string fixture = "constraints-3.1.json";
        var source = OpenApiFixture.Read(fixture).Replace("#/components/schemas/Tree", "#/components/schemas/Children",
            StringComparison.Ordinal);
        Func<Task> read = () => ReadAsync(fixture, input: source);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Recursive value alias*Children*");
    }

    /// <summary>Separates collection, element, map value, and nullable wrapper rules from alternative predicates.</summary>
    /// <returns>The asynchronous assertion operation.</returns>
    [Test]
    public async Task CollectionRulesRemainOnTheirOwnValuesAndAlternativesStayDistinct()
    {
        var ir = await ReadAsync("constraints-3.1.json");
        var fields = ir.Models.Single(model => model.Name == "Order").Properties.ToDictionary(field => field.OriginalName);
        var codes = fields["codes"];
        codes.Constraints!.MinItems.Should().Be(0);
        codes.Constraints.MaxItems.Should().Be(3);
        codes.Constraints.UniqueItems.Should().BeFalse();
        codes.Constraints.DefaultValue.Should().BeOfType<JsonArray>().Which.Count.Should().Be(0);
        var element = codes.Type.Should().BeOfType<IrArrayType>().Which.ElementType;
        element.Constraints!.MultipleOf.Should().Be(5);
        DefaultJson(element.Constraints).Should().Be("0");
        var counts = fields["counts"];
        counts.Constraints!.MinProperties.Should().Be(0);
        counts.Constraints.MaxProperties.Should().Be(4);
        counts.Constraints.DefaultValue.Should().BeOfType<JsonObject>().Which.Count.Should().Be(0);
        var value = counts.Type.Should().BeOfType<IrDictionaryType>().Which.ValueType;
        value.Constraints!.Max.Should().Be(20);
        DefaultJson(value.Constraints).Should().Be("0");

        var wrapped = fields["wrapped"];
        wrapped.Type.Should().BeOfType<IrNullableType>();
        wrapped.Constraints!.MinItems.Should().Be(2);
        wrapped.Constraints.MaxItems.Should().Be(4);
        wrapped.Constraints.UniqueItems.Should().BeTrue();
        DefaultJson(wrapped.Constraints).Should().Be("[1,2]");
        var choices = fields["alternatives"];
        choices.Constraints.Should().BeNull();
        var arms = choices.Type.Should().BeOfType<IrUnionType>().Which.Types;
        arms.Select(arm => arm.Constraints!.MultipleOf).Should().Equal(2m, 3m);
        arms.Should().OnlyContain(arm => arm.Constraints != null && !arm.Constraints.HasDefault);
    }

    /// <summary>Preserves reusable and media schemas in operation parameters, bodies and response headers after affixing.</summary>
    /// <returns>The asynchronous assertion operation.</returns>
    [Test]
    public async Task HttpContractsRetainTypedHeadersAndAlternateRepresentationsWhenAffixed()
    {
        var ir = await ReadAsync("constraints-3.1.json", new NameAffixOptions { ModelPrefix = "Api" });
        var operation = ir.Clients.SelectMany(client => client.Operations).Single(item => item.Path == "/orders/{id}");
        operation.PathParameters.Single().Constraints!.MultipleOf.Should().Be(2);
        var price = operation.QueryParameters.Single();
        price.Type.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiAmount");
        price.Type.Constraints!.MultipleOf.Should().Be(0.25m);
        price.DefaultValue.Should().Be(price.Constraints!.DefaultValue);
        DefaultJson(price.Constraints).Should().Be("0");
        var tag = operation.HeaderParameters.Single();
        tag.Constraints!.MaxLength.Should().Be(16);
        DefaultJson(tag.Constraints).Should().Be("\"\"");
        operation.RequestBody!.Type.Constraints!.MaxProperties.Should().Be(10);
        var response = operation.Responses.Single();
        DefaultJson(response.Type!.Constraints!).Should().Be("0");
        DefaultJson(response.MediaTypes.Single(media => media.Name == "text/plain").Type!.Constraints!).Should().Be("\"\"");
        response.Headers.Select(header => header.Name).Should().BeEquivalentTo("X-Quota", "X-Enabled", "X-Details");
        var quota = response.Headers.Single(header => header.Name == "X-Quota");
        quota.IsRequired.Should().BeTrue();
        quota.Style.Should().Be(IrParameterStyle.Simple);
        quota.Explode.Should().BeFalse();
        quota.ContentType.Should().BeNull();
        quota.Type.Should().BeOfType<IrModelReference>().Which.ModelName.Should().Be("ApiAmount");
        quota.Type!.Constraints!.MultipleOf.Should().Be(0.25m);
        DefaultJson(quota.Type.Constraints).Should().Be("0");
        var enabled = response.Headers.Single(header => header.Name == "X-Enabled");
        enabled.ContentType.Should().Be("application/json");
        DefaultJson(enabled.Type!.Constraints!).Should().Be("false");
        var details = response.Headers.Single(header => header.Name == "X-Details");
        details.Style.Should().Be(IrParameterStyle.Simple);
        details.Explode.Should().BeTrue();
        details.Type!.Constraints!.MaxProperties.Should().Be(2);
        new IrResponseHeader(details) { Explode = false }.Should().NotBe(details);
        new IrResponseHeader { Name = quota.Name, IsRequired = true }.Should().NotBe(quota);
    }

    /// <summary>Checks raw media inference and nullable byte constraints across primary and secondary payloads.</summary>
    /// <returns>The asynchronous assertion operation.</returns>
    [Test]
    public async Task RawMediaAreInferredWithoutChangingPresenceOrLosingConstraints()
    {
        var ir = await ReadAsync("constraints-3.1.json");
        var raw = ir.Clients.SelectMany(client => client.Operations).Single(item => item.Path == "/raw");
        raw.RequestBody!.Type.Should().BeOfType<IrPrimitiveType>().Which.PrimitiveKind.Should().Be(IrPrimitiveKind.Binary);
        var ok = raw.Responses.Single(response => response.StatusCode == "200");
        var nullable = ok.Type.Should().BeOfType<IrNullableType>().Which;
        nullable.Constraints!.MaxLength.Should().Be(1024);
        var bytes = nullable.InnerType.Should().BeOfType<IrPrimitiveType>().Which;
        bytes.PrimitiveKind.Should().Be(IrPrimitiveKind.Binary);
        bytes.Format.Should().Be("binary");
        ok.MediaTypes[1].Type.Should().BeOfType<IrPrimitiveType>().Which.PrimitiveKind.Should().Be(IrPrimitiveKind.String);
        var created = raw.Responses.Single(response => response.StatusCode == "201");
        created.Type.Should().BeOfType<IrPrimitiveType>().Which.PrimitiveKind.Should().Be(IrPrimitiveKind.String);
        created.MediaTypes[1].Type.Should().BeOfType<IrPrimitiveType>().Which.PrimitiveKind.Should().Be(IrPrimitiveKind.Binary);
    }

    /// <summary>Checks that media parameters and casing affect neither JSON nor form selection.</summary>
    /// <param name="contentType">The unmodified wire declaration.</param>
    /// <param name="json">Whether JSON serialization applies.</param>
    /// <param name="multipart">Whether multipart serialization applies.</param>
    /// <param name="encoded">Whether URL encoding applies.</param>
    [TestCase("Application/JSON; charset=utf-8", true, false, false)]
    [TestCase("application/problem+Json; charset=UTF-8", true, false, false)]
    [TestCase("multipart/form-data; boundary=example", false, true, false)]
    [TestCase("APPLICATION/X-WWW-FORM-URLENCODED; charset=utf-8", false, false, true)]
    [TestCase("application/json-seq", false, false, false)]
    public void MediaClassificationPreservesOriginalSpelling(string contentType, bool json, bool multipart, bool encoded)
    {
        var body = new IrRequestBody
        {
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
            ContentType = contentType,
            IsRequired = false
        };
        body.IsJson.Should().Be(json);
        body.IsForm.Should().Be(multipart || encoded);
        body.IsMultipartFormData.Should().Be(multipart);
        body.IsFormUrlEncoded.Should().Be(encoded);
        body.ContentType.Should().Be(contentType);
        var node = new HttpAstBuilder().BuildRequestBody(body, _ => new SimpleTypeNode(new IdentifierNode("string")));
        node.RequestBodyKind.Should().Be(json ? RequestBodyKind.Json : multipart ? RequestBodyKind.MultipartFormData
            : encoded ? RequestBodyKind.FormData : RequestBodyKind.Raw);
        node.ContentType.Should().Be(contentType);
    }

    /// <summary>Preserves form constraints when lowering multipart file arrays and URL-encoded scalar fields.</summary>
    /// <param name="path">The endpoint selecting the form encoding.</param>
    /// <returns>The asynchronous assertion operation.</returns>
    [TestCase("/form")]
    [TestCase("/upload")]
    public async Task FormModelsKeepRootAndFieldRules(string path)
    {
        var ir = await ReadAsync("constraints-3.1.json");
        var body = ir.Clients.SelectMany(client => client.Operations).Single(item => item.Path == path).RequestBody!;
        var reference = body.Type.Should().BeOfType<IrModelReference>().Which;
        reference.Constraints!.MaxProperties.Should().Be(2);
        var form = ir.Models.Single(model => model.Name == reference.ModelName);
        form.Constraints!.MaxProperties.Should().Be(2);
        DefaultJson(form.Properties.Single(field => field.OriginalName == "enabled").Constraints!).Should().Be("false");
        if (path == "/upload")
        {
            var files = form.Properties.Single(field => field.OriginalName == "files");
            files.Constraints!.MinItems.Should().Be(1);
            files.Type.Constraints!.MaxItems.Should().Be(5);
            files.Type.Should().BeOfType<IrArrayType>().Which.ElementType.Should().BeOfType<IrPrimitiveType>()
                .Which.PrimitiveKind.Should().Be(IrPrimitiveKind.File);
        }
        else
        {
            DefaultJson(form.Properties.Single(field => field.OriginalName == "label").Constraints!).Should().Be("\"\"");
        }
    }

    /// <summary>Checks boolean exclusivity in both field orders and keeps arbitrary precision scalar defaults.</summary>
    /// <returns>The asynchronous assertion operation.</returns>
    [Test]
    public async Task Yaml30PreservesBooleanExclusivityAndOriginalNumericAndStringDefaults()
    {
        var ir = await ReadAsync("constraints-3.0.yaml");
        var operation = ir.Clients.SelectMany(client => client.Operations).Single();
        var request = operation.RequestBody!.Type.Constraints!;
        request.ExclusiveMin.Should().Be(-0.5m);
        request.Min.Should().BeNull();
        request.Max.Should().Be(12.5m);
        request.ExclusiveMax.Should().BeNull();
        DefaultJson(request).Should().Be("0.1234567890123456789012345678912345");
        var response = operation.Responses.Single();
        response.Type!.Constraints!.Min.Should().Be(0);
        response.Type.Constraints.MultipleOf.Should().Be(0.25m);
        response.Type.Constraints.ExclusiveMax.Should().Be(20);
        DefaultJson(response.Type.Constraints).Should().Be("0");
        DefaultJson(response.MediaTypes[1].Type!.Constraints!).Should().Be("\"0.1234567890123456789012345678912345\"");
    }

    /// <summary>Rejects underflow and rounding before the affected value can become a different validation rule.</summary>
    /// <param name="fixture">The input serialization and dialect.</param>
    /// <param name="source">The existing constraint to replace.</param>
    /// <param name="invalid">A keyword with an unrepresentable numeric value.</param>
    /// <param name="expected">A diagnostic identifying the invalid annotation.</param>
    /// <returns>The asynchronous assertion operation.</returns>
    [TestCase("constraints-3.1.json", "\"multipleOf\": 0.25", "\"multipleOf\": 1e-40", "multipleOf")]
    [TestCase("constraints-3.0.yaml", "multipleOf: 0.25", "multipleOf: 0.1234567890123456789012345678912345", "multipleOf")]
    [TestCase("constraints-3.0.yaml", "minimum: -0.5", "minimum: 1e-40", "bound")]
    public async Task LossyConstraintsAreRejected(string fixture, string source, string invalid, string expected)
    {
        var input = OpenApiFixture.Read(fixture).Replace(source, invalid, StringComparison.Ordinal);
        Func<Task> read = () => ReadAsync(fixture, input: input);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{expected}*");
    }

    /// <summary>Serializes the retained annotation independently of the reader's CLR scalar representation.</summary>
    /// <param name="constraints">The keyword set expected to contain a default.</param>
    /// <returns>The scalar or structured default in JSON syntax.</returns>
    private static string DefaultJson(IrPropertyConstraints constraints)
    {
        constraints.HasDefault.Should().BeTrue();
        return JsonSerializer.Serialize(constraints.DefaultValue);
    }

    /// <summary>Runs a fixture through the production parser and normal IR and naming passes.</summary>
    /// <param name="fixture">The input file under the OpenAPI fixture directory.</param>
    /// <param name="affixes">Optional declaration name changes.</param>
    /// <param name="input">Optional replacement text for malformed constraint tests.</param>
    /// <returns>The translated operation and model contracts.</returns>
    private static async Task<IrDocument> ReadAsync(string fixture, NameAffixOptions? affixes = null, string? input = null)
    {
        var parser = new OpenApiDocumentParser(new NoHttp(), NullLogger<OpenApiDocumentParser>.Instance);
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input ?? OpenApiFixture.Read(fixture)));
        var document = await parser.ParseFromStreamAsync(stream, null);
        return new IrBuilder(new SchemaResolver(document), new NamingConverter()).BuildFromOpenApi(document, affixOptions: affixes);
    }

    /// <summary>Guards the local fixture tests against unintended HTTP dependencies.</summary>
    private sealed class NoHttp : IHttpClientFactory
    {
        /// <inheritdoc/>
        /// <exception cref="InvalidOperationException">A fixture attempted to issue a network request.</exception>
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Fixtures must be local.");
    }
}
