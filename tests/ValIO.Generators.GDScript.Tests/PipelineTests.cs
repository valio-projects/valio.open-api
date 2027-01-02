using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using ValIO.Application.DependencyInjection;
using ValIO.Application.Services;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.GDScript.Options;
using ValIO.Output.Sinks;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Exercises the public plugin registration, real OpenAPI reader and generated Godot scripts together.</summary>
[TestFixture]
public sealed class PipelineTests
{
    /// <summary>Identifies the shared HTTP fixture covering path, query and header names, arrays and empty responses.</summary>
    private const string NativeContract = "NativeClients/requests-3.1.json";

    /// <summary>Combines documented parameters, JSON requests and both supported form encodings.</summary>
    private const string LoopbackContract = "GDScript/loopback.yaml";

    /// <summary>Prefers the versioned Godot 4 executable when multiple engine versions are installed.</summary>
    private static readonly string[] GodotNames = ["godot4", "godot"];

    /// <summary>Verifies that independent runs preserve the complete file order, names and contents.</summary>
    /// <returns>A task that completes after two fresh generation requests have been compared.</returns>
    [Test]
    public async Task RepeatedGenerationProducesIdenticalScripts()
    {
        var files = await GenerateAsync(NativeContract);
        files.Select(file => file.RelativePath).Should().Contain(["api_client.gd", "models/entry.gd",
            "operations/get_entry/request.gd", "operations/get_entry/response.gd"]);
        files.Should().Equal(await GenerateAsync(NativeContract));
    }

    /// <summary>Disabling operation contracts keeps the direct client usable without dangling imports.</summary>
    /// <returns>A task that completes after checking the remaining scripts and client entry point.</returns>
    [Test]
    public async Task DisabledContractsKeepDirectCalls()
    {
        var files = await GenerateAsync(NativeContract, options: new GDScriptGenerationOptions { GenerateContracts = false });
        files.Select(file => file.RelativePath).Should().BeEquivalentTo("api_client.gd", "models/entry.gd",
            "request_validator.gd", "response_decoder.gd");
        files.Single(file => file.RelativePath == "api_client.gd").Content.Should()
            .Contain("func get_entry(").And.NotContain("operations/").And.NotContain("func get_entry_request(");
    }

    /// <summary>Checks that enabling diagnostics binds the same static metadata to each public entry point.</summary>
    /// <param name="contracts">Whether the generated client also accepts typed request objects.</param>
    /// <returns>A task that completes after comparing the generated scripts with diagnostics off and on.</returns>
    [TestCase(true)]
    [TestCase(false)]
    public async Task TransportDiagnosticsUseContractMetadataOnlyWhenEnabled(bool contracts)
    {
        var plain = await GenerateAsync(LoopbackContract, options: new GDScriptGenerationOptions { GenerateContracts = contracts });
        var observed = await GenerateAsync(LoopbackContract, options: new GDScriptGenerationOptions
        {
            GenerateContracts = contracts,
            TransportDiagnostics = true
        });

        plain.Single(file => file.RelativePath == "api_client.gd").Content.Should()
            .NotContain("transport_diagnostic").And.NotContain("observe_transport");
        observed.Single(file => file.RelativePath == "api_client.gd").Content.Should()
            .Contain("signal transport_diagnostic(diagnostic: Dictionary)")
            .And.Contain("_start(\"changeItem\").observe_transport(\"POST\", \"/items/{item-id}\", transport_diagnostic)",
                Exactly.Times(contracts ? 2 : 1));
        observed.Where(file => file.RelativePath != "api_client.gd")
            .Should().Equal(plain.Where(file => file.RelativePath != "api_client.gd"));
    }

    /// <summary>Checks editor documentation on the operation, each request location, response and JSON model.</summary>
    /// <returns>A task that completes after locating all OpenAPI descriptions in Godot documentation comments.</returns>
    [Test]
    public async Task ContractDocumentationReachesTheCorrectResource()
    {
        var files = await GenerateAsync(LoopbackContract);
        var docs = files.ToDictionary(file => file.RelativePath, file =>
            string.Join('\n', file.Content.Split('\n').Where(line => line.TrimStart().StartsWith("##", StringComparison.Ordinal))));
        docs["api_client.gd"].Should().Contain("Godot loopback").And.Contain("Edit items and attach files.")
            .And.Contain("Change an item.").And.Contain("Replaces the item label.")
            .And.Contain("The original identifier is retained.").And.Contain("POST /items/{item-id}");
        docs["operations/change_item/path.gd"].Should().Contain("The original item identifier.");
        docs["operations/change_item/query.gd"].Should().Contain("A phrase to match before saving.");
        docs["operations/change_item/headers.gd"].Should().Contain("The editor making this change.");
        docs["operations/change_item/request.gd"].Should().Contain("The submitted changes.");
        docs["operations/change_item/response.gd"].Should().Contain("The stored item revision.")
            .And.Contain("The assigned revision number.").And.Contain("Another editor changed the item.");
        docs["models/item_request.gd"].Should().Contain("Editable item properties.").And.Contain("The new display name.");
        docs["enums/item_state.gd"].Should().Contain("Publication status.").And.Contain("Visible to the author.")
            .And.Contain("Ready to publish.");
    }

