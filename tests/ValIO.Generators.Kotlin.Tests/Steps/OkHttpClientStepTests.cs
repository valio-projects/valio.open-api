using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.Kotlin.Tests.TestHelpers;

namespace ValIO.Generators.Kotlin.Tests.Steps;

/// <summary>Checks request and response generation for Kotlin coroutine clients.</summary>
[TestFixture]
public class OkHttpClientStepTests
{
    private KotlinPipelineTestHarness _harness = null!;

    [OneTimeSetUp]
    public void Setup() => _harness = new KotlinPipelineTestHarness();

    [OneTimeTearDown]
    public void Teardown() => _harness.Dispose();

    /// <summary>Checks that JSON scalar responses are parsed as their declared type inside the guarded reader.</summary>
    /// <returns>The generated Kotlin reader assertions.</returns>
    [Test]
    public async Task BooleanResponsesUseGuardedJsonDecoding()
    {
        var doc = await OpenApiFixture.LoadAsync("Cpp/optional-request-bodies-3.1.json");
        var context = await _harness.RunAsync(doc);
        var client = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("OptionalBodiesApi.kt", StringComparison.Ordinal));
        client.Content.Should().Contain("json.decodeFromString<Boolean>(raw)")
            .And.Contain("postOptionalObject: Invalid JSON response body.");
    }

    /// <summary>Ensures status, missing, empty and malformed JSON failures are distinct without exposing remote text.</summary>
    /// <returns>The generated client assertions.</returns>
    [Test]
    public async Task ResponseGuardsIdentifyTheOperationAndHideServerData()
    {
        var doc = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var context = await _harness.RunAsync(doc);
        var client = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("EntriesApi.kt", StringComparison.Ordinal));
        client.Content.Should().Contain("getEntry: HTTP ${response.code}")
            .And.NotContain("response.message")
            .And.Contain("if (raw == null)")
            .And.Contain("getEntry: Missing response body.")
            .And.Contain("if (raw.isBlank())")
            .And.Contain("getEntry: Empty JSON response body.")
            .And.Contain("catch (_: IllegalArgumentException)")
            .And.Contain("getEntry: Invalid JSON response body.")
            .And.Contain("listEntries: Invalid JSON response body.")
            .And.NotContain("ping: Empty JSON response body.");
    }

    [Test]
    public async Task EmitsClassWithOkHttpDependencies_InApiPackage()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFiles = ctx.GeneratedFiles
            .Where(f => f.RelativePath.Replace('\\', '/').Contains("/api/", StringComparison.Ordinal))
            .ToList();
        clientFiles.Should().NotBeEmpty();

        var content = clientFiles[0].Content;
        content.Should().Contain("import okhttp3.OkHttpClient");
        content.Should().Contain("import okhttp3.Request");
        content.Should().Contain("import okhttp3.HttpUrl");
        content.Should().Contain("import kotlinx.coroutines.Dispatchers");
        content.Should().Contain("import kotlinx.coroutines.withContext");
        content.Should().Contain("import kotlinx.serialization.json.Json");
    }

    [Test]
    public async Task PrimaryConstructor_DeclaresPrivateValProperties()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').Contains("/api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("private val client: OkHttpClient");
        clientFile.Content.Should().Contain("private val baseUrl: HttpUrl");
        clientFile.Content.Should().Contain("private val json: Json");
    }

    [Test]
    public async Task OperationMethods_AreSuspendAndCamelCase()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').Contains("/api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("suspend fun getUsers(");
        clientFile.Content.Should().Contain("suspend fun getUserById(id: Int)");
        clientFile.Content.Should().NotContain("snake_case");
    }

    [Test]
    public async Task MethodBody_UsesWithContextAndDecodesJson()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').Contains("/api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("= withContext(Dispatchers.IO) {");
        clientFile.Content.Should().Contain("json.decodeFromString(User.serializer(), raw)");
    }

    /// <summary>Keeps path input containing slashes inside a single OkHttp segment.</summary>
    /// <returns>The generated path construction assertions.</returns>
    [Test]
    public async Task PathParametersAreInterpolatedAsStringTemplates()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var ctx = await _harness.RunAsync(doc);

        var clientFile = ctx.GeneratedFiles.First(f =>
            f.RelativePath.Replace('\\', '/').Contains("/api/", StringComparison.Ordinal));
        clientFile.Content.Should().Contain("urlBuilder.addPathSegment(\"users\")")
            .And.Contain("urlBuilder.addPathSegment(\"${id}\")")
            .And.NotContain("addPathSegments(");
    }
}
