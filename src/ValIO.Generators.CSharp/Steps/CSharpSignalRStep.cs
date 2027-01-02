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
        var builder = new CSharpSignalRAstBuilder(options);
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

        if (context.Configuration.GenerateClients && options?.SignalRDiagnostics == true && document.Document.SignalRHubs.Count > 0)
        {
            foreach (var typeName in new[] { "ValioSignalRDiagnostics", "ValioSignalRDiagnostic", "ValioSignalRException",
                "ValioSignalRCanceledException", "ValioSignalRStage", "ValioSignalRCode", "ValioSignalROutcome" })
                ReserveType(occupied, document.Document.SignalRHubs[0], typeName);

            context.GeneratedFiles.Add(new GeneratedFile("SignalR/ValioSignalRDiagnostics.cs",
                CSharpRuntimeSource.Render("ValioSignalRDiagnostics.cs", ns)));
            if (options.SignalROpenTelemetry)
                context.GeneratedFiles.Add(new GeneratedFile("SignalR/ValioSignalROpenTelemetry.cs",
                    CSharpRuntimeSource.Render("ValioSignalROpenTelemetry.cs", ns)));
        }

        foreach (var hub in document.Document.SignalRHubs)
        {
            ct.ThrowIfCancellationRequested();
            if (options?.GenerateSignalRHubs == true)
            {
                var name = hub.Name + "HubBase";
                ReserveType(occupied, hub, name);
                ReserveType(occupied, hub, CSharpSignalRAstBuilder.EventInterfaceName(hub));
                context.GeneratedFiles.Add(new GeneratedFile($"SignalR/{name}.cs", renderer.Render(builder.BuildHub(hub, ns, name))));
            }

            if (context.Configuration.GenerateClients)
            {
                var name = hub.Name + "SignalRClient";
                ReserveType(occupied, hub, name);
                context.GeneratedFiles.Add(new GeneratedFile($"SignalR/{name}.cs", renderer.Render(builder.BuildClient(hub, ns, name))));
            }
        }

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