    /// <summary>Checks that JSON and YAML readers and the Godot alias produce the same scripts across dialects.</summary>
    /// <param name="version">The shared parser fixture's Swagger or OpenAPI version.</param>
    /// <returns>A task that completes when the files from both input formats have been compared.</returns>
    [TestCase("2.0")]
    [TestCase("3.0.4")]
    [TestCase("3.1.2")]
    [TestCase("3.2.0")]
    public async Task EquivalentContractsProduceSameModelsEnumsAndClient(string version)
    {
        var files = await GenerateAsync($"Parser/{version}-contract.json");
        files.Select(file => file.RelativePath).Should().Contain(["models/base.gd", "enums/state.gd", "api_client.gd"]);
        files.Should().Equal(await GenerateAsync($"Parser/{version}-contract.yaml", "godot"));
    }

    /// <summary>Runs a Godot consumer using two generated clients and an asynchronous HTTP test double.</summary>
    /// <remarks>Set GODOT_BIN to a Godot 4.5+ executable, or install godot4 or godot on PATH.</remarks>
    /// <returns>A task that completes after the child process validates the generated scripts.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    /// <exception cref="IOException">The isolated Godot project cannot be created or removed.</exception>
    [Test]
    [Category("NativeIntegration")]
    public Task GeneratedScriptsRoundTripJsonAndCallInjectedTransport() =>
        RunProjectAsync(RequireGodot(), "client_test.gd", "VALIO_GODOT_OK",
            [("native", NativeContract), ("items", "Parser/3.1.2-contract.yaml"), ("recursive", "Validators/recursive-schemas.json")]);

    /// <summary>Runs the form codec checks independently of generated client and server behavior.</summary>
    /// <returns>A task that completes once the Godot form codec verifies its output bytes.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    [Test]
    [Category("NativeIntegration")]
    public Task FormCodecProducesExpectedBytes() =>
        RunProjectAsync(RequireGodot(), "form_test.gd", "VALIO_FORMS_OK", []);

    /// <summary>Executes typed collection and scalar checks using the generated value models.</summary>
    /// <returns>A task that completes once the model consumer exits.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    [Test]
    [Category("NativeIntegration")]
    public Task TypedValuesRoundTripInGodot() =>
        RunProjectAsync(RequireGodot(), "values_test.gd", "VALIO_VALUES_OK", [("values", "GDScript/values.json")]);

    /// <summary>Loads pure models and their diagnostic runtime in an isolated headless editor.</summary>
    /// <returns>A task that completes after the editor plugin has exercised the models.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    [Test]
    [Category("NativeIntegration")]
    public Task EditorPluginCanUseGeneratedModels() =>
        RunProjectAsync(RequireGodot(), "editor_test.gd", "VALIO_EDITOR_OK", [("values", "GDScript/values.json")], editor: true);

    /// <summary>Verifies union decoding and serialization in the actual GDScript runtime.</summary>
    /// <returns>A task that completes once the union consumer exits.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    [Test]
    [Category("NativeIntegration")]
    public Task UnionsRoundTripInGodot() =>
        RunProjectAsync(RequireGodot(), "union_test.gd", "VALIO_UNION_OK", [("union", "GDScript/union.yaml")]);

    /// <summary>Checks that invalid outgoing models fail before a request reaches the transport.</summary>
    /// <returns>A task that completes once the request validation consumer exits.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    [Test]
    [Category("NativeIntegration")]
    public Task OutgoingModelsValidateBeforeTransport() =>
        RunProjectAsync(RequireGodot(), "outgoing_test.gd", "VALIO_OUTGOING_OK", [("outgoing", "GDScript/outgoing.json")]);

