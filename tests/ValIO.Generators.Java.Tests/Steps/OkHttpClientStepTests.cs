using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.Java.Tests.TestHelpers;

namespace ValIO.Generators.Java.Tests.Steps;

/// <summary>Checks request preparation and response handling in generated OkHttp operations.</summary>
[TestFixture]
public class OkHttpClientStepTests
{
    private JavaPipelineTestHarness _harness = null!;

    [OneTimeSetUp]
    public void Setup() => _harness = new JavaPipelineTestHarness();

    [OneTimeTearDown]
    public void Teardown() => _harness.Dispose();

    /// <summary>Checks that both overloads validate references and isolate optional arguments and parser failures.</summary>
    /// <returns>The generated client assertions.</returns>
    [Test]
    public async Task RequiredArgumentsAndJsonFailuresIdentifyTheirOperation()
    {
        var doc = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var context = await _harness.RunAsync(doc);
        var client = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("EntriesApi.java", StringComparison.Ordinal));
        client.Content.Should().Contain("getEntry: Required path parameter 'entry-id' is null.", Exactly.Times(2))
            .And.Contain("addQueryParameter(\"query.value\"", Exactly.Times(2))
            .And.Contain("header(\"X-Request-ID\"", Exactly.Times(2))
            .And.Contain("getEntry: Invalid header 'X-Request-ID'.")
            .And.Contain("getEntry: Missing response body.")
            .And.Contain("getEntry: Empty JSON response body.")
            .And.Contain("getEntry: JSON response body is null.")
            .And.Contain("catch (com.fasterxml.jackson.core.JsonProcessingException _invalidJson)")
            .And.Contain("getEntry: Invalid JSON response body.")
            .And.NotContain("_invalidJson.getMessage()")
            .And.NotContain("_invalidHeader.getMessage()");
    }

    [Test]
    public async Task EmitsClientWithConstructorInjection()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFiles = ctx.GeneratedFiles
            .Where(f => f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal))
            .ToList();
        clientFiles.Should().NotBeEmpty();

        var content = clientFiles[0].Content;
        content.Should().Contain("import okhttp3.OkHttpClient;");
        content.Should().Contain("import okhttp3.HttpUrl;");
        content.Should().Contain("import okhttp3.Request;");
        content.Should().Contain("import okhttp3.Response;");
        content.Should().Contain("import com.fasterxml.jackson.databind.ObjectMapper;");
        content.Should().Contain("private final OkHttpClient client;");
        content.Should().Contain("private final HttpUrl baseUrl;");
        content.Should().Contain("private final ObjectMapper mapper;");
    }

    [Test]
    public async Task MethodsDeclareThrowsIOException()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("throws IOException");
    }

    [Test]
    public async Task UsesCamelCaseMethodNames_FromOperationId()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("getUsers(");
        clientFile.Content.Should().Contain("getUserById(");
    }

    /// <summary>Encodes parameters within individual URL segments instead of treating their slashes as separators.</summary>
    /// <returns>The generated URL construction assertions.</returns>
    [Test]
    public async Task PathParametersAreInterpolatedViaStringConcat()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        // Each declared route segment is encoded separately by the native HTTP library.
        clientFile.Content.Should().Contain("addPathSegment(\"users\")");
        clientFile.Content.Should().Contain("addPathSegment((\"\" + String.valueOf(id)))");
        clientFile.Content.Should().Contain("String.valueOf(id)");
    }

    [Test]
    public async Task UsesTryWithResourcesForResponse()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("try (Response response = client.newCall(request).execute())");
    }

    [Test]
    public async Task DeserializesModelResponse_ViaObjectMapper()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').StartsWith("api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("mapper.readValue(response.body().byteStream(), User.class)");
    }
}
