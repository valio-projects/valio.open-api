using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests;

/// <summary>Compiles generated SignalR consumers when schema names overlap CLR and ASP.NET Core names.</summary>
public sealed partial class CSharpSignalRRuntimeTests
{
    /// <summary>Checks native connection types, the hub constraint and the exact CLR types used by the event binder.</summary>
    /// <param name="clients">Whether the probe also references the SignalR client package and generated adapter.</param>
    /// <returns>The completion of the independent SDK compilation and registration checks.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FrameworkTypesRemainDistinctFromSchemasInTheSameNamespace(bool clients)
    {
        string[] names =
        [
            "Hub", "HubConnection", "HubConnectionState", "HubOptions", "HubInvocationContext", "HubLifetimeContext",
            "IHubFilter", "HubException", "Guid", "DateOnly", "DateTime", "DateTimeOffset", "TimeOnly", "Dictionary",
            "TimeSpan", "Task", "ValueTask", "Exception", "TimeoutException", "OperationCanceledException", "IDisposable",
            "ObjectDisposedException", "ArgumentNullException", "ArgumentOutOfRangeException", "AggregateException",
            "StringComparer", "Math", "Volatile", "Interlocked", "CancellationToken", "Stopwatch", "Activity", "ActivitySource",
            "ActivityContext", "ActivityKind", "ActivityStatusCode", "ActivityTagsCollection", "ActivityEvent", "TagList", "Meter",
        ];
        var models = names.Select(name => new IrModel { Name = name, Properties = [] }).ToArray();
        var id = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Uuid };
        var model = new IrModelReference { ModelName = "Guid" };
        var timestamps = new IrDictionaryType
        {
            KeyType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
            ValueType = new IrArrayType
            {
                ElementType = new IrNullableType { InnerType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.DateTime } },
            },
        };
        var hub = new IrSignalRHub("Support", "/hubs/support",
            [new("Publish", [
                new("request", new IrModelReference { ModelName = "Hub" }),
                new("id", id), new("model", model),
                new("date", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Date }),
                new("time", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Time }),
                new("timestamps", timestamps),
            ], new IrModelReference { ModelName = "HubConnection" }), new("IssueId", [], id)],
            [new("Changed", [new("id", id), new("model", model), new("timestamps", timestamps)], null)]);
        var context = new GenerationContext
        {
            IrDocument = new IrDocument(CSharpDocumentFixture.Context(models, []).Document) { SignalRHubs = [hub] },
            Configuration = new GenerationConfiguration { Namespace = "Sdk", GenerateClients = clients },
            PluginOptions = new CSharpGenerationOptions
            {
                GenerateSignalRHubs = true, SignalROpenTelemetry = true, UseDateTimeOffset = clients,
            },
        };
        var naming = new CSharpNamingConverter();
        var renderer = new CSharpAstRenderer();
        await new CSharpModelsStep(naming, renderer).ExecuteAsync(context);
        await new CSharpSignalRStep(naming, renderer).ExecuteAsync(context);

        var source = string.Join('\n',
            clients ? "using Microsoft.AspNetCore.SignalR.Client;" : string.Empty,
            clients ? "using Stamp = System.DateTimeOffset;" : "using Stamp = System.DateTime;",
            "using Microsoft.AspNetCore.SignalR;",
            clients ? CollisionClient : string.Empty,
            CollisionServer);
        var output = await CompileAndRunAsync(context, source);
        output.Should().Contain("SignalR schema names preserved.");
    }

    /// <summary>Requires the generated adapter to accept a native connection and expose the exact declared delegate types.</summary>
    private const string CollisionClient = """
        await using var connection = new HubConnectionBuilder().WithUrl("http://127.0.0.1/unused").Build();
        using var client = new Sdk.SupportSignalRClient(connection);
        using var subscription = client.OnChanged((Guid id, Sdk.Guid model, Dictionary<string, Stamp?[]> timestamps) => Task.CompletedTask);
        Func<CancellationToken, Task<Guid>> issueId = client.IssueId;
        GC.KeepAlive(issueId);
        """;

    /// <summary>Requires the generated filter to fit ASP.NET Core and keeps model references distinct from primitive slots.</summary>
    private const string CollisionServer = """
        var filter = new Sdk.SupportSignalRHubFilter();
        filter.Register(new HubOptions<SupportHub>());
        Console.WriteLine("SignalR schema names preserved.");

        /// <summary>Checks the abstract SDK declarations against application-owned CLR signatures.</summary>
        sealed class SupportHub : Sdk.SupportHubBase
        {
            /// <inheritdoc />
            public override Task<Sdk.HubConnection> Publish(Sdk.Hub request, Guid id, Sdk.Guid model,
                DateOnly date, TimeOnly time, Dictionary<string, Stamp?[]> timestamps) =>
                Task.FromResult(new Sdk.HubConnection());

            /// <inheritdoc />
            public override Task<Guid> IssueId() => Task.FromResult(Guid.Empty);
        }
        """;
}
