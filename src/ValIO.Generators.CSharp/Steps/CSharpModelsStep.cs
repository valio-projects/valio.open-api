using ValIO.Core.Interfaces;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Steps;

/// <summary>
/// Generates C# model files in the document context's canonical dependency order.
/// </summary>
public sealed class CSharpModelsStep : ICodeGenerationStep
{
    /// <summary>Converts schema identifiers to C# names.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Renders this pipeline's declarations without sharing buffers with other pipelines.</summary>
    private readonly ICSharpAstRenderer _renderer;

    /// <inheritdoc />
    public string Name => "csharp-models";
    /// <inheritdoc />
    public int Order => 10;

    /// <summary>Initializes model generation with pipeline-owned services.</summary>
    /// <param name="namingConverter">The C# identifier converter.</param>
    /// <param name="renderer">The renderer owned by this pipeline.</param>
    public CSharpModelsStep(INamingConverter namingConverter, ICSharpAstRenderer renderer)
    {
        _namingConverter = namingConverter;
        _renderer = renderer;
    }

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context)
        => context.Configuration.GenerateModels && context.IrDocument.Models.Count > 0;

    /// <inheritdoc/>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as CSharpGenerationOptions;
        var ns = opts?.Namespace ?? context.Configuration.Namespace ?? "Generated";
        var document = CSharpObjectIntersections.GetDocument(context, _namingConverter);
        if (opts?.GenerateValidationAttributes == true && document.ModelsInDependencyOrder.Any(model =>
            model.Properties.Any(CSharpAstBuilder.HasStringValidation)))
        {
            if (document.KnownTypeNames.Contains("OpenApiString") || document.KnownTypeNames.Contains("OpenApiStringAttribute"))
                throw new InvalidOperationException("A C# schema name conflicts with the generated OpenAPI string validation attribute.");
            context.GeneratedFiles.Add(new GeneratedFile("Models/OpenApiStringAttribute.cs",
                CSharpRuntimeSource.Render("OpenApiStringAttribute.cs", ns)));
        }
        var builder = new CSharpAstBuilder(_namingConverter, document, opts)
        {
            UsePascalCaseProperties = context.Configuration.NamingConvention.Properties == NamingConvention.PascalCase,
            EmitClientValidationRules = context.Configuration.GenerateClients && context.IrDocument.Clients.Count > 0
        };

        foreach (var model in document.ModelsInDependencyOrder)
        {
            if (opts?.ExternalTypes.ContainsKey(model.Name) != true)
                AddModelFile(context, builder, model, ns);
        }

        if (builder.UsesJsonPrimitive)
            AddJsonPrimitive(context, ns);

        if (CSharpClientStep.HasMultipartOperations(context))
            CSharpClientStep.AddMultipartFileType(context, ns);

        return Task.CompletedTask;
    }

    /// <summary>Includes the checked primitive representation once for standalone models or HTTP clients.</summary>
    /// <param name="context">The current generation request and shared output collection.</param>
    /// <param name="ns">The generated contract namespace.</param>
    /// <exception cref="InvalidOperationException">A model or enum occupies the converter's generated name.</exception>
    internal static void AddJsonPrimitive(GenerationContext context, string ns)
    {
        const string path = "Models/ValioJsonPrimitive.cs";
        if (context.DocumentContext.KnownTypeNames.Any(name => name is "ValioJsonPrimitive" or "ValioJsonPrimitiveConverter"))
            throw new InvalidOperationException("A C# schema name conflicts with the generated JSON primitive converter.");
        if (!context.GeneratedFiles.Any(file => file.RelativePath == path))
            context.GeneratedFiles.Add(new GeneratedFile(path, CSharpRuntimeSource.Render("ValioJsonPrimitive.cs", ns)));
    }

    /// <summary>Renders one model into the request-owned output collection.</summary>
    /// <param name="context">The request receiving generated files.</param>
    /// <param name="builder">The builder sharing the document context.</param>
    /// <param name="model">The model to render.</param>
    /// <param name="ns">The generated namespace.</param>
    private void AddModelFile(GenerationContext context, CSharpAstBuilder builder,
        ValIO.Core.IR.IrModel model, string ns)
    {
        var compilationUnit = builder.BuildCompilationUnit(model, ns);
        var content = _renderer.Render(compilationUnit);
        var relativePath = $"Models/{model.OriginalName}.cs";
        context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));
    }
}
