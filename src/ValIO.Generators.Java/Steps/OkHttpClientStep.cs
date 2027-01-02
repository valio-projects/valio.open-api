using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.Java.Ast.Builders;
using ValIO.Generators.Java.Ast.Nodes;
using ValIO.Generators.Java.Ast.Renderers;
using ValIO.Generators.Java.Options;

namespace ValIO.Generators.Java.Steps;

/// <summary>
/// Generates an OkHttp client per operation group and optional shared artifacts.
/// </summary>
public sealed class OkHttpClientStep : ICodeGenerationStep
{
    /// <summary>Converts operation and parameter names to Java identifiers.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Renders client declarations and the configured API package.</summary>
    private readonly IJavaAstRenderer _renderer;
    /// <summary>Maps request and response types to Java declarations.</summary>
    private readonly JavaIrTypeMapper _typeMapper;

    /// <inheritdoc/>
    public string Name => "java-okhttp-client";
    /// <inheritdoc/>
    public int Order => 40;

    /// <summary>Creates a step for the Java OkHttp transport.</summary>
    /// <param name="namingConverter">The naming service shared by generated Java types.</param>
    /// <param name="renderer">The Java source renderer.</param>
    /// <param name="typeMapper">The Java type mapper.</param>
    public OkHttpClientStep(INamingConverter namingConverter, IJavaAstRenderer renderer, JavaIrTypeMapper typeMapper)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
        _typeMapper = typeMapper;
    }

    /// <inheritdoc/>
    public bool ShouldExecute(GenerationContext context)
    {
        if (!context.Configuration.GenerateClients) return false;
        if (context.IrDocument.Clients.Count == 0) return false;
        var opts = context.PluginOptions as JavaGenerationOptions;
        return opts == null || string.Equals(opts.UseHttpClient, JavaOptionIds.HttpClient.OkHttp, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">An enabled runtime or build artifact is missing from the package.</exception>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as JavaGenerationOptions ?? new JavaGenerationOptions();
        var builder = new OkHttpClientAstBuilder(_namingConverter, _typeMapper);

        foreach (var client in context.IrDocument.Clients)
        {
            var sourceFile = builder.BuildSourceFile(client, opts.Package, opts.TransportDiagnostics);
            var content = _renderer.Render(sourceFile);
            var className = string.IsNullOrWhiteSpace(client.Name) ? "ApiClient" : client.Name;
            var fileName = className.EndsWith("Api", StringComparison.OrdinalIgnoreCase) ? className : className + "Api";
            var relativePath = $"api/{fileName}.java";
            context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));
        }

        if (opts.TransportDiagnostics)
        {
            var header = _renderer.Render(new JavaSourceFileNode(package: OkHttpClientAstBuilder.ApiPackage(opts.Package)));
            context.GeneratedFiles.Add(new GeneratedFile("api/ValioCallDiagnostic.java",
                header + SourceResource.Read(typeof(OkHttpClientStep).Assembly, "ValIO.Resources.ValioCallDiagnostic.java")));
            context.GeneratedFiles.Add(new GeneratedFile("api/ValioCallException.java",
                header + SourceResource.Read(typeof(OkHttpClientStep).Assembly, "ValIO.Resources.ValioCallException.java")));
        }

        if (opts.GenerateBuildFiles)
        {
            context.GeneratedFiles.Add(new GeneratedFile("build.gradle.kts",
                SourceResource.Read(typeof(OkHttpClientStep).Assembly, "ValIO.Resources.build.gradle.kts")));
            context.GeneratedFiles.Add(new GeneratedFile("gradle.properties",
                SourceResource.Read(typeof(OkHttpClientStep).Assembly, "ValIO.Resources.gradle.properties")));
        }

        return Task.CompletedTask;
    }
}
