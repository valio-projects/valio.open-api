using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.FSharp.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.FSharp.Tests.Integration;

/// <summary>Executes generated F# operations through the real RestSharp and HttpClient pipelines.</summary>
[TestFixture]
[Category("NativeIntegration")]
[NonParallelizable]
public sealed class GeneratedFSharpClientNativeTests
{
    /// <summary>Verifies typed decoding, request guards, safe error messages, injected hooks and transport cancellation.</summary>
    /// <returns>The native F# consumer execution.</returns>
    [Test]
    public async Task GeneratedClient_UsesInjectedPipelineAndPropagatesCancellation()
    {
        var compiler = Environment.GetEnvironmentVariable("VALIO_FSHARP_FSI");
        var restSharp = Environment.GetEnvironmentVariable("VALIO_RESTSHARP_ASSEMBLY");
        if (string.IsNullOrWhiteSpace(compiler) || string.IsNullOrWhiteSpace(restSharp))
        {
            Assert.Ignore("Set VALIO_FSHARP_FSI and VALIO_RESTSHARP_ASSEMBLY to run the real F# client integration.");
            return;
        }
        File.Exists(compiler).Should().BeTrue("the configured F# compiler must exist");
        File.Exists(restSharp).Should().BeTrue("the configured real RestSharp assembly must exist");
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(OpenApiFixture.Read("NativeClients/requests-3.1.json")));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        parsed.Document.Should().NotBeNull();
        (parsed.Diagnostic?.Errors.Select(error => error.Message) ?? []).Should().BeEmpty();
        using var harness = new FSharpPipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!);
        var workspace = Path.Combine(Path.GetTempPath(), $"valio-fsharp-client-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var passed = false;
        try
        {
            var script = new StringBuilder();
            script.AppendLine($"#r @\"{Path.GetFullPath(restSharp).Replace("\"", "\"\"")}\"");
            foreach (var file in context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".fs", StringComparison.Ordinal)))
            {
                var path = Path.Combine(workspace, Path.GetFileName(file.RelativePath));
                await File.WriteAllTextAsync(path, file.Content, new UTF8Encoding(false));
                script.AppendLine($"#load @\"{path.Replace("\"", "\"\"")}\"");
            }
            script.AppendLine(OpenApiFixture.Read("NativeClients/fsharp-consumer.fsx"));
            script.AppendLine("""
                let checkFailures () =
                    let mutable sent = 0
                    use handler =
                        { new HttpMessageHandler() with
                            override _.SendAsync(request, _) =
                                sent <- sent + 1
                                let status, content =
                                    match request.RequestUri.AbsolutePath with
                                    | "/entries/malformed" -> HttpStatusCode.OK, "private-content"
                                    | "/entries/empty" -> HttpStatusCode.OK, " "
                                    | "/entries/null" -> HttpStatusCode.OK, "null"
                                    | _ -> HttpStatusCode.BadRequest, "private-content"
                                let response = new HttpResponseMessage(status)
                                response.RequestMessage <- request
                                response.Content <- new StringContent(content, Encoding.UTF8, "application/json")
                                Task.FromResult(response) }
                    use http = new HttpClient(handler)
                    http.BaseAddress <- Uri("https://native.invalid/")
                    use client = new RestClient(http, false)
                    let invoke id =
                        let call = getEntry client id None None CancellationToken.None
                        call.GetAwaiter().GetResult() |> ignore
                        failwith "Invalid input was accepted."
                    try invoke null
                    with :? ArgumentNullException as error ->
                        check (sent = 0 && error.ParamName = "entry-id") "Missing path argument reached the transport."
                    for id, status, reason in [("bad", HttpStatusCode.BadRequest, "HTTP 400"); ("malformed", HttpStatusCode.OK, "deserialize")] do
                        try invoke id
                        with :? HttpRequestException as error ->
                            check (error.StatusCode = Nullable(status) && error.Message.Contains(reason)) "Incorrect response classification."
                            check (error.Message.Contains("getEntry") && not (error.ToString().Contains("private-content"))) "Unsafe error message."
                            check (isNull error.InnerException) "The parser exception may contain the original body."
                    for id, reason in [("empty", "non-empty"); ("null", "non-nullable")] do
                        try invoke id
                        with :? System.IO.InvalidDataException as error ->
                            check (error.Message.Contains(reason)) "Unexpected missing payload diagnostic."
                checkFailures ()
                """);
            var scriptPath = Path.Combine(workspace, "consumer.fsx");
            await File.WriteAllTextAsync(scriptPath, script.ToString(), new UTF8Encoding(false));
            if (compiler.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                await GeneratedFSharpNativeTests.RunCompiler("dotnet", [compiler, "--exec", scriptPath], workspace);
            else
                await GeneratedFSharpNativeTests.RunCompiler(compiler, ["--exec", scriptPath], workspace);
            passed = true;
        }
        finally
        {
            if (passed) Directory.Delete(workspace, recursive: true);
            else TestContext.Out.WriteLine($"Generated F# client integration retained at: {workspace}");
        }
    }
}
