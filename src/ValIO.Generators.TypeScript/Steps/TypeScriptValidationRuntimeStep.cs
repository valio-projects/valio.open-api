using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Emits one shared validation runtime and the schema-owned field vocabulary for diagnostic paths.</summary>
internal sealed class TypeScriptValidationRuntimeStep : ICodeGenerationStep
{
    /// <inheritdoc />
    public string Name => "typescript-validation-runtime";

    /// <inheritdoc />
    public int Order => 35;

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context) => context.Configuration.GenerateClients &&
        context.PluginOptions is TypeScriptGenerationOptions { DetailedValidation: true } &&
        context.IrDocument.Clients.Any(client => client.Operations.Count > 0);

    /// <inheritdoc />
    public async Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var fields = context.IrDocument.Models.SelectMany(model => model.Properties.Select(property => property.Name))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => (ExpressionNode)new LiteralExpressionNode(name, LiteralKind.String)).ToArray();
        var vocabulary = new SourceFileNode(declarations: [
            new VariableDeclarationNode(new IdentifierNode("valioValidationFields"), VariableDeclarationKind.Const,
                initializer: new ArrayLiteralExpressionNode(fields), isExported: true)
        ], fileDocumentation: TypeScriptDoc.FileHeader("validation-fields.ts", "runtime/validation-fields",
            "Schema fields allowed in structured diagnostic paths."));
        context.GeneratedFiles.Add(new GeneratedFile("runtime/validation-fields.ts", new TypeScriptAstRenderer().Render(vocabulary)));

        using var resource = typeof(TypeScriptValidationRuntimeStep).Assembly.GetManifestResourceStream("ValIO.TypeScript.validation.ts")
            ?? throw new InvalidOperationException("The TypeScript validation runtime is missing.");
        using var reader = new StreamReader(resource);
        TypeScriptModuleFiles.EmitSource(context, TypeScriptClientValidation.ModulePath + ".ts", await reader.ReadToEndAsync(ct), [
            new("ValioValidationError", false), new("ValioValidationIssue", true), new("ValioValidationStage", true),
            new("getValioValidationValue", false)
        ]);
    }
}
