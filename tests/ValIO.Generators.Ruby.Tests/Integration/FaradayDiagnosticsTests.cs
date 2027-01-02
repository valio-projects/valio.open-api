using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.Ruby.Options;
using ValIO.Generators.Ruby.Tests.TestHelpers;

namespace ValIO.Generators.Ruby.Tests.Integration;

/// <summary>Verifies generator option wiring and native Faraday diagnostics.</summary>
[TestFixture]
public sealed class FaradayDiagnosticsTests
{
    /// <summary>Describes a JSON write with required values that must never appear in diagnostics.</summary>
    private const string Contract = """
        {
          "openapi": "3.0.3",
          "info": { "title": "Diagnostics", "version": "1" },
          "components": { "schemas": {
            "State": { "type": "integer", "enum": [0, 1, 7] },
            "Label": { "type": "string", "enum": ["ready", "paused"] },
            "Count": { "type": "integer", "nullable": true },
            "Counts": { "type": "array", "items": { "$ref": "#/components/schemas/Count" } },
            "Keys": { "type": "array", "items": { "type": "string" } },
            "Flag": { "type": "boolean" },
            "Summary": { "type": "object", "properties": {
              "items": { "$ref": "#/components/schemas/Counts" },
              "active": { "$ref": "#/components/schemas/Flag" },
              "display-name": { "type": "string" },
              "itemCount": { "$ref": "#/components/schemas/Count" },
              "extra.text": { "type": "string" }
            } }
          } },
          "paths": {
            "/styled/{owner-name}/{item-keys}/{labels}/{ids}/{tag}/{groups}": { "get": {
              "operationId": "styled_keys", "tags": ["Items"],
              "parameters": [
                { "name": "owner-name", "in": "path", "required": true, "style": "matrix", "explode": false, "schema": { "type": "string" } },
                { "name": "item-keys", "in": "path", "required": true, "style": "matrix", "explode": true, "schema": { "type": "array", "items": { "type": "string" } } },
                { "name": "labels", "in": "path", "required": true, "style": "label", "explode": true, "schema": { "type": "array", "items": { "type": "string" } } },
                { "name": "ids", "in": "path", "required": true, "style": "matrix", "explode": false, "schema": { "type": "array", "items": { "type": "string" } } },
                { "name": "tag", "in": "path", "required": true, "style": "label", "explode": false, "schema": { "type": "string" } },
                { "name": "groups", "in": "path", "required": true, "style": "label", "explode": false, "schema": { "type": "array", "items": { "type": "string" } } },
                { "name": "response", "in": "query", "schema": { "type": "string" } },
                { "name": "req", "in": "query", "schema": { "type": "string" } }
              ],
              "responses": { "204": { "description": "Acknowledged" } }
            } },
            "/result": {
              "head": {
                "operationId": "head_result", "tags": ["Items"],
                "responses": { "200": { "description": "response metadata" } }
              },
              "get": {
                "operationId": "get_result", "tags": ["Items"],
                "responses": {
                  "200": { "description": "response", "content": { "application/json": { "schema": { "type": "integer" } } } },
                  "202": { "description": "accepted" },
                  "204": { "description": "no content" },
                  "205": { "description": "reset content" }
                }
              }
            },
            "/keys/{item-keys}/{states}": { "get": {
              "operationId": "by_keys", "tags": ["Items"],
              "parameters": [
                { "name": "item-keys", "in": "path", "required": true, "style": "simple", "schema": { "$ref": "#/components/schemas/Keys" } },
                { "name": "states", "in": "path", "required": true, "schema": { "type": "array", "items": { "$ref": "#/components/schemas/State" } } }
              ],
              "responses": { "204": { "description": "acknowledged" } }
            } },
            "/wire/{item-id}": { "post": {
              "operationId": "send_wire", "tags": ["Items"],
              "parameters": [
                { "name": "item-id", "in": "path", "required": true, "schema": { "type": "string" } },
                { "name": "filter.by", "in": "query", "required": true, "schema": { "type": "string" } },
                { "name": "class", "in": "query", "schema": { "type": "string" } },
                { "name": "X-Mode", "in": "header", "required": true, "schema": { "$ref": "#/components/schemas/State" } },
                { "name": "X-Request-Id", "in": "header", "schema": { "type": "string" } }
              ],
              "requestBody": { "required": true, "content": {
                "application/json": { "schema": { "$ref": "#/components/schemas/Summary" } }
              } }, "responses": { "200": { "description": "OK" } }
            } },
            "/state": { "post": {
              "operationId": "set_state", "tags": ["Items"],
              "requestBody": { "required": true, "content": {
                "application/vnd.valio+json; charset=UTF-8": { "schema": { "$ref": "#/components/schemas/State" } }
              } }, "responses": { "200": { "description": "OK" } }
            } },
            "/flag": { "post": {
              "operationId": "set_flag", "tags": ["Items"],
              "requestBody": { "required": false, "content": {
                "application/json": { "schema": { "$ref": "#/components/schemas/Flag" } }
              } }, "responses": { "200": { "description": "OK" } }
            } },
            "/label": { "post": {
              "operationId": "set_label", "tags": ["Items"],
              "requestBody": { "required": true, "content": {
                "text/plain; charset=utf-8": { "schema": { "$ref": "#/components/schemas/Label" } }
              } }, "responses": { "200": { "description": "OK" } }
            } },
            "/count": { "post": {
              "operationId": "set_count", "tags": ["Items"],
              "requestBody": { "required": true, "content": {
                "application/json": { "schema": { "$ref": "#/components/schemas/Count" } }
              } }, "responses": { "200": { "description": "OK" } }
            } },
            "/maybe-count": { "post": {
              "operationId": "maybe_count", "tags": ["Items"],
              "requestBody": { "required": false, "content": {
                "application/json": { "schema": { "$ref": "#/components/schemas/Count" } }
              } }, "responses": { "200": { "description": "OK" } }
            } },
            "/raw": { "post": {
              "operationId": "set_raw", "tags": ["Items"],
              "requestBody": { "required": true, "content": {
                "application/octet-stream": { "schema": { "type": "string", "format": "binary" } }
              } }, "responses": { "200": { "description": "OK" } }
            } },
            "/items/{item-id}": {
              "post": {
                "operationId": "update_item",
                "tags": ["Items"],
                "parameters": [
                  { "name": "item-id", "in": "path", "required": true, "schema": { "type": "string" } },
                  { "name": "view", "in": "query", "required": true, "schema": { "type": "string" } }
                ],
                "requestBody": {
                  "required": true,
                  "content": { "application/json": { "schema": {
                    "type": "object", "properties": { "confidential": { "type": "string" } }
                  } } }
                },
                "responses": { "200": { "description": "Updated" } }
              }
            }
          }
        }
        """;

