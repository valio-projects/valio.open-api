using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Options;
using ValIO.Generators.GDScript.Steps;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Checks status selection and type hints on operation-specific Godot response snapshots.</summary>
[TestFixture]
public sealed class ResponseContractTests
{
    /// <summary>A model used by multiple declarations in the same response.</summary>
    private static readonly IrModelReference Problem = new() { ModelName = "Problem" };

    /// <summary>A scalar with false as a meaningful payload distinct from an absent value.</summary>
    private static readonly IrPrimitiveType Flag = new() { PrimitiveKind = IrPrimitiveKind.Boolean };

    /// <summary>Checks that fallback cases cannot overwrite explicit codes or match local failures.</summary>
    /// <returns>A task completing after the response script has been inspected.</returns>
    [Test]
    public async Task ExactAndEmptyStatusesHavePriorityOverRangesAndDefault()
    {
        var script = await Render(
            new() { StatusCode = "default", Type = Problem },
            new() { StatusCode = "4XX", Type = Problem },
            new() { StatusCode = "404" },
            new() { StatusCode = "409", Type = Problem },
            new() { StatusCode = "3XX", Type = Problem },
            new() { StatusCode = "1XX", Type = Problem },
            new() { StatusCode = "204" });
        script.Should().Contain("enum Status").And.Contain("UNDECLARED = 0")
            .And.Contain("var status_case: Status = Status.UNDECLARED")
            .And.Contain("HTTP_404 = 404").And.Contain("HTTP_409 = 409").And.Contain("HTTP_4XX = -4")
            .And.Contain("HTTP_3XX = -3").And.Contain("HTTP_1XX = -1").And.Contain("DEFAULT = -6")
            .And.Contain("if code < 100:").And.Contain("if code > 599:")
            .And.Contain("func as_http_409() -> ModelProblem")
            .And.Contain("func as_http_4xx() -> ModelProblem")
            .And.Contain("func as_http_3xx() -> ModelProblem")
            .And.Contain("func as_http_default() -> ModelProblem")
            .And.NotContain("func as_http_404(")
            .And.Contain("var error_data: ModelProblem")
            .And.Contain("has_error_data = source.has_error_data")
            .And.Contain("error_data = source.error_data")
            .And.NotContain("from_dict(").And.NotContain("validation.add(");
        script.IndexOf("return Status.HTTP_404", StringComparison.Ordinal).Should()
            .BeLessThan(script.IndexOf("return Status.HTTP_4XX", StringComparison.Ordinal));
        script.IndexOf("return Status.HTTP_4XX", StringComparison.Ordinal).Should()
            .BeLessThan(script.IndexOf("return Status.DEFAULT", StringComparison.Ordinal));
    }

    /// <summary>Verifies typed fallbacks for non-nullable Godot values in a heterogeneous contract.</summary>
    /// <returns>A task completing after checking the generated reader signatures.</returns>
    [Test]
    public async Task MixedErrorReadersExposeTypedFallbacksWithoutParsing()
    {
        var script = await Render(
            new() { StatusCode = "200", Type = Flag },
            new() { StatusCode = "201", Type = Problem },
            new() { StatusCode = "302", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } },
            new() { StatusCode = "400", Type = new IrArrayType { ElementType = Problem } },
            new() { StatusCode = "401", Type = new IrNullableType { InnerType = Flag } },
            new() { StatusCode = "403", Type = new IrDictionaryType
            {
                KeyType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
                ValueType = Problem
            } },
            new() { StatusCode = "5XX", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer } });
        script.Should().Contain("var data: Variant").And.Contain("var error_data: Variant")
            .And.Contain("func as_http_200(fallback: bool = false) -> bool")
            .And.Contain("func as_http_201() -> ModelProblem")
            .And.Contain("func as_http_302(fallback: String = \"\") -> String")
            .And.Contain("func as_http_400(fallback: Array[ModelProblem] = []) -> Array[ModelProblem]")
            .And.Contain("func as_http_401(fallback: bool = false) -> bool")
            .And.Contain("func as_http_403(fallback: Dictionary[String, ModelProblem] = {}) -> Dictionary[String, ModelProblem]")
            .And.Contain("func as_http_5xx(fallback: int = 0) -> int")
            .And.Contain("if error_data == null:").And.NotContain("from_dict(");
    }

    /// <summary>Preserves JSON null separately from false when every error shares the same nullable schema.</summary>
    /// <returns>A task completing after checking the aggregate field and status-specific reader.</returns>
    [Test]
    public async Task NullableScalarUsesPresenceAndTypedAccessor()
    {
        var script = await Render(new IrResponse { StatusCode = "4XX", Type = new IrNullableType { InnerType = Flag } });
        script.Should().Contain("var has_error_data: bool = false")
            .And.Contain("var error_data: Variant")
            .And.Contain("func as_http_4xx(fallback: bool = false) -> bool")
            .And.Contain("if error_data == null:").And.Contain("return fallback");
    }

    /// <summary>Checks type unification for collection payloads when empty responses share an operation.</summary>
    /// <returns>A task completing once the output script has been checked.</returns>
    [Test]
    public async Task CommonCollectionTypeSurvivesEmptyStatusDeclarations()
    {
        var body = new IrArrayType { ElementType = Problem };
        var script = await Render(
            new() { StatusCode = "302" },
            new() { StatusCode = "422", Type = body },
            new() { StatusCode = "5XX", Type = body });
        script.Should().Contain("var error_data: Array[ModelProblem]")
            .And.Contain("const ModelProblem = preload(", Exactly.Once())
            .And.NotContain("func as_http_302(").And.NotContain("from_dict(");
    }

    /// <summary>Renders a minimal operation containing the declarations selected by the test.</summary>
    /// <param name="responses">The exact, wildcard or default declarations to exercise.</param>
    /// <returns>The generated response wrapper.</returns>
    private static async Task<string> Render(params IrResponse[] responses)
    {
        var context = new GenerationContext
        {
            Configuration = new(),
            PluginOptions = new GDScriptGenerationOptions(),
            IrDocument = new()
            {
                Metadata = new(),
                Models = [new() { Name = "Problem", Properties = [
                    new() { Name = "retry", OriginalName = "retry", Type = Flag, IsRequired = true }
                ] }],
                Enums = [],
                Clients = [new() { Name = "Example", Operations = [new()
                {
                    MethodName = "read",
                    HttpMethod = "GET",
                    Path = "/read",
                    PathParameters = [],
                    QueryParameters = [],
                    HeaderParameters = [],
                    Responses = responses
                }] }],
                TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
            }
        };
        var step = new GodotClientStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        await step.ExecuteAsync(context);
        return context.GeneratedFiles.Single(file => file.RelativePath == "operations/read/response.gd").Content;
    }
}
