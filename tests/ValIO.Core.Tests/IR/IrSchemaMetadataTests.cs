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
using ValIO.Core.Services;
using ValIO.Parsers.Services;
using ValIO.Tests.Fixtures;

namespace ValIO.Core.Tests.IR;

/// <summary>Checks that production parsing and IR translation preserve schema metadata at every HTTP use site.</summary>
[TestFixture]
public sealed class IrSchemaMetadataTests
{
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
