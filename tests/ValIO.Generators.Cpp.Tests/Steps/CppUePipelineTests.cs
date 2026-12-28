using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.Cpp;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Steps;

/// <summary>
/// Регрессионный замок рефакторинга «фасад → шаги»: пайплайн UE-профиля
/// обязан давать тот же набор файлов и то же содержимое побайтово, что и
/// монолитный CppAstBuilder.Build на одном и том же IrDocument.
/// </summary>
[TestFixture]
public class CppUePipelineTests
{
    private static IrProperty Prop(string originalName, string pascalName, IrPrimitiveKind kind, bool required = true) => new()
    {
        OriginalName = originalName,
        Name = pascalName,
        Type = new IrPrimitiveType { PrimitiveKind = kind },
        IsRequired = required,
    };

    /// <summary>Defines an operation with a typed result and an alternate bodyless status.</summary>
    /// <returns>The shared Unreal pipeline fixture.</returns>
    private static IrDocument BuildDocument()
    {
        var model = new IrModel
        {
            Name = "BuildingModel",
            Properties =
            [
                Prop("buildingId", "BuildingId", IrPrimitiveKind.Long),
                Prop("displayName", "DisplayName", IrPrimitiveKind.String, required: false),
            ],
        };

        var statusEnum = new IrEnum
        {
            Name = "OrderStatus",
            BaseType = IrEnumBaseType.String,
            Values =
            [
                new IrEnumValue { Name = "Placed", Value = "placed" },
                new IrEnumValue { Name = "Approved", Value = "approved" },
            ],
        };

        var operation = new IrOperation
        {
            MethodName = "GetOrderById",
            HttpMethod = "GET",
            Path = "/v2/store/order/{orderId}",
            PathParameters =
            [
                new IrParameter
                {
                    Name = "orderId",
                    Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long },
                    IsRequired = true,
                },
            ],
            QueryParameters = [],
            HeaderParameters = [],
            Responses =
            [
                new IrResponse
                {
                    StatusCode = "200",
                    Type = new IrModelReference { ModelName = "BuildingModel" },
                },
                new IrResponse { StatusCode = "default" },
                new IrResponse { StatusCode = "204" },
            ],
        };

