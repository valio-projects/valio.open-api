using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.Java.Options;
using ValIO.Generators.Java.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Java.Tests.Integration;

/// <summary>Runs generated Java clients against real OkHttp and Jackson libraries.</summary>
[TestFixture]
[Category("NativeIntegration")]
[NonParallelizable]
public sealed class GeneratedJavaClientNativeTests
{
    /// <summary>Verifies typed JSON, native interceptors, refresh/retry, HTTP errors, headers and Call cancellation.</summary>
    /// <returns>The generated Java consumer compilation and execution.</returns>
    [Test]
    public Task GeneratedClient_UsesInjectedPipelineAndExposesCancelableCalls() => RunClient(false);

    /// <summary>Exercises safe events, observer isolation and native failure propagation with actual OkHttp and Jackson.</summary>
    /// <returns>The native diagnostic consumer compilation and execution.</returns>
    [Test]
    public Task GeneratedClient_ReportsTransportDiagnostics() => RunClient(true);

    /// <summary>Compiles the generated client with the consumer selected for its configured surface.</summary>
    /// <param name="diagnostics">Whether to generate and exercise the additional observer.</param>
    /// <returns>The asynchronous generation, compilation and execution.</returns>
    private static async Task RunClient(bool diagnostics)
    {
        var compiler = Environment.GetEnvironmentVariable("VALIO_JAVAC");
        var dependencies = Environment.GetEnvironmentVariable("VALIO_JAVA_CLASSPATH");
        if (string.IsNullOrWhiteSpace(compiler) || string.IsNullOrWhiteSpace(dependencies))
        {
            Assert.Ignore("Set VALIO_JAVAC and VALIO_JAVA_CLASSPATH to run the real Java client integration.");
            return;
        }
        File.Exists(compiler).Should().BeTrue("the configured Java compiler must exist");
        var java = Path.Combine(Path.GetDirectoryName(compiler)!, OperatingSystem.IsWindows() ? "java.exe" : "java");
        File.Exists(java).Should().BeTrue("the configured JDK must contain its runtime");
        foreach (var dependency in dependencies.Split(Path.PathSeparator))
            File.Exists(dependency).Should().BeTrue("every configured classpath entry must be a real dependency jar: {0}", dependency);
        var contract = OpenApiFixture.Read("NativeClients/requests-3.1.json");
        if (diagnostics) contract = WithDiagnosticOperations(contract);
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        parsed.Document.Should().NotBeNull();
        (parsed.Diagnostic?.Errors.Select(error => error.Message) ?? []).Should().BeEmpty();
        using var harness = new JavaPipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new JavaGenerationOptions { TransportDiagnostics = diagnostics });
        var workspace = Path.Combine(Path.GetTempPath(), $"valio-java-client-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var passed = false;
        try
        {
            var sources = new List<string>();
            foreach (var file in context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".java", StringComparison.Ordinal)))
            {
                var path = Path.Combine(workspace, Path.GetFileName(file.RelativePath));
                await File.WriteAllTextAsync(path, file.Content, new UTF8Encoding(false));
                sources.Add(path);
            }
            var consumerName = diagnostics ? "JavaDiagnosticsConsumer" : "JavaClientConsumer";
            var consumer = Path.Combine(workspace, consumerName + ".java");
            var source = diagnostics
                ? SourceResource.Read(typeof(GeneratedJavaClientNativeTests).Assembly, "ValIO.Tests.JavaDiagnosticsConsumer.java")
                : OpenApiFixture.Read("NativeClients/JavaClientConsumer.java");
            await File.WriteAllTextAsync(consumer, source, new UTF8Encoding(false));
            sources.Add(consumer);
            var classes = Path.Combine(workspace, "classes");
            var arguments = new[] { "--release", "21", "-Xlint:all", "-classpath", dependencies, "-d", classes }.Concat(sources);
            await GeneratedJavaNativeTests.RunCompiler(compiler, arguments, workspace);
            await GeneratedJavaNativeTests.RunCompiler(java, ["-classpath", classes + Path.PathSeparator + dependencies, consumerName], workspace);
            passed = true;
        }
        finally
        {
            if (passed) Directory.Delete(workspace, recursive: true);
            else TestContext.Out.WriteLine($"Generated Java client integration retained at: {workspace}");
        }
    }

    /// <summary>Adds request bodies and mixed successes to the existing Java native fixture without changing other clients.</summary>
    /// <param name="contract">The shared native OpenAPI contract.</param>
    /// <returns>The contract used by the diagnostic consumer.</returns>
    private static string WithDiagnosticOperations(string contract)
    {
        var root = JsonNode.Parse(contract)!;
        var paths = root["paths"]!.AsObject();
        paths["/labels/{class}/{prices}"] = JsonNode.Parse("""
            { "get": {
                "operationId": "labels", "tags": ["Entries"],
                "parameters": [
                    { "name": "class", "in": "path", "required": true, "style": "label", "explode": true,
                      "schema": { "type": "array", "items": { "type": "string" } } },
                    { "name": "prices", "in": "path", "required": true, "style": "label", "explode": true,
                      "schema": { "type": "array", "items": { "type": "number", "format": "double" } } }
                ],
                "responses": { "200": { "description": "Path", "content": { "text/plain": { "schema": { "type": "string" } } } } }
            } }
            """);
        paths["/media/{kind}"] = JsonNode.Parse("""
            { "get": {
                "operationId": "readMedia", "tags": ["Entries"],
                "parameters": [{ "name": "kind", "in": "path", "required": true, "schema": { "type": "string" } }],
                "requestBody": { "required": false, "content": { "application/json": { "schema": { "type": "string" } } } },
                "responses": { "200": { "description": "Value", "content": {
                    "text/plain": { "schema": { "type": "string" } },
                    "application/json": { "schema": { "type": "string" } }
                } } }
            } }
            """);
        paths["/body-probe"] = JsonNode.Parse("""
            { "head": {
                "operationId": "bodyProbe", "tags": ["Entries"],
                "requestBody": { "required": false, "content": { "application/json": { "schema": { "type": "string" } } } },
                "responses": { "200": { "description": "Metadata" } }
            } }
            """);
        paths["/segments/{id}/{keys}/{keys}-{suffix}"] = JsonNode.Parse("""
            { "get": {
                "operationId": "segments", "tags": ["Entries"],
                "parameters": [
                    { "name": "id", "in": "path", "required": true, "schema": { "type": "string" } },
                    { "name": "keys", "in": "path", "required": true, "style": "simple", "explode": true,
                      "schema": { "type": "array", "items": { "type": "string" } } },
                    { "name": "suffix", "in": "path", "required": true, "schema": { "type": "string" } }
                ],
                "responses": {
                    "2XX": { "description": "Empty" },
                    "200": { "description": "Entry", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Entry" } } } }
                }
            } }
            """);
        paths["/compound/{left}{right}"] = JsonNode.Parse("""
            { "get": {
                "operationId": "compound", "tags": ["Entries"],
                "parameters": [
                    { "name": "left", "in": "path", "required": true, "schema": { "type": "string" } },
                    { "name": "right", "in": "path", "required": true, "schema": { "type": "string" } }
                ],
                "responses": {
                    "2XX": { "description": "Entry", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Entry" } } } }
                }
            } }
            """);
        paths["/optional"] = JsonNode.Parse("""
            { "post": {
                "operationId": "optional", "tags": ["Entries"],
                "requestBody": { "required": false, "content": { "application/json": { "schema": { "type": "string" } } } },
                "responses": { "204": { "description": "Empty" } }
            } }
            """);
        paths["/nullable"] = JsonNode.Parse("""
            { "post": {
                "operationId": "nullable", "tags": ["Entries"],
                "requestBody": { "required": true, "content": { "application/json": { "schema": { "type": ["string", "null"] } } } },
                "responses": { "204": { "description": "Empty" } }
            } }
            """);
        paths["/wire/{entry-id}"] = JsonNode.Parse("""
            { "get": {
                "operationId": "wire", "tags": ["Entries"],
                "parameters": [
                    { "name": "entry-id", "in": "path", "required": true, "schema": { "type": "string" } },
                    { "name": "tag.value", "in": "query", "schema": { "type": "array", "items": { "type": "string" } } },
                    { "name": "mode", "in": "query", "style": "pipeDelimited", "explode": false,
                      "schema": { "type": "array", "items": { "type": "string" } } },
                    { "name": "X-Request-ID", "in": "header", "schema": { "type": "string" } }
                ],
                "responses": {
                    "204": { "description": "Empty" },
                    "205": { "description": "Reset" },
                    "200": { "description": "Entry", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Entry" } } } }
                }
            } }
            """);
        return root.ToJsonString();
    }
}
