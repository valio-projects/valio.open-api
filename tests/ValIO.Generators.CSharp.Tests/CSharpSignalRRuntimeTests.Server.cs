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

/// <summary>Compiles the generated hub filters with only the ASP.NET Core shared framework.</summary>
public sealed partial class CSharpSignalRRuntimeTests
{
    /// <summary>Exercises the server pipeline with two generated hub contracts and no SignalR client assembly.</summary>
    /// <param name="telemetry">Whether the server emits activities and measurements in addition to callbacks.</param>
    /// <returns>The completion of the isolated server program and its assertions.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ServerOnlyFiltersObserveExactlyOneOperationPerPipeline(bool telemetry)
    {
        var support = new IrSignalRHub("Support", "/hubs/support",
            [new("Publish", [new("body", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String })], null)], []);
        var office = new IrSignalRHub("Office", "/hubs/office", [new("Ping", [], null)], []);
        var context = new GenerationContext
        {
            IrDocument = new IrDocument(CSharpDocumentFixture.Context([], []).Document) { SignalRHubs = [support, office] },
            Configuration = new GenerationConfiguration { Namespace = "Sdk", GenerateClients = false },
            PluginOptions = new CSharpGenerationOptions
            {
                GenerateSignalRHubs = true, SignalRDiagnostics = !telemetry, SignalROpenTelemetry = telemetry,
            },
        };
        await new CSharpSignalRStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);

        var directory = Directory.CreateTempSubdirectory("valio-csharp-signalr-server-");
        try
        {
            foreach (var file in context.GeneratedFiles)
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, Path.GetFileName(file.RelativePath)), file.Content);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Smoke.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                    <NuGetAudit>false</NuGetAudit>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "NuGet.Config"),
                "<configuration><packageSources><clear /></packageSources></configuration>");
            var mode = telemetry ? "true" : "false";
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Program.cs"),
                string.Join('\n', ServerImports, $"var telemetry = {mode};", ServerProgram, ServerTypes));

            var (exitCode, output) = await RunAsync(directory.FullName);
            exitCode.Should().Be(0, "the server-only project must compile and preserve the SignalR pipeline: {0}", output);
            output.Should().Contain("Server-only SignalR diagnostics passed.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Imports the server framework and the in-process observers used by the standalone probe.</summary>
    private const string ServerImports = """
        using System.Diagnostics;
        using System.Diagnostics.Metrics;
        using System.Security.Claims;
        using System.Text.Json;
        using Microsoft.AspNetCore.Http.Features;
        using Microsoft.AspNetCore.SignalR;
        using Sdk;
        using static ServerChecks;
        """;

    /// <summary>Exercises the filter directly so synchronous exceptions, cancellation tokens and object identity remain observable.</summary>
    private const string ServerProgram = """
        const string source = "ValIO.SignalR.Server";
        var records = new List<ValioSignalRDiagnostic>();
        var spans = new List<Activity>();
        var counts = new List<long>();
        var seconds = new List<double>();
        var dimensions = new List<KeyValuePair<string, object?>[]>();
        var instruments = new List<Instrument>();
        using var traces = new ActivityListener
        {
            ShouldListenTo = item => item.Name == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add
        };
        ActivitySource.AddActivityListener(traces);
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name != source) return;
                instruments.Add(instrument);
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            counts.Add(value);
            dimensions.Add(tags.ToArray());
            throw new InvalidOperationException("private-counter");
        });
        meters.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            seconds.Add(value);
            dimensions.Add(tags.ToArray());
        });
        meters.Start();

        var host = WebApplication.CreateSlimBuilder();
        host.Services.AddSingleton(new SupportSignalRHubFilter(onValioDiagnostic: observation =>
        {
            records.Add(observation);
            Activity.Current = null;
            throw new InvalidOperationException("private-observer");
        }));
        var officeFilter = new OfficeSignalRHubFilter(onValioDiagnostic: records.Add);
        host.Services.AddSignalR()
            .AddHubOptions<SupportHub>(options => options.AddFilter<SupportSignalRHubFilter>())
            .AddHubOptions<OfficeHub>(options => officeFilter.Register(options));
        await using var application = host.Build();
        application.MapHub<SupportHub>(SupportHubBase.HubPath);
        application.MapHub<OfficeHub>(OfficeHubBase.HubPath);
        IHubFilter filter = application.Services.GetRequiredService<SupportSignalRHubFilter>();
        using var support = new SupportHub();
        using var office = new OfficeHub();
        var caller = new ProbeCaller();
        var lifetime = new HubLifetimeContext(caller, application.Services, support);
        var invocation = new HubInvocationContext(caller, application.Services, support,
            typeof(SupportHub).GetMethod(nameof(SupportHub.Publish))!, ["private-argument"]);
        var unknown = new HubInvocationContext(caller, application.Services, support,
            typeof(SupportHub).GetMethod(nameof(SupportHub.PrivateOperation))!, []);
        var ping = new HubInvocationContext(caller, application.Services, office,
            typeof(OfficeHub).GetMethod(nameof(OfficeHub.Ping))!, []);

        var calls = 0;
        var result = new { Secret = "private-result" };
        using var parent = new Activity("framework.activity") { IsAllDataRequested = true };
        parent.Start();
        var returned = await filter.InvokeMethodAsync(invocation, context =>
            officeFilter.InvokeMethodAsync(context, async inner =>
            {
                calls++;
                await Task.Yield();
                Require(ReferenceEquals(inner, invocation) && Activity.Current == parent, "The original server context must flow.");
                return result;
            }));
        Require(calls == 1 && ReferenceEquals(result, returned), "The filter must preserve the exact result and call next once.");
        Require(records.Count == 2 && records[0].CodeKind == ValioSignalRCode.InvocationStarted &&
            records[1].CodeKind == ValioSignalRCode.InvocationCompleted && records.All(item => item.Hub == "Support" &&
                item.Member == "Publish" && item.StageKind == ValioSignalRStage.Invocation),
            "An unrelated filter must forward without a second observation.");
        Require(Activity.Current == parent && parent.Status == ActivityStatusCode.Unset && spans.Count == 0 &&
            parent.Events.Count() == (telemetry ? 1 : 0), "The existing server activity must be preserved without a duplicate span.");
        if (telemetry)
        {
            var entry = parent.Events.Single();
            Require(entry.Name == "valio.signalr.server.invocation" &&
                entry.Tags.Any(tag => tag.Key == "valio.signalr.code" && Equals(tag.Value, "invocation_completed")) &&
                entry.Tags.Any(tag => tag.Key == "valio.signalr.duration_ms" && Equals(tag.Value, records[1].DurationMs)),
                "The host activity must carry the terminal observation in milliseconds.");
        }
        parent.Stop();
        Require(Activity.Current is null, "The filter must leave the host in control of its own activity.");

        await filter.OnConnectedAsync(lifetime, context => officeFilter.OnConnectedAsync(context, inner =>
        {
            calls++;
            Require(ReferenceEquals(inner, lifetime), "Connected must receive the original context.");
            return Task.CompletedTask;
        }));
        Require(calls == 2 && records[^2].Code == "connecting" && records[^1].Code == "connected",
            "Connected must run once for the selected hub.");
        var failure = new InvalidOperationException("private-failure");
        await Expect(failure, () => filter.OnConnectedAsync(lifetime, _ => Task.FromException(failure)));
        Require(records[^1].CodeKind == ValioSignalRCode.ConnectFailed, "A failed connected callback must remain a failure.");

        var denied = new HubException("private-hub");
        await Expect(denied, () => filter.InvokeMethodAsync(invocation, _ => throw denied).AsTask());
        Require(records[^1].CodeKind == ValioSignalRCode.HubError, "A synchronous hub error must retain its category.");
        await Expect(failure, () => filter.InvokeMethodAsync(invocation, _ => ValueTask.FromException<object?>(failure)).AsTask());
        Require(records[^1].CodeKind == ValioSignalRCode.InvocationFailed, "An application failure must retain its category.");
        var timeout = new OperationCanceledException("private-timeout", new TimeoutException("private-cause"));
        await Expect(timeout, () => filter.InvokeMethodAsync(invocation, _ => throw timeout).AsTask());
        Require(records[^1].CodeKind == ValioSignalRCode.Timeout && records[^1].OutcomeKind == ValioSignalROutcome.Failed,
            "An explicit timeout must be distinct from caller cancellation.");
        var token = new CancellationToken(canceled: true);
        var cancelled = filter.InvokeMethodAsync(invocation, _ => ValueTask.FromCanceled<object?>(token)).AsTask();
        try
        {
            await cancelled;
            throw new InvalidOperationException("The invocation ignored cancellation.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == token)
        {
            Require(cancelled.IsCanceled && records[^1].CodeKind == ValioSignalRCode.Cancelled &&
                records[^1].OutcomeKind == ValioSignalROutcome.Cancelled, "Cancellation must retain its task state and token.");
        }

        using (var unsampled = new Activity("framework.unsampled").Start())
        {
            unsampled.IsAllDataRequested = false;
            var before = spans.Count;
            var connecting = filter.OnConnectedAsync(lifetime, _ => Task.FromCanceled(token));
            try
            {
                await connecting;
                throw new InvalidOperationException("The connected callback ignored cancellation.");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == token)
            {
                Require(connecting.IsCanceled && records[^1] is { Stage: "connection", Code: "cancelled" },
                    "The lifecycle callback must preserve caller cancellation.");
            }
            Require(Activity.Current == unsampled && !unsampled.Events.Any() && spans.Count == before,
                "The filter must respect the host's decision to skip activity data.");
        }

        var empty = await filter.InvokeMethodAsync(unknown, _ => ValueTask.FromResult<object?>(null));
        Require(empty is null && records[^1].Member is null && records[^2].Member is null,
            "An undeclared method must still run without exporting its name.");
        await officeFilter.InvokeMethodAsync(ping, context => filter.InvokeMethodAsync(context, _ => ValueTask.FromResult<object?>(null)));
        Require(records.Count(item => item.Hub == "Office") == 2 && records[^1].Member == "Ping",
            "A different hub must report its own operation once.");

        await filter.OnDisconnectedAsync(lifetime, null, (context, reason) =>
        {
            calls++;
            Require(ReferenceEquals(context, lifetime) && reason is null, "Normal disconnection must preserve a null reason.");
            return Task.CompletedTask;
        });
        Require(calls == 3 && records[^2].Code == "disconnecting" && records[^1].Code == "disconnected",
            "Normal disconnection must have exactly one start and completion.");
        await filter.OnDisconnectedAsync(lifetime, failure, (context, reason) =>
            officeFilter.OnDisconnectedAsync(context, reason, (inner, cause) =>
            {
                calls++;
                Require(ReferenceEquals(inner, lifetime) && ReferenceEquals(cause, failure), "Disconnect must preserve its reason.");
                return Task.CompletedTask;
            }));
        Require(calls == 4 && records[^1].Code == "connection_lost", "A transport closure must be distinguished from handler failure.");
        await Expect(denied, () => filter.OnDisconnectedAsync(lifetime, failure, (_, _) => throw denied));
        Require(records[^1].Code == "disconnect_failed", "The disconnected handler's failure must propagate unchanged.");

        var completed = records.Where(item => item.OutcomeKind != ValioSignalROutcome.Started).ToArray();
        Require(completed.Length == 13 && records.Count == 2 * completed.Length &&
            records.All(item => item is { Attempt: 1, Status: null }), "Each server operation must have two safe observations.");
        if (telemetry)
        {
            Require(spans.Count == completed.Length - 2 && spans.All(item => item.Kind == ActivityKind.Server) &&
                spans.Any(item => item.Status == ActivityStatusCode.Error && Equals(item.GetTagItem("error.type"), "hub_error")) &&
                spans.Any(item => Equals(item.GetTagItem("valio.signalr.hub"), "Office")),
                "Fallback spans must cover only operations without a host activity.");
            Require(instruments.Count == 2 && instruments.Any(item => item is { Name: "valio.signalr.server.operations", Unit: "{operation}" }) &&
                instruments.Any(item => item is { Name: "valio.signalr.server.operation.duration", Unit: "s" }),
                "The two hub types must share the same meter and instruments.");
            Require(counts.Count == completed.Length && counts.All(value => value == 1) &&
                seconds.SequenceEqual(completed.Select(item => item.Duration.TotalSeconds)) &&
                dimensions.All(tags => tags.Length == 3 && tags.All(tag =>
                    tag.Key is "valio.signalr.hub" or "valio.signalr.stage" or "valio.signalr.code")),
                "Every terminal operation must yield one counter and one duration in seconds even when a listener fails.");
        }
        else
            Require(spans.Count == 0 && instruments.Count == 0, "Callback-only generation must not publish telemetry.");

        var exported = JsonSerializer.Serialize(new
        {
            records, dimensions,
            Events = parent.Events.Select(item => new { item.Name, Tags = item.Tags.ToArray() }),
            Spans = spans.Select(item => new { item.DisplayName, item.StatusDescription, Tags = item.TagObjects.ToArray() })
        });
        Require(!exported.Contains("private-", StringComparison.OrdinalIgnoreCase) &&
            !exported.Contains(nameof(SupportHub.PrivateOperation), StringComparison.Ordinal),
            "No caller data, payload, result, exception message or undeclared method may reach observers.");
        Console.WriteLine("Server-only SignalR diagnostics passed.");
        """;

    /// <summary>Supplies two app-owned hub implementations, private caller information and assertions for the probe.</summary>
    private const string ServerTypes = """
        /// <summary>Implements the support contract with an additional application method.</summary>
        public sealed class SupportHub : SupportHubBase
        {
            /// <inheritdoc />
            public override Task Publish(string body) => Task.CompletedTask;

            /// <summary>Represents a method that was never included in the exported contract.</summary>
            /// <returns>The application's completion.</returns>
            public Task PrivateOperation() => Task.CompletedTask;
        }

        /// <summary>Implements a separate hub contract sharing the same diagnostics runtime.</summary>
        public sealed class OfficeHub : OfficeHubBase
        {
            /// <inheritdoc />
            public override Task Ping() => Task.CompletedTask;
        }

        /// <summary>Supplies synthetic private caller data to detect inadvertent telemetry exposure.</summary>
        public sealed class ProbeCaller : HubCallerContext
        {
            /// <inheritdoc />
            public override string ConnectionId => "private-connection";

            /// <inheritdoc />
            public override string? UserIdentifier => "private-user";

            /// <inheritdoc />
            public override ClaimsPrincipal? User => null;

            /// <inheritdoc />
            public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();

            /// <inheritdoc />
            public override IFeatureCollection Features { get; } = new FeatureCollection();

            /// <inheritdoc />
            public override CancellationToken ConnectionAborted => CancellationToken.None;

            /// <inheritdoc />
            public override void Abort() { }
        }

        /// <summary>Asserts the public server boundary and the identity of propagated exceptions.</summary>
        internal static class ServerChecks
        {
            /// <summary>Requires a server invariant to hold.</summary>
            /// <param name="condition">The invariant.</param>
            /// <param name="message">The failure description.</param>
            /// <exception cref="InvalidOperationException">The invariant failed.</exception>
            internal static void Require(bool condition, string message)
            {
                if (!condition) throw new InvalidOperationException(message);
            }

            /// <summary>Checks that an operation preserves the original application exception.</summary>
            /// <param name="expected">The exact object thrown by the continuation.</param>
            /// <param name="invoke">The pipeline to invoke.</param>
            /// <returns>The completion of the assertion.</returns>
            /// <exception cref="InvalidOperationException">The operation did not propagate the original failure.</exception>
            internal static async Task Expect(Exception expected, Func<Task> invoke)
            {
                try { await invoke(); }
                catch (Exception actual) when (ReferenceEquals(actual, expected)) { return; }
                throw new InvalidOperationException("The server operation swallowed an exception.");
            }
        }
        """;
}