        return new IrDocument
        {
            Metadata = new IrDocumentMetadata(),
            Models = [model],
            Enums = [statusEnum],
            Clients = [new IrClient { Name = "Store", Operations = [operation] }],
            TypeDependencies = new IrTypeDependencyGraph
            {
                Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = ["BuildingModel", "OrderStatus"],
            },
        };
    }

    /// <summary>Renders the document-bound facade as the pipeline parity baseline.</summary>
    /// <param name="document">The exact document retained by the facade context.</param>
    /// <returns>The generated file contents indexed by relative path.</returns>
    private static Dictionary<string, string> RenderViaFacade(IrDocument document)
    {
        var facade = new CppAstBuilder(new CppGenerationOptions(), new IrDocumentContext(document));
        var build = facade.Build(document);
        var renderer = new CppAstRenderer();
        return build.Files.ToDictionary(kv => kv.Key, kv => renderer.Render(kv.Value));
    }

    private static async Task<Dictionary<string, string>> RenderViaPipeline(IrDocument document, object? pluginOptions)
    {
        var services = new ServiceCollection()
            .AddSingleton<ICppAstRenderer, CppAstRenderer>()
            .BuildServiceProvider();

        var pipeline = new CppGeneratorPlugin().CreatePipeline(services);
        var context = new GenerationContext
        {
            IrDocument = document,
            Configuration = new GenerationConfiguration { LanguageId = "cpp", PluginOptions = pluginOptions },
            PluginOptions = pluginOptions,
        };
        await pipeline.ExecuteAsync(context);
        return context.GeneratedFiles.ToDictionary(f => f.RelativePath, f => f.Content);
    }

    /// <summary>Verifies runtime-owned success and lifetime checks and stable Blueprint metadata.</summary>
    /// <returns>A task that completes after rendering and checking an Unreal operation.</returns>
    [Test]
    public async Task UeOperation_UsesRuntimeSemanticsAndStableMetadata()
    {
        var files = await RenderViaPipeline(BuildDocument(), new CppGenerationOptions { Runtime = CppRuntimeProfile.Ue });
        const string prefix = "Public/Endpoints/GetOrderById/GetOrderById";
        files[prefix + "Result.h"].Should().Contain("return Response.IsSuccess();")
            .And.Contain("FString ValidationError;");
        files["Private/Endpoints/GetOrderById.cpp"].Should()
            .Contain("const bool bIsResponseSuccess = Response.IsSuccess();")
            .And.Contain("if (bIsResponseSuccess)")
            .And.Contain("Response.StatusCode == 204")
            .And.Contain("FValIOJsonSerializer::TryGetExactField(JsonObject, TEXT(\"buildingId\"))")
            .And.Contain("return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.buildingId.missing\"));")
            .And.Contain("const bool bJsonObjectConverted = FValIOJsonSerializer::JsonObjectToStruct(JsonObject, FBuildingModel::StaticStruct(), &DecodedBody);")
            .And.Contain("if (!bJsonObjectConverted)")
            .And.Contain("return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.conversion\"));")
            .And.Contain("Out.SuccessBody = MoveTemp(DecodedBody);");
        files[prefix + ".h"].Should().Contain("return State.WorldContext.Get();")
            .And.NotContain("checkf(")
            .And.Contain("meta = (BlueprintInternalUseOnly = \"true\", DisplayName = ")
            .And.Contain(", WorldContext = \"WorldContextObject\"))");
    }

    /// <summary>Checks that enabling telemetry changes only one literal-only builder call per operation.</summary>
    /// <returns>A task that compares the default, disabled and enabled Unreal output.</returns>
    [Test]
    public async Task HttpTelemetry_LabelsEveryBuilderWithoutCapturingRequestValues()
    {
        var fixture = BuildDocument();
        var read = fixture.Clients.Single().Operations.Single();
        var input = new IrParameter
        {
            Name = "Filter",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
            IsRequired = true,
        };
        var write = new IrOperation(read)
        {
            OriginalMethodName = "UpdateOrder",
            MethodName = "GameUpdateOrderAsync",
            HttpMethod = "PUT",
            Path = "/v2/.well-known/orders/{orderId}.json/",
            QueryParameters = [input],
            HeaderParameters = [new IrParameter(input) { Name = "Session", OriginalName = "X-Session" }],
            RequestBody = new IrRequestBody { Type = new IrModelReference { ModelName = "BuildingModel" }, IsRequired = true },
        };
        var document = new IrDocument(fixture)
        {
            Clients = [new IrClient { Name = "Store", Operations = [read, write] }],
        };

        var defaults = await RenderViaPipeline(document, null);
        var off = await RenderViaPipeline(document, new CppGenerationOptions { EmitHttpTelemetry = false });
        var on = await RenderViaPipeline(document, new CppGenerationOptions { EmitHttpTelemetry = true });
        off.Should().BeEquivalentTo(defaults);
        off.Values.Should().OnlyContain(file => !file.Contains("SetTraceOperation", StringComparison.Ordinal));
        on["Private/Endpoints/UpdateOrder.cpp"].Should().Contain("RequestBuilder.SetHeader(")
            .And.Contain("RequestBuilder.AddQueryParam(").And.Contain("RequestBuilder.SetJsonBodyFromStruct<");
        foreach (var operation in document.Clients.Single().Operations)
        {
            var file = $"Private/Endpoints/{operation.OriginalMethodName}.cpp";
            var line = on[file].Split('\n').Single(text => text.Contains("SetTraceOperation", StringComparison.Ordinal));
            line.Trim().Should().Be($"RequestBuilder.SetTraceOperation(TEXT(\"{operation.OriginalMethodName}\"), TEXT(\"{operation.Path}\"));");
            on[file] = on[file].Replace(line + "\n", string.Empty, StringComparison.Ordinal);
        }
        on.Should().BeEquivalentTo(defaults);
    }

    /// <summary>Checks exact label size limits and keeps these restrictions local to the enabled feature.</summary>
    [Test]
    public void HttpTelemetry_AdmitsBoundaryLengthsOnlyWhenSafe()
    {
        var fixture = BuildDocument();
        var client = fixture.Clients.Single();
        var operation = new IrOperation(client.Operations.Single())
        {
            OriginalMethodName = new string('A', 128),
            Path = "/" + new string('a', 255),
            PathParameters = [],
        };
        var context = new IrDocumentContext(fixture);
        var on = new CppAstBuilder(new CppGenerationOptions { EmitHttpTelemetry = true }, context);
        var off = new CppAstBuilder(new CppGenerationOptions(), context);
        on.BuildEndpointFiles(client, operation);
        foreach (var oversized in new[]
        {
            new IrOperation(operation) { OriginalMethodName = operation.OriginalMethodName + "A" },
            new IrOperation(operation) { Path = operation.Path + "a" },
        })
        {
            off.BuildEndpointFiles(client, oversized);
            Action build = () => on.BuildEndpointFiles(client, oversized);
            build.Should().Throw<InvalidOperationException>().WithMessage("*emitHttpTelemetry*");
        }
    }

    /// <summary>Rejects unsafe labels without copying the offending value into the diagnostic.</summary>
    /// <param name="name">The pre-affix operation name.</param>
    /// <param name="path">The contract route to validate before source generation.</param>
    [TestCase("ReadOrder", "/orders/1234")]
    [TestCase("ReadOrder", "/orders/22222222-aaaa-4444-bbbb-ffffffffffff")]
    [TestCase("ReadOrder", "/orders/22222222aaaa4444bbbbffffffffffff")]
    [TestCase("ReadOrder", "/orders/{orderId}?filter=private")]
    [TestCase("ReadOrder", "/orders/#private")]
    [TestCase("ReadOrder", "https://example.test/orders")]
    [TestCase("ReadOrder", "//example.test/orders")]
    [TestCase("ReadOrder", "/orders/../private")]
    [TestCase("ReadOrder", "/orders/{bad{id}}")]
    [TestCase("ReadOrder", "/orders/{}")]
    [TestCase("ReadOrder", "/orders/%31%32")]
    [TestCase("ReadOrder", "/orders/\n")]
    [TestCase("Read\nOrder", "/orders/{orderId}")]
    public void HttpTelemetry_RejectsUnsafeMetadata(string name, string path)
    {
        var fixture = BuildDocument();
        var client = fixture.Clients.Single();
        var operation = new IrOperation(client.Operations.Single()) { OriginalMethodName = name, Path = path };
        var options = new CppGenerationOptions { EmitHttpTelemetry = true };
        var builder = new CppAstBuilder(options, new IrDocumentContext(fixture));
        Action build = () => builder.BuildEndpointFiles(client, operation);
        build.Should().Throw<InvalidOperationException>().Which.Message.Should()
            .Contain("emitHttpTelemetry").And.NotContain(name).And.NotContain(path);
    }

    [Test]
    public async Task Pipeline_WithoutOptions_MatchesFacadeByteForByte()
        => await AssertPipelineMatchesFacade(null);

    [Test]
    public async Task Pipeline_WithUeOptions_MatchesFacadeByteForByte()
        => await AssertPipelineMatchesFacade(new CppGenerationOptions { Runtime = CppRuntimeProfile.Ue });

    private static async Task AssertPipelineMatchesFacade(object? pluginOptions)
    {
        var document = BuildDocument();
        var baseline = RenderViaFacade(document);
        var pipeline = await RenderViaPipeline(document, pluginOptions);

        pipeline.Keys.Should().BeEquivalentTo(baseline.Keys, "набор файлов должен совпадать с фасадом");
        foreach (var (path, expected) in baseline)
            pipeline[path].Should().Be(expected, $"содержимое {path} должно совпадать побайтово");

        // Контракт раскладки: модели, enum и 4 файла на операцию.
        baseline.Keys.Should().Contain(new[]
        {
            "Public/Models/BuildingModel.h",
            "Public/Enums/OrderStatus.h",
            "Public/Endpoints/GetOrderById/GetOrderByIdParams.h",
            "Public/Endpoints/GetOrderById/GetOrderByIdResult.h",
            "Public/Endpoints/GetOrderById/GetOrderById.h",
            "Private/Endpoints/GetOrderById.cpp",
        });
    }

    [Test]
    public async Task StdProfile_SuppressesAllUeSteps()
    {
        var document = BuildDocument();
        var pipeline = await RenderViaPipeline(
            document, new CppGenerationOptions { Runtime = CppRuntimeProfile.Std });

        // UE-шаги отключены (Public//Private — раскладка UE-профиля);
        // std-шаги (Models/Enums/Runtime/Clients) работают начиная с W5.
        pipeline.Keys.Should().NotContain(path => path.StartsWith("Public/") || path.StartsWith("Private/"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GenerateModels_Toggle_SkipsOrEmitsModelFile(bool generateModels)
    {
        var document = BuildDocument();
        var services = new ServiceCollection()
            .AddSingleton<ICppAstRenderer, CppAstRenderer>()
            .BuildServiceProvider();
        var pipeline = new CppGeneratorPlugin().CreatePipeline(services);
        var context = new GenerationContext
        {
            IrDocument = document,
            Configuration = new GenerationConfiguration { GenerateModels = generateModels },
        };
        await pipeline.ExecuteAsync(context);

        var hasModel = context.GeneratedFiles.Any(f => f.RelativePath == "Public/Models/BuildingModel.h");
        hasModel.Should().Be(generateModels);
    }
}
