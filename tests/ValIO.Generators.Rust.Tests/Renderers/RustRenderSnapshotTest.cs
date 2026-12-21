using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.Rust.Tests.TestHelpers;

namespace ValIO.Generators.Rust.Tests.Renderers;

/// <summary>
/// Smoke tests that print the rendered output for visual sanity checks.
/// </summary>
[TestFixture]
public class RustRenderSnapshotTest
{
    private RustPipelineTestHarness _harness = null!;

    [OneTimeSetUp]
    public void Setup() => _harness = new RustPipelineTestHarness();

    [OneTimeTearDown]
    public void Teardown() => _harness.Dispose();

    [Test]
    public async Task UserModelFile_LooksReasonable()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var userFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').EndsWith("user.rs", StringComparison.OrdinalIgnoreCase));
        TestContext.WriteLine(userFile.Content);
        userFile.Content.Should().Contain("use serde::");
        userFile.Content.Should().Contain("pub struct User");
        userFile.Content.Should().Contain("pub id: i32,");
        // Optional field 'role' should be wrapped in Option<UserRole>.
        userFile.Content.Should().Contain("Option<UserRole>");
    }

    /// <summary>Checks separate URL-free error propagation for sending, status checks and payload reads.</summary>
    /// <param name="fixture">The OpenAPI fixture that declares the response shape.</param>
    /// <param name="resultType">The Rust success type in the unchanged reqwest result signature.</param>
    /// <param name="read">The expected payload binding or null for a response without a body.</param>
    /// <param name="success">The expected successful tail expression.</param>
    /// <returns>A task completed after checking the generated Rust client.</returns>
    [TestCase("Examples/simple-schema.json", "User", "let parsed = checked_response.json()", "Ok(parsed)")]
    [TestCase("Validators/binary-response.json", "Vec<u8>", "let bytes = checked_response.bytes()", "Ok(bytes.to_vec())")]
    [TestCase("Transport/wire-headers-3.0.json", "()", null, "Ok(())")]
    public async Task ClientSeparatesRequestStagesAndStripsUrls(string fixture, string resultType, string? read, string success)
    {
        var doc = await OpenApiFixture.LoadAsync(fixture);
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').Contains("/src/api/", StringComparison.OrdinalIgnoreCase));
        TestContext.WriteLine(clientFile.Content);
        const string propagate = ".map_err(reqwest::Error::without_url)?;";
        var lines = clientFile.Content.Split('\n', StringSplitOptions.TrimEntries);
        clientFile.Content.Should().Contain("pub async fn").And.Contain("client.get(")
            .And.Contain($"-> Result<{resultType}, reqwest::Error>");
        const string sent = "let response = req.send().await" + propagate;
        const string status = "response.error_for_status()" + propagate;
        if (read is null)
        {
            lines.Should().ContainInOrder(sent, status, success);
            clientFile.Content.Should().NotContain(".json()").And.NotContain(".bytes()");
        }
        else
        {
            lines.Should().ContainInOrder(sent, "let checked_response = " + status, read + ".await" + propagate, success);
        }
    }
}
