using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.Python.Options;
using ValIO.Generators.Python.Tests.TestHelpers;

namespace ValIO.Generators.Python.Tests.Steps;

/// <summary>Checks HTTPX method signatures, parameter guards and response decoding.</summary>
[TestFixture]
public class HttpxClientStepTests
{
    private PythonPipelineTestHarness _harness = null!;

    [OneTimeSetUp]
    public void Setup() => _harness = new PythonPipelineTestHarness();

    [OneTimeTearDown]
    public void Teardown() => _harness.Dispose();

    [Test]
    public async Task EmitsAsyncClassWithHttpx_ByDefault()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFiles = ctx.GeneratedFiles
            .Where(f => f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal))
            .ToList();
        clientFiles.Should().NotBeEmpty();

        var content = clientFiles[0].Content;
        content.Should().Contain("import httpx");
        content.Should().Contain("httpx.AsyncClient");
        content.Should().Contain("async def ");
        content.Should().Contain("await self._client.");
    }

    [Test]
    public async Task UsesSnakeCaseMethodNames_FromOperationId()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("async def get_users(");
        clientFile.Content.Should().Contain("async def get_user_by_id(");
        clientFile.Content.Should().NotContain("async def getUsers");
        clientFile.Content.Should().NotContain("async def getUserById");
    }

    /// <summary>Checks that JSON parsing and model validation can be debugged independently.</summary>
    /// <returns>A task completing after the generated client statements have been verified.</returns>
    [Test]
    public async Task RaisesForStatus_AndCallsModelValidate_ForPydanticReturn()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("response.raise_for_status()");
        var content = clientFile.Content.ReplaceLineEndings("\n");
        content.Should().Contain("if response.status_code == 204:\n            return None");
        content.Should().Contain("if response.status_code == 205:\n            return None");
        content.Should().Contain("if response.request.method == \"HEAD\":\n            return None");
        content.Should().Contain("payload = response.json()");
        content.Should().Contain("User.model_validate(payload)");
    }

    /// <summary>Verifies that preflight errors identify the declaration without interpolating argument values.</summary>
    /// <returns>A task completing after the generated method guards have been checked.</returns>
    [Test]
    public async Task RequiredArgumentsAreCheckedBeforeDispatch()
    {
        var doc = await OpenApiFixture.LoadAsync("Python/runtime-3.1.2.json");
        var context = await _harness.RunAsync(doc);
        var client = context.GeneratedFiles.Single(file => file.Content.Contains("def get_record(", StringComparison.Ordinal));
        var source = client.Content.ReplaceLineEndings("\n");
        source.Should().Contain("""
                    if record_id is None:
                        raise ValueError("get_record: path parameter 'record-id' is required.")
                    if x_request_id is None:
                        raise ValueError("get_record: header parameter 'X-Request-Id' is required.")
            """.ReplaceLineEndings("\n"));
        source.Should().Contain("if body is None:\n            raise ValueError(\"save_record: request body is required.\")");
        source.Should().NotContain("if paging_limit is None:");
        source.Should().NotContain("optional_body: request body is required.");
        source.Should().Contain("except ValueError as error:\n            if hasattr(error, \"add_note\"):");
    }

    /// <summary>Requires path interpolation to escape even numeric placeholders supplied dynamically.</summary>
    /// <returns>A task completed after checking the generated route and its shared encoder.</returns>
    [Test]
    public async Task PathParamsRenderedAsFStrings()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("f\"/users/{_valio_path_segment(id)}\"")
            .And.Contain("encoded = quote(str(value), safe=\"\")");
    }

    [Test]
    public async Task SyncMode_UsesHttpxClient_AndDoesNotEmitAsyncKeyword()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc, new PythonGenerationOptions { HttpxMode = PythonOptionIds.HttpxMode.Sync });

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("httpx.Client");
        clientFile.Content.Should().NotContain("async def ");
        clientFile.Content.Should().NotContain("await ");
    }
}
