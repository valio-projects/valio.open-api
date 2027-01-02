using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.Php.Options;
using ValIO.Generators.Php.Tests.TestHelpers;

namespace ValIO.Generators.Php.Tests.Integration;

/// <summary>Checks named value schemas and content negotiation on generated PHP Guzzle methods.</summary>
[TestFixture]
public sealed class GuzzleWireContractTests
{
    /// <summary>Verifies case names, qualified enum references, alias expansion and legal presence syntax.</summary>
    /// <returns>A task that completes after the pipeline assertions.</returns>
    [Test]
    public async Task NamedValuesPreservePhpSignatures()
    {
        var files = await GenerateAsync(false);
        files.Select(file => file.RelativePath).Should().NotContain([
            "Models/Enabled.php", "Models/Threshold.php", "Models/Thresholds.php"
        ]);
        var model = files.Single(file => file.RelativePath == "Models/Settings.php").Content;
        model.Should().Contain("public readonly Selection $selection,")
            .And.Contain("public readonly array $thresholds,")
            .And.Contain("public readonly mixed $anything = null,")
            .And.Contain("@param array<float> $thresholds")
            .And.Contain(@"implements \JsonSerializable")
            .And.Contain("$fields['trace-label'] = $this->trace_label")
            .And.NotContain("?mixed");
        var mode = files.Single(file => file.RelativePath == "Models/Mode.php").Content;
        mode.Should().Contain("case Value0 = 0;")
            .And.Contain("case Value2147483648 = 2147483648;")
            .And.Contain(@"= \PHP_INT_MIN;");
        var client = files.Single(file => file.RelativePath == "Api/WireApi.php").Content;
        client.Should().Contain(@"sendText(\Fixtures\Wire\Models\Selection $selection_name, bool $body, ?float $filter_threshold = null, ?\Fixtures\Wire\Models\Mode $X_Mode = null)")
            .And.Contain("$filter_threshold < 0.25")
            .And.Contain("byKeys(array $item_keys, array $choices)")
            .And.Contain(@"\implode(',', $valioPathItems)")
            .And.Contain("sendOptionalJson(?float $body = null)")
            .And.Contain(@"sendBinary(?\SplFileInfo $body = null)");
    }

    /// <summary>Executes the same generated wire contract with diagnostics enabled and disabled.</summary>
    /// <param name="diagnostics">Whether observation is enabled in the generated client.</param>
    /// <returns>A task that completes after the native PHP consumer checks.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task NativeGuzzleSendsDeclaredWireContent(bool diagnostics) =>
        await PhpNativeRuntime.RunAsync("GuzzleWireContractRuntime.php", await GenerateAsync(diagnostics));

    /// <summary>Generates the Guzzle client and PHP DTOs from the shared OpenAPI fixture.</summary>
    /// <param name="diagnostics">Whether the generated client accepts a diagnostic observer.</param>
    /// <returns>The PHP artifacts emitted by the complete generator pipeline.</returns>
    private static async Task<IReadOnlyList<GeneratedFile>> GenerateAsync(bool diagnostics)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Integration", "GuzzleWireContract.json");
        await using var input = File.OpenRead(fixture);
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        parsed.Document.Should().NotBeNull();
        using var harness = new PhpPipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new PhpGenerationOptions
        {
            Namespace = @"Fixtures\Wire",
            TransportDiagnostics = diagnostics
        });
        return context.GeneratedFiles;
    }
}
