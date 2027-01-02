using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.Python.Options;
using ValIO.Generators.Python.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Python.Tests.Integration;

/// <summary>Checks opt-in HTTPX diagnostics in the generated Python package.</summary>
[TestFixture]
public sealed class TransportDiagnosticsTests
{
    /// <summary>Requires an explicit JSON Boolean before emitting diagnostic infrastructure.</summary>
    [Test]
    public void Descriptor_ExposesStrictBooleanWithDisabledDefault()
    {
        var descriptor = new PythonOptionsDescriptor();
        var description = descriptor.GetOptionDescriptions().Single(option => option.Name == "transportDiagnostics");
        description.Kind.Should().Be(OptionKind.Bool);
        description.DefaultValue.Should().Be("false");
        description.IsRequired.Should().BeFalse();
        var raw = new Dictionary<string, JsonElement>();
        var defaults = descriptor.ParseOptions(raw, out var errors);
        errors.Should().BeEmpty();
        defaults.Should().BeOfType<PythonGenerationOptions>().Subject.TransportDiagnostics.Should().BeFalse();

        raw[description.Name] = JsonSerializer.SerializeToElement(true);
        var enabled = descriptor.ParseOptions(raw, out errors);
        errors.Should().BeEmpty();
        enabled.Should().BeOfType<PythonGenerationOptions>().Subject.TransportDiagnostics.Should().BeTrue();

        raw[description.Name] = JsonSerializer.SerializeToElement("true");
        var invalid = descriptor.ParseOptions(raw, out errors);
        errors.Should().ContainSingle().Which.Should().Contain("transportDiagnostics");
        invalid.Should().BeOfType<PythonGenerationOptions>().Subject.TransportDiagnostics.Should().BeFalse();
    }

    /// <summary>Exercises the native call path and the optional per-call observer in each client mode.</summary>
    /// <param name="mode">The HTTPX client mode under test.</param>
    /// <returns>A task completed after checking both generator outputs.</returns>
    [TestCase("async")]
    [TestCase("sync")]
    public async Task Generation_EmitsRuntimeAndInstrumentedOperationsOnlyWhenEnabled(string mode)
    {
        var document = await OpenApiFixture.LoadAsync("Python/runtime-3.1.2.json");
        using var harness = new PythonPipelineTestHarness();
        var plain = await harness.RunAsync(document, new PythonGenerationOptions { HttpxMode = mode });
        plain.GeneratedFiles.Should().NotContain(file => file.RelativePath == "api/transport_diagnostics.py");
        var original = plain.GeneratedFiles.Single(file => file.Content.Contains("def get_record(", StringComparison.Ordinal));
        original.Content.Should().Contain("self._client.get(").And.NotContain("on_valio_diagnostic").And.NotContain("_valio_call");

        var enabled = await harness.RunAsync(document, new PythonGenerationOptions { HttpxMode = mode, TransportDiagnostics = true });
        enabled.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "api/transport_diagnostics.py");
        var client = enabled.GeneratedFiles.Single(file => file.RelativePath == original.RelativePath).Content;
        client.Should().Contain("from . import transport_diagnostics as _valio_diagnostics")
            .And.Contain("on_valio_diagnostic: _valio_diagnostics.ValioObserver | None = None")
            .And.Contain("ValioCall(\"getRecord\", \"GET\", \"/records/{record-id}\", self._on_valio_diagnostic)")
            .And.Contain("except BaseException as _valio_error:")
            .And.Contain("_valio_call.failure(_valio_error)")
            .And.NotContain("self._client.build_request(")
            .And.NotContain("self._client.send(");
        string[] statements =
        [
            "def get_record(", "if record_id is None:", "_valio_call.serializing()", "_valio_path = ",
            "_valio_call.sending(self._client, headers)",
            mode == "async" ? "response = await self._client.get(_valio_path" : "response = self._client.get(_valio_path",
            "_valio_call.received(response)", "response.raise_for_status()", "_valio_call.parsing()", "payload = response.json()",
            "_valio_call.validating(payload)", "Envelope.model_validate(payload)"
        ];
        var index = -1;
        foreach (var statement in statements)
        {
            index = client.IndexOf(statement, index + 1, StringComparison.Ordinal);
            index.Should().BeGreaterThanOrEqualTo(0, $"expected the next HTTPX statement '{statement}'");
        }
    }
}
