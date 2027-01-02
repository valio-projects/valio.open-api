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

/// <summary>Exercises the shared JSON scalar converter in a SignalR contract with no model or HTTP generation.</summary>
public sealed partial class CSharpSignalRRuntimeTests
{
    /// <summary>Checks inline alternatives in RPC arguments, results and client notifications.</summary>
    /// <param name="clients">Whether to exercise a loopback connection in addition to the standalone server.</param>
    /// <returns>The completion of the SDK compilation and scalar round trips.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task InlineMixedPrimitivesRequireOnlyTheSignalRStep(bool clients)
    {
        const string schema = """
            {
              "openapi": "3.1.0", "info": { "title": "SignalR scalars", "version": "1" }, "paths": {},
              "x-valio-signalr": {
                "hubs": [{
                  "name": "Support", "path": "/hubs/support",
                  "methods": [{
                    "name": "Echo",
                    "parameters": [{ "name": "value", "schema": { "type": ["integer", "string"] } }],
                    "result": { "type": ["integer", "string"] }
                  }],
                  "events": [{
                    "name": "Changed",
                    "parameters": [{ "name": "value", "schema": { "type": ["integer", "string"] } }]
                  }]
                }]
              }
            }
            """;
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(schema));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        var document = new IrBuilder(new SchemaResolver(parsed.Document!), new NamingConverter()).BuildFromOpenApi(parsed.Document!);
        var context = new GenerationContext
        {
            IrDocument = document,
            Configuration = new GenerationConfiguration { Namespace = "Sdk", GenerateClients = clients, GenerateModels = false },
            PluginOptions = new CSharpGenerationOptions { GenerateSignalRHubs = true },
        };
        await new CSharpSignalRStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "Models/ValioJsonPrimitive.cs");

        var source = string.Join('\n',
            clients ? "using Microsoft.AspNetCore.SignalR.Client;" : string.Empty,
            "using System.Text.Json;",
            "using Choice = Sdk.ValioJsonPrimitive<System.ValueTuple<int, string>>;",
            clients ? ScalarExchange : ScalarServerChecks,
            ScalarHub);
        var output = await CompileAndRunAsync(context, source);
        output.Should().Contain("SignalR primitive kinds preserved.");
    }

    /// <summary>Verifies standalone serialization on a host that has no client package.</summary>
    private const string ScalarServerChecks = """
        foreach (var token in new[] { "42", "\"42\"" })
        {
            if (JsonSerializer.Serialize(JsonSerializer.Deserialize<Choice>(token)) != token)
                throw new InvalidOperationException("The generated converter changed the scalar kind.");
        }
        """;

    /// <summary>Exercises SignalR JSON binding in both directions with equal text and distinct token kinds.</summary>
    private const string ScalarExchange = """
        var host = WebApplication.CreateSlimBuilder();
        host.WebHost.UseUrls("http://127.0.0.1:0");
        host.Logging.ClearProviders();
        host.Services.AddSignalR();
        await using var application = host.Build();
        application.MapHub<SupportHub>(Sdk.SupportHubBase.HubPath);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await application.StartAsync(deadline.Token);

        var url = new Uri(new Uri(application.Urls.Single()), Sdk.SupportSignalRClient.HubPath);
        await using var connection = new HubConnectionBuilder().WithUrl(url).Build();
        var client = new Sdk.SupportSignalRClient(connection);
        var events = System.Threading.Channels.Channel.CreateUnbounded<Choice>();
        using var subscription = client.OnChanged(value => events.Writer.WriteAsync(value, deadline.Token).AsTask());
        await connection.StartAsync(deadline.Token);
        foreach (var token in new[] { "42", "\"42\"" })
        {
            var result = await client.Echo(JsonSerializer.Deserialize<Choice>(token), deadline.Token);
            var received = await events.Reader.ReadAsync(deadline.Token);
            if (result.Value.GetRawText() != token || received.Value.GetRawText() != token)
                throw new InvalidOperationException("SignalR changed a primitive argument, result or notification.");
        }
        await connection.StopAsync(deadline.Token);
        await application.StopAsync(deadline.Token);
        """;

    /// <summary>Supplies the same concrete contract implementation to both compilation profiles.</summary>
    private const string ScalarHub = """
        Console.WriteLine("SignalR primitive kinds preserved.");

        /// <summary>Forwards the received scalar as both an event argument and an invocation result.</summary>
        sealed class SupportHub : Sdk.SupportHubBase
        {
            /// <inheritdoc />
            public override async Task<Choice> Echo(Choice value)
            {
                await Clients.Caller.Changed(value);
                return value;
            }
        }
        """;
}
