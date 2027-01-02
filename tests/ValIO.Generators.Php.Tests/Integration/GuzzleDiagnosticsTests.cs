using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.Php.Ast.Renderers;
using ValIO.Generators.Php.Options;
using ValIO.Generators.Php.Steps;
using ValIO.Generators.Php.Tests.TestHelpers;

namespace ValIO.Generators.Php.Tests.Integration;

/// <summary>Exercises opt-in diagnostics on generated PHP Guzzle operations.</summary>
[TestFixture]
public sealed class GuzzleDiagnosticsTests
{
    /// <summary>Checks that configuration uses the same boolean option for descriptors and generation.</summary>
    [Test]
    public void OptionDefaultsOffAndRequiresABoolean()
    {
        var descriptor = new PhpOptionsDescriptor();
        var option = descriptor.GetOptionDescriptions().Single(item => item.Name == "transportDiagnostics");
        option.DefaultValue.Should().Be("false");
        option.Kind.Should().Be(OptionKind.Bool);
        descriptor.ParseOptions([], out var omittedErrors).Should().BeOfType<PhpGenerationOptions>()
            .Which.TransportDiagnostics.Should().BeFalse();
        omittedErrors.Should().BeEmpty();

        using var enabled = JsonDocument.Parse("true");
        descriptor.ParseOptions(new() { ["transportDiagnostics"] = enabled.RootElement }, out var enabledErrors)
            .Should().BeOfType<PhpGenerationOptions>().Which.TransportDiagnostics.Should().BeTrue();
        enabledErrors.Should().BeEmpty();

        using var invalid = JsonDocument.Parse("\"true\"");
        descriptor.ParseOptions(new() { ["transportDiagnostics"] = invalid.RootElement }, out var invalidErrors)
            .Should().BeOfType<PhpGenerationOptions>().Which.TransportDiagnostics.Should().BeFalse();
        invalidErrors.Should().ContainSingle().Which.Should().Contain("transportDiagnostics");
    }

    /// <summary>Checks disabled output and the wiring of real Guzzle calls, static metadata, and native errors.</summary>
    /// <returns>A task that completes after both generation runs.</returns>
    [Test]
    public async Task OptInInstrumentsTheRealGuzzleRequest()
    {
        var disabled = await GenerateAsync(false);
        disabled.Select(file => file.RelativePath).Should().Equal("Api/ItemsApi.php", "Api/OtherApi.php");
        disabled[0].Content.Should().Contain("return $this->client->request('GET', sprintf('/items/%s?debug=hidden-query', $valioCall));")
            .And.NotContain("onValioDiagnostic");

        var enabled = await GenerateAsync(true);
        var runtime = enabled.Single(file => file.RelativePath == "Runtime/GuzzleCallDiagnostics.php");
        runtime.Content.Should().Contain(@"namespace Fixtures\Demo\Runtime;").And.NotContain("__VALIO_RUNTIME_NAMESPACE__");
        var client = enabled.Single(file => file.RelativePath == "Api/ItemsApi.php").Content;
        client.Should().Contain(@"private readonly ?\Closure $onValioDiagnostic = null")
            .And.Contain(@"$valioCall_ = new \Fixtures\Demo\Runtime\GuzzleCallDiagnostics($this->onValioDiagnostic, 'findItem.original', 'GET', '/items/{id}');")
            .And.Contain("if ($valioCall < 1)")
            .And.Contain("$valioCall_->serializing();")
            .And.Contain("$valioUri = sprintf('/items/%s?debug=hidden-query', $valioCall);")
            .And.Contain("$this->client->request('GET', $valioUri, $valioCall_->options($this->client));")
            .And.Contain("$valioCall_->receive($valioResponse);")
            .And.Contain("throw $valioCause;");
    }

    /// <summary>Invokes a generated client using real PHP and Guzzle with an in-process handler.</summary>
    /// <returns>A task that completes after the PHP assertions finish.</returns>
    [Test]
    public async Task NativeGuzzlePreservesResponsesAndExceptions() =>
        await PhpNativeRuntime.RunAsync("GuzzleDiagnosticsRuntime.php", await GenerateAsync(true));

    /// <summary>Generates two operation groups, with a path parameter that collides with a preferred local name.</summary>
    /// <param name="enabled">Whether to emit Guzzle diagnostics.</param>
    /// <returns>The PHP artifacts emitted by the Guzzle step.</returns>
    private static async Task<IReadOnlyList<GeneratedFile>> GenerateAsync(bool enabled)
    {
        var operation = new IrOperation
        {
            MethodName = "Find",
            OriginalMethodName = "findItem.original",
            HttpMethod = "get",
            Path = "/items/{id}?debug=hidden-query",
            PathParameters = [
                new IrParameter
                {
                    Name = "valioCall",
                    OriginalName = "id",
                    Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer },
                    IsRequired = true,
                    Constraints = new IrPropertyConstraints { Min = 1 }
                }
            ],
            HeaderParameters = [],
            QueryParameters = [],
            Responses = []
        };
        var context = new GenerationContext
        {
            Configuration = new GenerationConfiguration { LanguageId = "php" },
            PluginOptions = new PhpGenerationOptions { Namespace = @"Fixtures\Demo", TransportDiagnostics = enabled },
            IrDocument = new IrDocument
            {
                Metadata = new IrDocumentMetadata(),
                Models = [],
                Enums = [],
                Clients = [
                    new IrClient { Name = "Items", Operations = [operation] },
                    new IrClient { Name = "Other", Operations = [operation] }
                ],
                TypeDependencies = new IrTypeDependencyGraph
                {
                    Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                    TopologicalOrder = []
                }
            }
        };
        var step = new GuzzleClientStep(new NamingConverter(), new PhpAstRenderer(), new PhpIrTypeMapper());
        await step.ExecuteAsync(context);
        return context.GeneratedFiles;
    }
}