    /// <summary>Checks that the option accepts only JSON booleans and advertises the disabled default.</summary>
    [Test]
    public void ParsesBooleanOption()
    {
        var descriptor = new RubyOptionsDescriptor();
        descriptor.ParseOptions([], out var errors).Should().BeOfType<RubyGenerationOptions>()
            .Which.TransportDiagnostics.Should().BeFalse();
        errors.Should().BeEmpty();

        descriptor.ParseOptions(new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement(true) }, out errors)
            .Should().BeOfType<RubyGenerationOptions>().Which.TransportDiagnostics.Should().BeTrue();
        errors.Should().BeEmpty();

        descriptor.ParseOptions(new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement("true") }, out errors);
        errors.Should().ContainSingle().Which.Should().Contain("must be a boolean");
        var option = descriptor.GetOptionDescriptions().Should().ContainSingle(item => item.Name == "transportDiagnostics").Which;
        option.Kind.Should().Be(OptionKind.Bool);
        option.DefaultValue.Should().Be("false");
    }

    /// <summary>Verifies that only opted-in clients depend on the shared diagnostics runtime.</summary>
    /// <returns>The asynchronous pipeline execution.</returns>
    [Test]
    public async Task OptInWiresTheExistingFaradayCall()
    {
        var disabled = await Generate(false);
        disabled.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith("valio_faraday_diagnostics.rb"));
        var baseline = disabled.GeneratedFiles.Should().ContainSingle(file => file.RelativePath.EndsWith("items_service.rb")).Which.Content;
        baseline.Should().Contain("def initialize(conn)").And.NotContain("on_valio_diagnostic");

        var enabled = await Generate(true);
        enabled.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "generated/api/valio_faraday_diagnostics.rb");
        var service = enabled.GeneratedFiles.Should().ContainSingle(file => file.RelativePath.EndsWith("items_service.rb")).Which.Content;
        service.Should().Contain("require_relative 'valio_faraday_diagnostics'");
        service.Should().Contain("def initialize(conn, on_valio_diagnostic: nil)");
        service.Should().Contain("::ValioFaradayCallDiagnostics.track('update_item', 'POST', '/items/{item-id}', @valio_diagnostic_observer)");
        service.Should().Contain("response = @conn.post(").And.Contain("req.body = JSON.generate(body)");
        service.Should().Contain("_valio_call.receive(response)").And.Contain("response.body");
    }

    /// <summary>Checks that generated scalar references use their native values in both client modes.</summary>
    /// <param name="diagnostics">Whether the operation includes diagnostic observation.</param>
    /// <returns>A task completed after checking declarations and request body statements.</returns>
    [TestCase(true)]
    [TestCase(false)]
    public async Task NamedValuesPreservePresenceAndMedia(bool diagnostics)
    {
        var generated = await Generate(diagnostics);
        var files = generated.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        files.Keys.Should().NotContain(["generated/models/count.rb", "generated/models/counts.rb", "generated/models/flag.rb"]);
        files["generated/models/summary.rb"].Should().Contain("@return [Array<Integer>]").And.Contain("@return [Boolean]");
        files["generated/api/items_service.rb"].Should().Contain("def set_flag(body = nil)")
            .And.Contain("def maybe_count(body = VALIO_UNSET_BODY)")
            .And.Contain("req.body = JSON.generate(body) unless VALIO_UNSET_BODY.equal?(body)")
            .And.Contain("req.headers['Content-Type'] = 'application/vnd.valio+json; charset=UTF-8'")
            .And.Contain("req.headers['Content-Type'] = 'text/plain; charset=utf-8'")
            .And.Contain("req.headers['Content-Type'] = 'application/octet-stream'");
    }

    /// <summary>Checks path substitutions, keyword arguments, and JSON keys against source wire names.</summary>
    /// <returns>A task completed after checking the generated service and model.</returns>
    [Test]
    public async Task OriginalWireNamesSurviveRubyIdentifierConversion()
    {
        var generated = await Generate(false);
        var files = generated.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        files["generated/api/items_service.rb"].Should()
            .Contain("::URI.encode_www_form_component(item_id.to_s).gsub('+', '%20')")
            .And.Contain("item_keys.map() { |item| ::URI.encode_www_form_component(item.to_s).gsub('+', '%20') }.join(',')")
            .And.Contain("req.params['filter.by'] = filter_by")
            .And.Contain("req.params['class'] = class_ unless class_.nil?")
            .And.Contain("req.headers['X-Mode'] = x_mode.to_s unless x_mode.nil?")
            .And.Contain("req.headers['X-Request-Id'] = x_request_id.to_s unless x_request_id.nil?");
        files["generated/models/summary.rb"].Should().Contain("def to_json(")
            .And.Contain("['display-name']").And.Contain("['itemCount']").And.Contain("['extra.text']");
    }

    /// <summary>Runs a generated consumer using a real Faraday connection and adapter.</summary>
    /// <returns>The native request and failure checks.</returns>
    /// <exception cref="InvalidOperationException">The embedded consumer is missing or Ruby could not start.</exception>
    [Category("NativeIntegration")]
    [Test]
    public async Task NativeFaradayPreservesResultsAndReportsSafeMetadata()
    {
        var ruby = Environment.GetEnvironmentVariable("VALIO_RUBY_EXECUTABLE");
        if (string.IsNullOrWhiteSpace(ruby))
        {
            Assert.Ignore("Set VALIO_RUBY_EXECUTABLE to a Ruby installation with Faraday 2 installed.");
            return;
        }

        var generated = await Generate(true);
        var workspace = Directory.CreateTempSubdirectory("valio-ruby-diagnostics-");
        try
        {
            foreach (var file in generated.GeneratedFiles)
            {
                var path = Path.Combine(workspace.FullName, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, file.Content);
            }

            const string consumer = "faraday_diagnostics_consumer.rb";
            await using var source = typeof(FaradayDiagnosticsTests).Assembly.GetManifestResourceStream("ValIO.Tests.FaradayDiagnosticsConsumer.rb")
                ?? throw new InvalidOperationException("The Ruby diagnostics test consumer resource is missing.");
            await using (var destination = File.Create(Path.Combine(workspace.FullName, consumer)))
                await source.CopyToAsync(destination);

            var start = new ProcessStartInfo(ruby)
            {
                WorkingDirectory = workspace.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add(consumer);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Ruby.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            process.ExitCode.Should().Be(0, $"the native Faraday assertions must pass: {await stdout}\n{await stderr}");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    /// <summary>Uses the OpenAPI fixture to run the same pipeline as a configured Ruby consumer.</summary>
    /// <param name="diagnostics">Whether to generate the diagnostic checkpoints and runtime.</param>
    /// <returns>The files emitted by the pipeline.</returns>
    private static async Task<GenerationContext> Generate(bool diagnostics)
    {
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var document = await OpenApiDocument.LoadAsync(input, "json");
        document.Document.Should().NotBeNull();
        using var harness = new RubyPipelineTestHarness();
        return await harness.RunAsync(document.Document!, new RubyGenerationOptions { TransportDiagnostics = diagnostics });
    }
}
