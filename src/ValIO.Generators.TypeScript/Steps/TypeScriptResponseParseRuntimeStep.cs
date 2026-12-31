using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Emits one shared parse policy for the selected HTTP clients.</summary>
internal sealed class TypeScriptResponseParseRuntimeStep : ICodeGenerationStep
{
    /// <inheritdoc />
    public string Name => "typescript-response-parse-runtime";

    /// <inheritdoc />
    public int Order => 34;

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context) => context.Configuration.GenerateClients &&
        context.PluginOptions is TypeScriptGenerationOptions options &&
        options.Transports.Any(transport => transport is "axios" or "fetch" or "nextjs" || options.DetailedValidation && transport == "solid") &&
        context.IrDocument.Clients.SelectMany(client => client.Operations)
            .Any(operation => TypeScriptResponseParsing.Enabled(operation, options) || HasAxiosDiagnostics(options));

    /// <summary>Requires both the diagnostic option and an emitted Axios client.</summary>
    /// <param name="options">The resolved transport settings.</param>
    /// <returns>Whether to emit the Axios-specific runtime alongside the parser.</returns>
    private static bool HasAxiosDiagnostics(TypeScriptGenerationOptions options) =>
        options.AxiosDiagnostics && options.Transports.Contains(TypeScriptOptionIds.Transport.Axios);

    /// <inheritdoc />
    public async Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        using var resource = typeof(TypeScriptResponseParseRuntimeStep).Assembly
            .GetManifestResourceStream("ValIO.TypeScript.response-parse-error.ts")
            ?? throw new InvalidOperationException("The TypeScript response parse runtime is missing.");
        using var reader = new StreamReader(resource);
        var source = await reader.ReadToEndAsync(ct);
        TypeScriptModuleFiles.EmitSource(context, TypeScriptResponseParsing.ModulePath + ".ts", source, [
            new("ValioResponseParseError", IsType: false), new("ValioResponseParseContext", IsType: true),
            new("ValioResponseParseDecision", IsType: true), new("ValioResponseParseOptions", IsType: true)
        ]);
        if (context.PluginOptions is not TypeScriptGenerationOptions options || !HasAxiosDiagnostics(options))
            return;

        using var diagnostics = typeof(TypeScriptResponseParseRuntimeStep).Assembly
            .GetManifestResourceStream("ValIO.TypeScript.axios-diagnostics.ts")
            ?? throw new InvalidOperationException("The TypeScript Axios diagnostics runtime is missing.");
        using var diagnosticsReader = new StreamReader(diagnostics);
        TypeScriptModuleFiles.EmitSource(context, TypeScriptResponseParsing.AxiosDiagnosticsModule + ".ts",
            await diagnosticsReader.ReadToEndAsync(ct), [
                new("ValioCallError", IsType: false), new("ValioCallDiagnostic", IsType: true),
                new("ValioCallOptions", IsType: true), new("ValioCallFailure", IsType: true)
            ]);
    }
}