    /// <summary>Exercises the generated operation contracts through HTTPRequest against an ephemeral loopback server.</summary>
    /// <remarks>
    /// Kestrel exposes the raw escaped target before routing decodes it and parses form fields and file parts
    /// independently of ValIO's serializers. Both entry points exercise repeated simple and matrix parameters,
    /// exploded and comma-separated labels, dot segments and explicit and wildcard bodyless responses.
    /// </remarks>
    /// <param name="diagnostics">Whether the same wire assertions run with transport diagnostics enabled.</param>
    /// <returns>A task that completes after validating the received HTTP requests and Godot response objects.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    /// <exception cref="IOException">The server cannot bind or a project resource cannot be copied.</exception>
    [TestCase(false)]
    [TestCase(true)]
    [Category("NativeIntegration")]
    public async Task TypedOperationsSendJsonAndFormsOverLoopback(bool diagnostics)
    {
        var godot = RequireGodot();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();

        string? target = null, client = null, retry = null, media = null;
        var omitted = false;
        JsonNode? item = null;
        IFormCollection? encoded = null, multipart = null;
        var uploads = 0;
        var segmentTargets = new List<string>();
        var styledTargets = new List<string>();
        var bodylessCalls = 0;
        using var upload = new MemoryStream();
        app.MapPost("/v1/segments/{owner}/{keys}/by-{repeated}", (HttpContext context) =>
        {
            segmentTargets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget);
            return Results.StatusCode(StatusCodes.Status201Created);
        });
        app.MapGet("/v1/styled/{**segments}", (HttpContext context) =>
        {
            styledTargets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget);
            return Results.NoContent();
        });
        app.MapGet("/v1/bodyless", (HttpResponse response) =>
        {
            response.Headers["x-RECEIPT"] = "received";
            return Results.StatusCode(++bodylessCalls == 1 ? StatusCodes.Status204NoContent : StatusCodes.Status205ResetContent);
        });
        app.MapPost("/v1/items/{id}", async (HttpContext context) =>
        {
            var request = context.Request;
            if (request.Path == "/v1/items/omitted")
            {
                omitted = !request.Query.ContainsKey("notify") && !request.Headers.ContainsKey("X-Retry-Attempt");
                return Results.Json(new { revision = 6 });
            }
            if (request.Path == "/v1/items/conflict")
                return Results.Json(new { reason = "changed" }, statusCode: 409);
            if (request.Path == "/v1/items/malformed")
                return Results.Json(new { revision = "wrong" });

            target = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
            client = request.Headers["X-Client-ID"];
            retry = request.Headers["X-Retry-Attempt"];
            media = request.ContentType;
            item = await JsonNode.ParseAsync(request.Body);
            context.Response.Headers["X-Revision"] = "7";
            return Results.Json(new { revision = 7 });
        });
        app.MapPost("/v1/form", async (HttpRequest request) =>
        {
            if (request.ContentType == "application/x-www-form-urlencoded")
                encoded = await request.ReadFormAsync();
            return Results.NoContent();
        });
        app.MapPost("/v1/upload", async (HttpRequest request) =>
        {
            Interlocked.Increment(ref uploads);
            multipart = await request.ReadFormAsync();
            if (multipart.Files.GetFile("file") is { } file)
                await file.CopyToAsync(upload);
            return Results.NoContent();
        });

        await app.StartAsync();
        await RunProjectAsync(godot, "loopback_test.gd", "VALIO_LOOPBACK_OK", [("client", LoopbackContract)], app.Urls.Single(),
            options: new GDScriptGenerationOptions { TransportDiagnostics = diagnostics });
        await app.StopAsync();

        omitted.Should().BeTrue("the first valid request leaves the optional boolean and integer unset");
        target.Should().Be("/v1/items/a%2Fb%20%2B%3F%23%25?search.term=blue%20%26%20green&notify=false");
        const string keys = "a%2Fb%3F%23%25,x%2Cy,%252F,%E5%8C%97";
        const string owner = "u%2F%7Bkeys%7D%3F%23%25";
        segmentTargets.Should().Equal($"/v1/segments/{owner}/{keys}/by-{owner}", $"/v1/segments/v%2B1/{keys}/by-v%2B1");
        const string groupedKeys = ";item-keys=a%2Cb;item-keys=x%3F%23%25";
        const string directKeys = ";item-keys=a%3Bb;item-keys=%7Blabels%7D";
        styledTargets.Should().Equal(
            $"/v1/styled/;owner-name=team%2Fa/{groupedKeys}/.x%2Ey.a%2Fb/;ids=a%3Bb,x%3Dy/.p%2Fq/.m%2Cn,o/%2E%2E/{groupedKeys}",
            $"/v1/styled/;owner-name=a%3Db/{directKeys}/.%2E.%2E%2E/;ids=a%2Cb,x%2Fy/.v.2/.a.b,%252E/%2E,a%2Cb/{directKeys}");
        bodylessCalls.Should().Be(2);
        client.Should().Be("editor-42");
        retry.Should().Be("0");
        media.Should().Be("application/json");
        item.Should().NotBeNull();
        item!.AsObject().Should().HaveCount(2);
        item["displayName"]!.GetValue<string>().Should().Be("Café 🌍");
        item["active"]!.GetValue<bool>().Should().BeFalse();
        encoded.Should().NotBeNull();
        encoded!["name"].ToString().Should().Be("A + B & C");
        encoded["count"].ToString().Should().Be("0");
        encoded["tags"].ToArray().Should().Equal("a+b", "北");
        uploads.Should().Be(1, "an incomplete upload must fail before contacting the server");
        multipart.Should().NotBeNull();
        multipart!["name"].ToString().Should().Be("Фото");
        multipart["tags"].ToArray().Should().Equal("one", "two");
        multipart.Files.Should().ContainSingle().Which.FileName.Should().Be("file.bin");
        upload.ToArray().Should().Equal(0, 255, 13, 10, 128, 0);
    }

    /// <summary>Checks diagnostics against actual HTTPRequest dispatch, response bytes and schema decoding.</summary>
    /// <returns>A task that completes after the native client has checked the HTTP and local failure cases.</returns>
    /// <exception cref="IgnoreException">No Godot executable is configured or available on PATH.</exception>
    /// <exception cref="IOException">The server cannot bind or a project resource cannot be copied.</exception>
    [Test]
    [Category("NativeIntegration")]
    public async Task TransportDiagnosticsObserveRealExchangesWithoutChangingResults()
    {
        var godot = RequireGodot();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapPost("/items/{id}", async (HttpContext context, string id) =>
        {
            context.Response.Headers["X-Private"] = "private-header";
            if (id == "pending")
                await Task.Delay(TimeSpan.FromSeconds(1), context.RequestAborted);
            if (id == "retry")
                return Results.Json(new { revision = 2 });
            context.Response.Headers["X-Response-ID"] = "fe87eb5f-67f3-484c-8091-511a854cacb8";
            if (id == "malformed")
                return Results.Text("{", "application/json");
            if (id == "invalid")
                return Results.Json(new { revision = "private-invalid" });
            if (id == "conflict")
            {
                context.Response.Headers["Retry-After"] = "45";
                return Results.Json(new { reason = "private-conflict" }, statusCode: 409);
            }
            return Results.Json(new { revision = 1 });
        });
        await app.StartAsync();
        await RunProjectAsync(godot, "diagnostics_test.gd", "VALIO_DIAGNOSTICS_OK", [("client", LoopbackContract)],
            app.Urls.Single(), options: new GDScriptGenerationOptions { TransportDiagnostics = true });
        await app.StopAsync();
    }

    /// <summary>Writes generated packages, the complete HTTP addon and one consumer into an isolated Godot project.</summary>
    /// <param name="godot">The Godot 4 executable.</param>
    /// <param name="script">The consumer script from the test runtime directory.</param>
    /// <param name="marker">The message emitted only after all consumer checks pass.</param>
    /// <param name="packages">Each target folder paired with the OpenAPI fixture used to generate it.</param>
    /// <param name="serverUrl">An optional loopback address passed to the consumer.</param>
    /// <param name="editor">Run the consumer as an EditorPlugin instead of a game script.</param>
    /// <param name="options">Optional generator switches applied to each package for this consumer.</param>
    /// <returns>A task that completes after executing the generated scripts and removing the project.</returns>
    /// <exception cref="IOException">A test resource cannot be copied or removed.</exception>
    private static async Task RunProjectAsync(string godot, string script, string marker,
        (string Folder, string Fixture)[] packages, string? serverUrl = null, bool editor = false,
        GDScriptGenerationOptions? options = null)
    {
        var project = Directory.CreateTempSubdirectory("valio-godot-");
        try
        {
            foreach (var (folder, fixture) in packages)
            {
                await using var sink = new DiskOutputSink(Path.Combine(project.FullName, folder));
                await sink.WriteAsync(await GenerateAsync(fixture, options: options));
            }
            await File.WriteAllTextAsync(Path.Combine(project.FullName, "project.godot"), "config_version=5\n");
            const string addon = "addons/valio";
            var destination = project.CreateSubdirectory(addon);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, addon), "*.gd"))
                File.Copy(file, Path.Combine(destination.FullName, Path.GetFileName(file)));
            var consumer = project.FullName;
            if (editor)
            {
                consumer = project.CreateSubdirectory("addons/check").FullName;
                await File.AppendAllTextAsync(Path.Combine(project.FullName, "project.godot"),
                    "[editor_plugins]\nenabled=PackedStringArray(\"res://addons/check/plugin.cfg\")\n");
                await File.WriteAllTextAsync(Path.Combine(consumer, "plugin.cfg"),
                    $"[plugin]\nname=\"Check\"\ndescription=\"Model test\"\nauthor=\"ValIO\"\nversion=\"1\"\nscript=\"{script}\"\n");
            }
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Runtime", script), Path.Combine(consumer, script));
            await RunGodotAsync(godot, project.FullName, script, marker, serverUrl, editor);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    /// <summary>Invokes the application's normal document, IR and plugin pipeline.</summary>
    /// <param name="fixture">The source path within the shared OpenAPI fixture directory.</param>
    /// <param name="language">The language identifier or alias used for registry lookup.</param>
    /// <param name="options">Optional overrides for GDScript generation.</param>
    /// <returns>The generated files in pipeline order.</returns>
    internal static async Task<IReadOnlyList<GeneratedFile>> GenerateAsync(string fixture, string language = "gdscript",
        GDScriptGenerationOptions? options = null)
    {
        using var services = new ServiceCollection()
            .AddHttpClient()
            .AddValIOCore()
            .AddValIOApplication()
            .AddGeneratorPlugin<GDScriptGeneratorPlugin>()
            .BuildServiceProvider();
        var configuration = new GenerationConfiguration
        {
            LanguageId = language,
            PluginOptions = options ?? new GDScriptGenerationOptions(),
        };
        var result = await services.GetRequiredService<IGenerationOrchestrator>()
            .GenerateAsync(configuration, Path.Combine(AppContext.BaseDirectory, "Fixtures/OpenApi", fixture));
        result.Success.Should().BeTrue("generation of {0} must succeed: {1}", fixture, result.ErrorMessage);
        return result.Files;
    }

    /// <summary>Honors the explicit Godot executable before looking for conventional editor names.</summary>
    /// <returns>The configured executable or the first PATH match.</returns>
    /// <exception cref="IgnoreException">No executable was configured or found on PATH.</exception>
    private static string RequireGodot()
    {
        var configured = Environment.GetEnvironmentVariable("GODOT_BIN");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var godot = (from name in GodotNames
                     from directory in directories
                     select Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name))
            .FirstOrDefault(File.Exists);
        if (godot is null)
            Assert.Ignore("Set GODOT_BIN or install Godot 4.5+ as godot4 or godot on PATH to run the generated scripts.");
        return godot!;
    }

    /// <summary>Executes headless Godot and checks both streams since script errors can leave a zero exit code.</summary>
    /// <param name="executable">The Godot 4 executable.</param>
    /// <param name="directory">The isolated project containing the generated scripts and consumer.</param>
    /// <param name="script">The project-relative path to the consumer.</param>
    /// <param name="marker">The success message expected from the consumer.</param>
    /// <param name="serverUrl">An optional local address supplied through Godot's user arguments.</param>
    /// <param name="editor">Whether the project loads the consumer as an editor plugin.</param>
    /// <returns>A task that completes when the consumer reaches its success marker.</returns>
    /// <exception cref="System.ComponentModel.Win32Exception">The selected executable cannot be started.</exception>
    private static async Task RunGodotAsync(string executable, string directory, string script, string marker, string? serverUrl,
        bool editor)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--headless", "--max-fps", "120", "--quit-after", editor ? "180" : "1200" },
        };
        if (editor)
            start.ArgumentList.Add("--editor");
        else
        {
            start.ArgumentList.Add("--script");
            start.ArgumentList.Add("res://" + script);
        }
        if (serverUrl is not null)
        {
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(serverUrl);
        }
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.Fail($"Godot timed out.\n{await stdout}\n{await stderr}");
        }

        var output = $"{await stdout}\n{await stderr}";
        process.ExitCode.Should().Be(0, "Godot must exit successfully. Output: {0}", output);
        output.Should().NotContain("ERROR:").And.Contain(marker);
    }
}
