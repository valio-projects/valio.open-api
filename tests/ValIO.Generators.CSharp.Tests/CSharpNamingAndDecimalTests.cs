using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.IR.Builders;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests;

/// <summary>Verifies configured CLR property naming, exact decimal transport and nullable reference composition.</summary>
[TestFixture]
public sealed class CSharpNamingAndDecimalTests
{
    /// <summary>Preserves the default identifiers and supports opt-in PascalCase without changing JSON fields.</summary>
    /// <param name="pascalCase">Whether PascalCase property naming is configured.</param>
    /// <returns>The source generation and assertions.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task PropertyNamingPreservesWireNames(bool pascalCase)
    {
        var context = await Generate(pascalCase);
        var lot = context.GeneratedFiles.Single(file => file.RelativePath == "Models/Lot.cs").Content;
        lot.Should().Contain(pascalCase ? "Guid PropertyObjectId" : "Guid propertyObjectId");
        if (pascalCase)
            lot.Should().Contain("JsonPropertyName(\"propertyObjectId\")").And.Contain("decimal Price")
                .And.Contain("decimal? OptionalPrice").And.Contain("decimal[] Prices")
                .And.Contain("double Ratio").And.Contain("Card? Card");
        context.IrDocument.Models.Single(model => model.Name == "Lot").Properties
            .Should().Contain(property => property.Name == "propertyObjectId");
    }

    /// <summary>Compiles generated models and round-trips prices that double precision cannot represent.</summary>
    /// <returns>The asynchronous generation, compiler and runtime checks.</returns>
    [Test]
    [NonParallelizable]
    public async Task PascalCaseDecimalModelsCompileAndPreservePrecision()
    {
        var context = await Generate(pascalCase: true);
        var directory = Path.Combine(Path.GetTempPath(), "ValIO.CSharp.DecimalNaming", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "Smoke.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
        foreach (var file in context.GeneratedFiles)
        {
            var destination = Path.Combine(directory, file.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllTextAsync(destination, file.Content);
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), """"
            using System.Text.Json;
            using Generated.Contracts;
            const decimal exact = 12345678901234567890.12345678m;
            var lot = JsonSerializer.Deserialize<Lot>("""{"propertyObjectId":"4250486c-a620-4171-84fc-6c4a2db6d6b4","price":12345678901234567890.12345678,"optionalPrice":null,"prices":[12345678901234567890.12345678],"ratio":1.25,"card":null}""")!;
            if (lot.Price != exact || lot.Prices[0] != exact || lot.OptionalPrice is not null || lot.Card is not null || lot.Ratio != 1.25) throw new Exception("Typed wire data changed.");
            var wire = JsonSerializer.SerializeToElement(lot);
            if (wire.GetProperty("price").GetDecimal() != exact || wire.TryGetProperty("Price", out _)) throw new Exception("Wire name or precision changed.");
            var defaults = new Lot { PropertyObjectId = Guid.NewGuid(), Prices = [], Ratio = 0, Card = new Card { Title = "Present" } };
            if (defaults.Price != 0.100000000000000000001m || defaults.Card.Title != "Present") throw new Exception("Decimal initializer or nullable reference failed.");
            using var http = new HttpClient(new EchoHandler()) { BaseAddress = new Uri("https://internal.invalid/") };
            var echoed = await new __CLIENT_NAME__(http).Echo(lot);
            if (echoed?.Price != exact || echoed.Card is not null || echoed.Prices[0] != exact) throw new Exception("HTTP decimal transport changed.");
            Console.WriteLine("Decimal naming runtime passed");

            /// <summary>Echoes the generated JSON body through the real generated response decoder.</summary>
            internal sealed class EchoHandler : HttpMessageHandler
            {
                /// <summary>Returns an anonymous response preserving the exact numeric JSON.</summary>
                /// <param name="request">The generated typed client request.</param>
                /// <param name="cancellationToken">The caller cancellation token.</param>
                /// <returns>The echoed JSON body.</returns>
                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath != "/lots" || request.Headers.Authorization is not null)
                        throw new Exception("The generated HTTP contract changed.");
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(await request.Content!.ReadAsStringAsync(cancellationToken), System.Text.Encoding.UTF8, "application/json")
                    };
                }
            }
            """".Replace("__CLIENT_NAME__", context.IrDocument.Clients.Single().Name, StringComparison.Ordinal));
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
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw new TimeoutException("Decimal naming compilation exceeded two minutes.");
        }
        var diagnostics = await output + await error;
        process.ExitCode.Should().Be(0, "generated models must compile and preserve exact values: {0}", diagnostics);
        diagnostics.Should().Contain("Decimal naming runtime passed");
    }

    /// <summary>Generates actual OpenAPI schema models through the C# model step.</summary>
    /// <param name="pascalCase">Whether to opt into the configured PascalCase naming convention.</param>
    /// <returns>The generated context with its unmodified source IR.</returns>
    private static async Task<GenerationContext> Generate(bool pascalCase)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Schema));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        var ir = new IrBuilder(new SchemaResolver(parsed.Document!), new NamingConverter()).BuildFromOpenApi(parsed.Document!);
        var context = new GenerationContext
        {
            IrDocument = ir,
            Configuration = new GenerationConfiguration
            {
                Namespace = "Generated.Contracts",
                NamingConvention = new NamingConventions { Properties = pascalCase ? NamingConvention.PascalCase : NamingConvention.CamelCase }
            },
            PluginOptions = new CSharpGenerationOptions { UseRequired = true, GenerateEqualityMembers = true }
        };
        await new CSharpModelsStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);
        await new CSharpClientStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);
        return context;
    }

    /// <summary>Includes exact decimal defaults, optional values, arrays, ordinary doubles and nullable allOf references.</summary>
    private const string Schema = """
        {
          "openapi":"3.0.3","info":{"title":"Decimals","version":"1"},
          "paths":{"/lots":{"post":{"tags":["Lots"],"operationId":"Echo",
            "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Lot"}}}},
            "responses":{"200":{"description":"Echo","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Lot"}}}}}
          }}},
          "components":{"schemas":{
            "Card":{"type":"object","required":["title"],"properties":{"title":{"type":"string"}}},
            "Lot":{"type":"object","required":["propertyObjectId","prices","ratio"],"properties":{
              "propertyObjectId":{"type":"string","format":"uuid"},
              "price":{"type":"number","format":"decimal","default":0.100000000000000000001},
              "optionalPrice":{"type":"number","format":"decimal","nullable":true},
              "prices":{"type":"array","items":{"type":"number","format":"decimal"}},
              "ratio":{"type":"number","format":"double"},
              "card":{"allOf":[{"$ref":"#/components/schemas/Card"}],"nullable":true}
            }}
          }}
        }
        """;
}
