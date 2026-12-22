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
            .Any(operation => TypeScriptResponseParsing.Enabled(operation, options));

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
    }
}
