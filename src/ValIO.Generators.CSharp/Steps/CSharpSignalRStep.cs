using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Steps;

/// <summary>Generates C# contracts and adapters around the official SignalR runtime.</summary>
/// <param name="namingConverter">The naming policy shared with the model writer.</param>
/// <param name="renderer">The pipeline-owned C# compilation unit renderer.</param>
internal sealed class CSharpSignalRStep(INamingConverter namingConverter, ICSharpAstRenderer renderer) : ICodeGenerationStep
{
    /// <inheritdoc />
    public string Name => "csharp-signalr";

    /// <inheritdoc />
    public int Order => 40;

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context) => context.IrDocument.SignalRHubs.Count > 0 &&
        (context.Configuration.GenerateClients || context.PluginOptions is CSharpGenerationOptions { GenerateSignalRHubs: true });

    /// <inheritdoc />
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var options = context.PluginOptions as CSharpGenerationOptions;
        var ns = options?.Namespace ?? context.Configuration.Namespace ?? "Generated";
        var document = CSharpObjectIntersections.GetDocument(context, namingConverter);
        var occupied = new HashSet<string>(document.KnownTypeNames, StringComparer.Ordinal);
        if (context.Configuration.GenerateClients && document.Document.Clients.Count > 0)
        {
            var httpBuilder = new CSharpAstBuilder(namingConverter, document, options);
            foreach (var client in document.Document.Clients)
            {
                var name = httpBuilder.ResolveClientName(client);
                occupied.Add(name);
                if (options?.GenerateInterfaces == true)
                    occupied.Add("I" + name);
            }
        }

        var clients = context.Configuration.GenerateClients;
        var servers = options?.GenerateSignalRHubs == true;
        var observed = options?.SignalRDiagnostics == true && (clients || servers);
        var runtimeSources = new List<string>();
        if (observed && document.Document.SignalRHubs.Count > 0)
        {
            var firstHub = document.Document.SignalRHubs[0];
            foreach (var typeName in new[] { "ValioSignalRDiagnostic", "ValioSignalRStage", "ValioSignalRCode", "ValioSignalROutcome" })
                ReserveType(occupied, firstHub, typeName);
            runtimeSources.Add("ValioSignalRDiagnostics.cs");
            if (clients)
            {
                foreach (var typeName in new[] { "ValioSignalRDiagnostics", "ValioSignalRException", "ValioSignalRCanceledException" })
                    ReserveType(occupied, firstHub, typeName);
                runtimeSources.Add("ValioSignalRClientDiagnostics.cs");
                if (options!.SignalROpenTelemetry)
                    runtimeSources.Add("ValioSignalROpenTelemetry.cs");
            }
            if (servers)
            {
                ReserveType(occupied, firstHub, "ValioSignalRHubFilter");
                ReserveType(occupied, firstHub, "ValioSignalRServerDiagnostics");
                runtimeSources.Add("ValioSignalRHubFilter.cs");
                if (options!.SignalROpenTelemetry)
                    runtimeSources.Add("ValioSignalRServerOpenTelemetry.cs");
            }
        }

        foreach (var hub in document.Document.SignalRHubs)
        {
            if (servers)
            {
                ReserveType(occupied, hub, hub.Name + "HubBase");
                ReserveType(occupied, hub, CSharpSignalRAstBuilder.EventInterfaceName(hub));
                if (observed)
                    ReserveType(occupied, hub, hub.Name + "SignalRHubFilter");
            }
            if (clients)
                ReserveType(occupied, hub, hub.Name + "SignalRClient");
        }

        foreach (var source in runtimeSources)
            context.GeneratedFiles.Add(new GeneratedFile($"SignalR/{source}", CSharpRuntimeSource.Render(source, ns)));

        var builder = new CSharpSignalRAstBuilder(options, occupied);
        foreach (var hub in document.Document.SignalRHubs)
        {
            ct.ThrowIfCancellationRequested();
            if (servers)
            {
                var name = hub.Name + "HubBase";
                context.GeneratedFiles.Add(new GeneratedFile($"SignalR/{name}.cs", renderer.Render(builder.BuildHub(hub, ns, name))));
                if (observed)
                {
                    var filter = hub.Name + "SignalRHubFilter";
                    context.GeneratedFiles.Add(new GeneratedFile($"SignalR/{filter}.cs", renderer.Render(builder.BuildHubFilter(hub, ns, filter))));
                }
            }

            if (clients)
            {
                var name = hub.Name + "SignalRClient";
                context.GeneratedFiles.Add(new GeneratedFile($"SignalR/{name}.cs", renderer.Render(builder.BuildClient(hub, ns, name))));
            }
        }

        if (builder.UsesJsonPrimitive)
            CSharpModelsStep.AddJsonPrimitive(context, ns);

        return Task.CompletedTask;
    }

    /// <summary>Prevents an emitted type from duplicating another declaration in the shared namespace.</summary>
    /// <param name="occupied">The model, enum, HTTP and SignalR types in the namespace.</param>
    /// <param name="hub">The hub that owns the declaration.</param>
    /// <param name="name">The generated declaration name.</param>
    /// <exception cref="InvalidOperationException">The declaration name is already occupied.</exception>
    private static void ReserveType(HashSet<string> occupied, IrSignalRHub hub, string name)
    {
        if (!occupied.Add(name))
            throw new InvalidOperationException($"SignalR hub '{hub.Name}' generates type '{name}', which conflicts with another C# declaration.");
    }
}
