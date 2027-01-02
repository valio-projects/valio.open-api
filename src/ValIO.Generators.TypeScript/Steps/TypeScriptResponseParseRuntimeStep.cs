using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Emits the shared parse policy and optional diagnostic observer for the selected HTTP clients.</summary>
internal sealed class TypeScriptResponseParseRuntimeStep : ICodeGenerationStep
{
    /// <inheritdoc />
    public string Name => "typescript-response-parse-runtime";

    /// <inheritdoc />
    public int Order => 34;

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context)
    {
        if (!context.Configuration.GenerateClients || context.PluginOptions is not TypeScriptGenerationOptions options)
            return false;
        var operations = context.IrDocument.Clients.SelectMany(client => client.Operations);
        if (options.Transports.Any(options.UsesTransportDiagnostics))
            return operations.Any();
        var hasParser = options.Transports.Any(transport => transport is "axios" or "fetch" or "nextjs"
            || options.DetailedValidation && transport == "solid");
        return hasParser && operations.Any(operation => TypeScriptResponseParsing.Enabled(operation, options));
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var parser = await ZodSchemasStep.ReadRuntimeAsync("response-parse-error.ts", ct);
        TypeScriptModuleFiles.EmitSource(context, TypeScriptResponseParsing.ModulePath + ".ts", parser, [
            new("ValioResponseParseError", IsType: false), new("ValioResponseParseContext", IsType: true),
            new("ValioResponseParseDecision", IsType: true), new("ValioResponseParseOptions", IsType: true)
        ]);
        if (context.PluginOptions is not TypeScriptGenerationOptions options ||
            !options.Transports.Any(options.UsesTransportDiagnostics))
            return;

        var common = await ZodSchemasStep.ReadRuntimeAsync("call-diagnostics.ts", ct);
        if (options.TransportOpenTelemetry)
        {
            var telemetry = await ZodSchemasStep.ReadRuntimeAsync("http-telemetry.ts", ct);
            TypeScriptModuleFiles.EmitSource(context, "runtime/http-telemetry.ts", telemetry, [
                new("createValioHttpTelemetry", IsType: false), new("defaultValioHttpObserver", IsType: false),
                new("ValioHttpTelemetryOptions", IsType: true), new("ValioHttpLogEvent", IsType: true)
            ]);
        }

        var source = BindDefaultObserver(common, options.TransportOpenTelemetry);
        TypeScriptModuleFiles.EmitSource(context, TypeScriptCallDiagnostics.ModulePath + ".ts", source, [
            new("ValioCallError", IsType: false), new("ValioCallDiagnostic", IsType: true),
            new("ValioCallOptions", IsType: true), new("ValioCallFailure", IsType: true),
            new("ValioTransport", IsType: true), new("valioRetryAfterSeconds", IsType: false)
        ]);

        if (options.Transports.Contains(TypeScriptOptionIds.Transport.Axios))
        {
            var axios = await ZodSchemasStep.ReadRuntimeAsync("axios-diagnostics.ts", ct);
            TypeScriptModuleFiles.EmitSource(context, TypeScriptResponseParsing.AxiosDiagnosticsModule + ".ts", axios, []);
        }
    }

    /// <summary>Binds the shared default observer at generation time without a mutable registry or a conditional peer import.</summary>
    /// <param name="runtime">The unmodified diagnostic runtime shared by every HTTP transport.</param>
    /// <param name="enabled">Whether the application requested the OpenTelemetry adapter.</param>
    /// <returns>The runtime with an optional peer import or a private undefined fallback after its declarations.</returns>
    private static string BindDefaultObserver(string runtime, bool enabled)
    {
        var observer = new IdentifierNode("defaultValioHttpObserver");
        var renderer = new TypeScriptAstRenderer();
        if (enabled)
        {
            var import = new ImportNode([observer], "./http-telemetry", ImportKind.Named);
            return renderer.Render(new SourceFileNode(imports: [import])) + runtime;
        }

        var fallback = new VariableDeclarationNode(observer, initializer: new IdentifierExpressionNode(new("undefined")));
        return runtime + "\n" + renderer.Render(new SourceFileNode(declarations: [fallback]));
    }
}
