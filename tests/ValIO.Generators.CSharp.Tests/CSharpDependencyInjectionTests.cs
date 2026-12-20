using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Models;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests;

/// <summary>Verifies opt-in registration generation and compiled typed HTTP clients.</summary>
[TestFixture]
public sealed class CSharpDependencyInjectionTests
{
    /// <summary>Rejects missing or unsafe registration configuration before source generation.</summary>
    /// <param name="json">The invalid generator options.</param>
    [TestCase("{\"generateDependencyInjection\":true}")]
    [TestCase("{\"generateDependencyInjection\":true,\"dependencyInjectionName\":\"Selections\"}")]
    [TestCase("{\"generateDependencyInjection\":true,\"generateInterfaces\":true,\"dependencyInjectionName\":\"Invalid.Name\"}")]
    [TestCase("{\"generateDependencyInjection\":true,\"generateInterfaces\":true,\"dependencyInjectionName\":\"bad-name\"}")]
    [TestCase("{\"generateDependencyInjection\":true,\"generateInterfaces\":true,\"dependencyInjectionName\":\"1Invalid\"}")]
    [TestCase("{\"generateDependencyInjection\":true,\"generateInterfaces\":true,\"dependencyInjectionName\":\"@Invalid\"}")]
    [TestCase("{\"generateDependencyInjection\":true,\"generateInterfaces\":true,\"dependencyInjectionName\":\"Invalid\\n\"}")]
    public void InvalidOptions_AreRejected(string json)
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        var parsed = new CSharpOptionsDescriptor().ParseOptions(raw, out var errors);
        parsed.Should().BeNull();
        errors.Should().Contain(error => error.Contains("generateDependencyInjection", StringComparison.Ordinal));
    }

    /// <summary>Preserves opt-out generation and avoids emitting an empty registration wrapper.</summary>
    /// <returns>The asynchronous generation assertions.</returns>
    [Test]
    public async Task DisabledOrEmpty_DoesNotEmitRegistrations()
    {
        var disabled = CreateContext(new CSharpGenerationOptions { GenerateInterfaces = true });
        await Generate(disabled);
        disabled.GeneratedFiles.Should().NotContain(file => file.RelativePath == "Api/DependencyInjection.cs");
        var empty = CreateContext(EnabledOptions(), includeClients: false);
        await Generate(empty);
        empty.GeneratedFiles.Should().BeEmpty();
    }

    /// <summary>Registers actual IR type names exactly once with deterministic output.</summary>
    /// <returns>The asynchronous generation assertions.</returns>
    [Test]
    public async Task Enabled_RegistersActualClientNamesDeterministically()
    {
        var first = CreateContext(EnabledOptions());
        var second = CreateContext(EnabledOptions());
        await Generate(first);
        await Generate(second);
        first.GeneratedFiles.Select(file => (file.RelativePath, file.Content))
            .Should().Equal(second.GeneratedFiles.Select(file => (file.RelativePath, file.Content)));
        var registration = first.GeneratedFiles.Single(file => file.RelativePath == "Api/DependencyInjection.cs").Content;
        registration.Should().Contain("AddSelectionsInternalApi(")
            .And.Contain("AddHttpClient<ISelectionsApi, SelectionsApi>(configureClient)")
            .And.Contain("AddHttpClient<IStatusApi, StatusApi>(configureClient)")
            .And.NotContain("Authorization");
    }

    /// <summary>Uses the same unoccupied name for the client, interface, decorator and DI registration.</summary>
    /// <returns>The generation and cross-file name checks.</returns>
    [Test]
    public async Task SchemaCollision_ReservesPeerNamesAndReusesTheResolvedClientName()
    {
        var options = EnabledOptions();
        options.GenerateTraces = true;
        var source = CreateContext(options);
        var context = new GenerationContext
        {
            Configuration = source.Configuration,
            PluginOptions = options,
            IrDocument = new IrDocument(source.IrDocument)
            {
                Models = [new() { Name = "StatusApi", Properties = [] }, new() { Name = "StatusApiClient", Properties = [] }],
                Clients = [CreateClient("StatusApi"), CreateClient("StatusApiClient2")]
            }
        };
        await Generate(context);
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        files["Api/StatusApiClient.cs"].Should().Contain("class StatusApiClient3 : IStatusApiClient3");
        files["Api/IStatusApiClient3.cs"].Should().Contain("interface IStatusApiClient3");
        files["Api/StatusApiClient3OpenTelemetryDecorator.cs"].Should().Contain("class StatusApiClient3TelemetryDecorator");
        files["Api/DependencyInjection.cs"].Should().Contain("AddHttpClient<IStatusApiClient3, StatusApiClient3>")
            .And.Contain("AddHttpClient<IStatusApiClient2, StatusApiClient2>");
        context.IrDocument.Clients[0].Name.Should().Be("StatusApi");
    }

    /// <summary>Compiles generated clients and exercises their registrations without network calls.</summary>
    /// <returns>The asynchronous isolated compiler and runtime checks.</returns>
    [Test]
    [NonParallelizable]
    public async Task GeneratedRegistrations_CompileAndResolveAnonymousClients()
    {
        var context = CreateContext(EnabledOptions());
        await Generate(context);
        var directory = Path.Combine(Path.GetTempPath(), "ValIO.CSharp.DependencyInjection", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "Smoke.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
        foreach (var file in context.GeneratedFiles)
        {
            var target = Path.Combine(directory, file.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, file.Content);
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), RuntimeProgram);
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("--project");
        start.ArgumentList.Add("Smoke.csproj");
        start.ArgumentList.Add("--verbosity");
        start.ArgumentList.Add("quiet");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw new TimeoutException("Generated dependency injection compilation exceeded two minutes.");
        }
        var diagnostics = await output + await error;
        process.ExitCode.Should().Be(0, "generated source must compile and execute: {0}", diagnostics);
        diagnostics.Should().Contain("Generated DI runtime passed");
    }

    /// <summary>Creates the opt-in configuration used by source and compiler checks.</summary>
    /// <returns>A valid client registration configuration.</returns>
    private static CSharpGenerationOptions EnabledOptions() => new()
    {
        GenerateInterfaces = true,
        InterfaceFileStrategy = InterfaceFileStrategy.SeparateFile,
        GenerateDependencyInjection = true,
        DependencyInjectionName = "SelectionsInternalApi"
    };

    /// <summary>Creates clients whose actual type names differ from the emitted filename suffix.</summary>
    /// <param name="options">The C# generation options.</param>
    /// <param name="includeClients">Whether the document contains API operations.</param>
    /// <returns>The normalized generation context.</returns>
    private static GenerationContext CreateContext(CSharpGenerationOptions options, bool includeClients = true) => new()
    {
        Configuration = new GenerationConfiguration { Namespace = "Generated.Contracts" },
        PluginOptions = options,
        IrDocument = new IrDocument
        {
            Metadata = new IrDocumentMetadata(),
            Models = [],
            Enums = [],
            Clients = includeClients ? [CreateClient("SelectionsApi"), CreateClient("StatusApi")] : [],
            TypeDependencies = new IrTypeDependencyGraph
            {
                Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = []
            }
        }
    };

    /// <summary>Creates a cancellable bodyless GET operation.</summary>
    /// <param name="name">The IR type name registrations must use verbatim.</param>
    /// <returns>The minimal client.</returns>
    private static IrClient CreateClient(string name) => new()
    {
        Name = name,
        Operations = [new IrOperation
        {
            MethodName = "Ping",
            HttpMethod = "GET",
            Path = "/items",
            PathParameters = [],
            QueryParameters = [],
            HeaderParameters = [],
            Responses = [new IrResponse { StatusCode = "204" }]
        }]
    };

    /// <summary>Runs the same client generation step used by the CLI pipeline.</summary>
    /// <param name="context">The context receiving generated source files.</param>
    /// <returns>The asynchronous generation operation.</returns>
    private static Task Generate(GenerationContext context) =>
        new CSharpClientStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);

    /// <summary>Standalone runtime assertions compiled together with generated source.</summary>
    private const string RuntimeProgram = """
        using System.Net;
        using Generated.Contracts;
        using Microsoft.Extensions.DependencyInjection;

        var services = new ServiceCollection();
        var handler = new ProbeHandler();
        var configurations = 0;
        services.ConfigureHttpClientDefaults(builder => builder.ConfigurePrimaryHttpMessageHandler(() => handler));
        if (!ReferenceEquals(services, services.AddSelectionsInternalApi(http =>
        {
            http.BaseAddress = new Uri("https://internal.invalid/");
            http.Timeout = TimeSpan.FromSeconds(7);
            configurations++;
        }))) throw new Exception("The registration did not return the original collection.");
        using var provider = services.BuildServiceProvider();
        var selections = provider.GetRequiredService<ISelectionsApi>();
        var status = provider.GetRequiredService<IStatusApi>();
        await selections.Ping();
        await status.Ping();
        if (configurations != 2 || handler.Calls != 2) throw new Exception("Not every client was configured and resolved.");
        handler.Status = HttpStatusCode.BadRequest;
        try { await selections.Ping(); throw new Exception("HTTP error was swallowed."); }
        catch (ApiException) { }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { await status.Ping(canceled.Token); throw new Exception("Cancellation was swallowed."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("Generated DI runtime passed");

        /// <summary>Checks outgoing requests without making network calls.</summary>
        internal sealed class ProbeHandler : HttpMessageHandler
        {
            /// <summary>Gets the number of calls reaching this handler.</summary>
            /// <value>The count of observed non-canceled requests.</value>
            public int Calls { get; private set; }
            /// <summary>Gets or sets the simulated HTTP status.</summary>
            /// <value>The response status returned by the test handler.</value>
            public HttpStatusCode Status { get; set; } = HttpStatusCode.NoContent;
            /// <summary>Validates URI, method and anonymous access for each request.</summary>
            /// <param name="request">The generated outgoing request.</param>
            /// <param name="cancellationToken">The token forwarded from the caller.</param>
            /// <returns>The simulated response.</returns>
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (request.RequestUri?.AbsoluteUri != "https://internal.invalid/items" || request.Method != HttpMethod.Get)
                    throw new Exception("HTTP settings or route were not preserved.");
                if (request.Headers.Authorization is not null) throw new Exception("Unexpected Authorization header.");
                Calls++;
                return Task.FromResult(new HttpResponseMessage(Status));
            }
        }
        """;
}
