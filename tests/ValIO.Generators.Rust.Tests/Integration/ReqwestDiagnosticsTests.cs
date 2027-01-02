using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.Rust.Ast.Builders;
using ValIO.Generators.Rust.Ast.Renderers;
using ValIO.Generators.Rust.Options;
using ValIO.Generators.Rust.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Rust.Tests.Integration;

/// <summary>Checks that Reqwest diagnostics are opt-in and instrument the generated operation's native stages.</summary>
[TestFixture]
public sealed class ReqwestDiagnosticsTests
{
    /// <summary>Verifies that the option accepts only explicit JSON booleans.</summary>
    /// <param name="literal">The configuration value to parse.</param>
    /// <param name="enabled">The resulting option value.</param>
    /// <param name="invalid">Whether the configuration should be rejected.</param>
    [TestCase("true", true, false)]
    [TestCase("false", false, false)]
    [TestCase("\"true\"", false, true)]
    [TestCase("null", false, true)]
    public void ConfigurationRequiresBoolean(string literal, bool enabled, bool invalid)
    {
        using var json = JsonDocument.Parse(literal);
        var descriptor = new RustOptionsDescriptor();
        var options = (RustGenerationOptions)descriptor.ParseOptions(new() { ["transportDiagnostics"] = json.RootElement }, out var errors)!;

        options.TransportDiagnostics.Should().Be(enabled);
        errors.Should().HaveCount(invalid ? 1 : 0);
        descriptor.GetOptionDescriptions().Should().Contain(option =>
            option.Name == "transportDiagnostics" && option.DefaultValue == "false" && option.Kind == OptionKind.Bool);
    }

    /// <summary>Verifies that diagnostic entry points preserve the generated client and share one runtime.</summary>
    /// <returns>A task completed after checking all generated files.</returns>
    [Test]
    public async Task OptInAddsRuntimeAndKeepsExistingOperations()
    {
        using var harness = new RustPipelineTestHarness();
        var spec = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var defaults = await harness.RunAsync(spec);
        var disabled = await harness.RunAsync(spec, new RustGenerationOptions { TransportDiagnostics = false });
        var enabled = await harness.RunAsync(spec, new RustGenerationOptions { TransportDiagnostics = true });

        disabled.GeneratedFiles.Select(file => (file.RelativePath, file.Content))
            .Should().Equal(defaults.GeneratedFiles.Select(file => (file.RelativePath, file.Content)));
        defaults.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith("valio_transport_diagnostics.rs", StringComparison.Ordinal));
        enabled.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "generated/src/valio_transport_diagnostics.rs");

        foreach (var original in defaults.GeneratedFiles.Where(file => file.RelativePath.Contains("/src/api/", StringComparison.Ordinal)))
        {
            var observed = enabled.GeneratedFiles.Single(file => file.RelativePath == original.RelativePath);
            observed.Content.Should().StartWith(original.Content);
        }
    }

    /// <summary>Keeps the user's query argument distinct from the vector populated by both request paths.</summary>
    [Test]
    public void QueryAndClientArgumentsDoNotShadowTransportBindings()
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var operation = new IrOperation
        {
            MethodName = "ReadProbe", HttpMethod = "GET", Path = "/probe/{client}",
            PathParameters = [new() { Name = "client", OriginalName = "client", Type = text, IsRequired = true }],
            QueryParameters = [new() { Name = "query", OriginalName = "query", Type = text, IsRequired = false }],
            HeaderParameters = [], Responses = [new() { StatusCode = "204" }],
        };
        var client = new IrClient { Name = "Probe", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Models = [], Enums = [], Clients = [client],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] },
        });
        var ast = new ReqwestClientAstBuilder(new NamingConverter(), new RustIrTypeMapper())
            .BuildFile(client, context, transportDiagnostics: true);

        var output = new RustAstRenderer().Render(ast);
        output.Should().Contain("client_: String, query_: Option<String>", Exactly.Twice())
            .And.Contain("__valio_path::segment(std::iter::once(&client_), \"\", \",\");", Exactly.Twice())
            .And.Contain("__valio_path::url(base_url, format!(\"probe/{}\", __valio_segment0));", Exactly.Twice())
            .And.Contain("if let Some(v) = &query_ { query.push((\"query\",", Exactly.Twice())
            .And.Contain("req = req.query(&query);", Exactly.Twice());
    }

    /// <summary>Checks the emitted call flow for native JSON, binary, and bodyless responses.</summary>
    /// <param name="fixture">The fixture describing the native response handling.</param>
    /// <param name="method">The function name before adding the diagnostics suffix.</param>
    /// <param name="operation">The operation identifier preserved by IR.</param>
    /// <param name="path">The OpenAPI path template sent to diagnostics.</param>
    /// <param name="read">The body read with its classification mode, if one is emitted.</param>
    /// <returns>A task completed after checking the generated operation.</returns>
    [TestCase("Examples/simple-schema.json", "get_user_by_id", "getUserById", "/users/{id}", "read(checked_response.json(), true).await?")]
    [TestCase("Validators/binary-response.json", "get_binary", "GetBinary", "/export", "read(checked_response.bytes(), false).await?")]
    [TestCase("Transport/wire-headers-3.0.json", "get_item", "GetItem", "/items/{id}", null)]
    public async Task DiagnosticCallsTrackActualTransportStages(string fixture, string method, string operation, string path, string? read)
    {
        using var harness = new RustPipelineTestHarness();
        var spec = await OpenApiFixture.LoadAsync(fixture);
        var context = await harness.RunAsync(spec, new RustGenerationOptions { TransportDiagnostics = true });
        var signature = $"pub async fn {method}_with_diagnostics(";
        var client = context.GeneratedFiles.Single(file => file.Content.Contains(signature, StringComparison.Ordinal));
        var renderedOperation = client.Content[client.Content.IndexOf(signature, StringComparison.Ordinal)..];

        renderedOperation.Should().Contain($"Call::new(\"{operation}\", \"GET\", \"{path}\", __valio_observer)")
            .And.Contain("__valio_call.validate_request(client.get(&url))?")
            .And.Contain("__valio_call.send(req).await?")
            .And.Contain("__valio_call.check_status(response)?")
            .And.Contain("reqwest::Error>");
        if (read is null)
            renderedOperation.Should().NotContain("__valio_call.read(");
        else
            renderedOperation.Should().Contain("__valio_call." + read);
    }
}
