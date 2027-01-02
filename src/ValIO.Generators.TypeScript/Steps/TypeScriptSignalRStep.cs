using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Emits typed invocations and subscriptions over an existing JavaScript SignalR connection.</summary>
/// <param name="naming">The converter used to locate generated model modules.</param>
/// <param name="nodeRenderers">The node renderers registered for this language pipeline.</param>
internal sealed class TypeScriptSignalRStep(INamingConverter naming, IEnumerable<ITypeScriptNodeRenderer> nodeRenderers)
    : ICodeGenerationStep
{
    /// <summary>Renders the complete client module with the profile's language syntax.</summary>
    private readonly TypeScriptAstRenderer _renderer = new(nodeRenderers);

    /// <inheritdoc />
    public string Name => "typescript-signalr";

    /// <inheritdoc />
    public int Order => 65;

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context) =>
        context.Configuration.GenerateClients && context.IrDocument.SignalRHubs.Count > 0;

    /// <inheritdoc />
    public async Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        if (context.PluginOptions is TypeScriptGenerationOptions { UsesSignalRDiagnostics: true } options)
            await EmitObservationRuntime(context, options, ct);

        var builder = new TypeScriptSignalRAstBuilder(naming);
        foreach (var hub in context.IrDocument.SignalRHubs)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = naming.ToCamelCase(hub.Name) + "SignalR";
            var module = builder.Build(context, hub);
            TypeScriptModuleFiles.Emit(context, $"signalr/{fileName}.ts", module, _renderer.Render);
        }

    }

    /// <summary>Emits one shared runtime per SDK and imports optional peers only for selected integrations.</summary>
    /// <param name="context">Output files and barrel metadata for this generator run.</param>
    /// <param name="options">Resolved opt-in settings for the TypeScript profile.</param>
    /// <param name="ct">Cancels resource reads before the next generated file.</param>
    /// <returns>A task completed when all selected modules have been registered.</returns>
    /// <exception cref="InvalidOperationException">A selected framework has no SignalR binding.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels reading an embedded module.</exception>
    private static async Task EmitObservationRuntime(GenerationContext context, TypeScriptGenerationOptions options, CancellationToken ct)
    {
        await EmitRuntime(context, "observation", [], ct);
        await EmitRuntime(context, "lifecycle", [], ct);
        await EmitRuntime(context, "protocol", [], ct);
        await EmitRuntime(context, "contract", [], ct);
        await EmitRuntime(context, "diagnostics", [
            new("ValioSignalRDiagnostics", false), new("ValioSignalRError", false), new("ValioSignalRInvalidEventError", false),
            new("ValioSignalRCode", true), new("ValioSignalRDiagnostic", true), new("ValioSignalROperation", true),
            new("ValioSignalROptions", true), new("ValioSignalRSnapshot", true), new("ValioSignalRSpan", true),
            new("ValioSignalRStage", true), new("ValioSignalRState", true), new("ValioSignalRTelemetry", true),
        ], ct);
        if (options.SignalROpenTelemetry)
            await EmitRuntime(context, "telemetry", [new("createValioSignalRTelemetry", false)], ct);
        foreach (var adapter in options.SignalRFrameworks.Distinct(StringComparer.Ordinal))
        {
            if (!TypeScriptSignalRFrameworks.Bindings.TryGetValue(adapter, out var binding))
                throw new InvalidOperationException($"Unknown SignalR binding '{adapter}'.");
            List<TypeScriptModuleFiles.Symbol> exports = [new(binding, false)];
            if (adapter == "react")
                exports.Add(new("useValioSignalRSelector", false));
            await EmitRuntime(context, adapter, exports, ct);
        }
    }

    /// <summary>Reads a fixed embedded implementation and registers only its public exports.</summary>
    /// <param name="context">Generation state for the current SDK.</param>
    /// <param name="suffix">Bundled SignalR component identifier.</param>
    /// <param name="exports">Names exposed by the optional barrel module.</param>
    /// <param name="ct">Cancellation token for the embedded source read.</param>
    /// <returns>A task completed when the module has been emitted.</returns>
    private static async Task EmitRuntime(GenerationContext context, string suffix,
        IReadOnlyList<TypeScriptModuleFiles.Symbol> exports, CancellationToken ct)
    {
        var file = $"signalr-{suffix}.ts";
        var source = await ZodSchemasStep.ReadRuntimeAsync(file, ct);
        TypeScriptModuleFiles.EmitSource(context, $"runtime/{file}", source, exports);
    }
}
