using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Zod.Ast.Builders;
using ValIO.Generators.TypeScript.Zod.Ast.Nodes;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Builds per-hub wire checks using the same schema expressions as HTTP validators.</summary>
/// <param name="naming">The naming policy shared with generated model and enum modules.</param>
internal sealed class TypeScriptSignalRValidationBuilder(INamingConverter naming)
{
    /// <summary>Creates ordered argument and event schemas and a result schema for each non-void method.</summary>
    /// <param name="context">The active generation with the selected Zod version and wire options.</param>
    /// <param name="hub">The hub whose callable wire signatures define the checks.</param>
    /// <param name="imports">The hub module imports to extend with the referenced runtime values.</param>
    /// <returns>The three lookup tables consumed by the SignalR validation runtime.</returns>
    /// <exception cref="InvalidOperationException">The validation library does not support SignalR checks.</exception>
    internal ObjectLiteralExpressionNode Build(GenerationContext context, IrSignalRHub hub, List<ImportNode> imports)
    {
        if (context.PluginOptions is not TypeScriptGenerationOptions { ValidationLibrary: "zod3" or "zod4" } options)
            throw new InvalidOperationException("SignalR validation requires Zod 3 or Zod 4.");

        var types = new TypeScriptAstBuilder(context.DocumentContext, naming, options);
        var schemas = new ZodAstBuilder(context.DocumentContext, naming, types.BuildType,
            uuidFormat: options.UuidFormat, exactJsonNumbers: options.ExactJsonNumbers,
            detailedValidation: options.DetailedValidation) { AllowLocalTime = options.UsesCalendarAdapter };
        var results = hub.Methods.Where(method => method.Result is not null)
            .Select(method => new PropertyAssignmentNode(new(method.Name), schemas.BuildZodSchemaFromIrType(method.Result!)));
        var checks = new ObjectLiteralExpressionNode([
            new(new("arguments"), Parameters(hub.Methods, schemas)),
            new(new("results"), new ObjectLiteralExpressionNode(results.ToArray(), preferMultilineFormat: true)),
            new(new("events"), Parameters(hub.Events, schemas))
        ], preferMultilineFormat: true);

        foreach (var symbol in References(checks).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (symbol == "z")
                imports.Add(new ImportNode([new(symbol)], options.ValidationLibrary == "zod4" ? "zod/v4" : "zod"));
            else if (symbol == TypeScriptExactJson.RuntimeName)
                imports.Add(TypeScriptExactJson.Import());
            else
                imports.Add(ModelImport(context, symbol));
        }
        return checks;
    }

    /// <summary>Preserves the positional contract, including an empty array for zero-argument calls.</summary>
    /// <param name="calls">Methods or events in declaration order.</param>
    /// <param name="schemas">The configured wire schema builder.</param>
    /// <returns>A table of positional schema arrays keyed by their exact SignalR names.</returns>
    private static ObjectLiteralExpressionNode Parameters(IEnumerable<IrSignalRCall> calls, ZodAstBuilder schemas) =>
        new(calls.Select(call => new PropertyAssignmentNode(new(call.Name), new ArrayLiteralExpressionNode(
            call.Parameters.Select(parameter => schemas.BuildZodSchemaFromIrType(parameter.Type)).ToArray())))
            .ToArray(), preferMultilineFormat: true);

    /// <summary>Finds explicit identifiers and the implicit Zod factories emitted for structural schema nodes.</summary>
    /// <param name="node">The current subtree of the generated checks.</param>
    /// <returns>Runtime references, excluding type names and the shared predicates bound by the module emitter.</returns>
    private static IEnumerable<string> References(AstNode node)
    {
        switch (node)
        {
            case IdentifierExpressionNode expression when expression.Identifier.Name is
                "z" or TypeScriptExactJson.RuntimeName or TypeScriptOptionIds.UuidFormat.RegexConstName:
                yield return expression.Identifier.Name;
                break;
            case ZodPrimitiveSchemaNode { SchemaReference: { } reference } named:
                yield return reference;
                if (named.IsLazy)
                    yield return "z";
                break;
            case ZodSchemaNode and not (ZodExpressionSchemaNode or ZodEffectsNode):
                yield return "z";
                break;
        }
        foreach (var child in node.Children)
            foreach (var symbol in References(child))
                yield return symbol;
    }

    /// <summary>Resolves model schema and shared UUID imports relative to the generated hub directory.</summary>
    /// <param name="context">The document indexes and model layout for this generation.</param>
    /// <param name="symbol">An exported schema identifier or the shared UUID expression.</param>
    /// <returns>A value import located beside the wire model, independently of type naming affixes.</returns>
    private ImportNode ModelImport(GenerationContext context, string symbol)
    {
        var layout = context.Configuration.FileOrganization;
        var module = TypeScriptOptionIds.UuidFormat.ConstFileName;
        if (symbol != TypeScriptOptionIds.UuidFormat.RegexConstName)
        {
            var typeName = symbol[..^"Schema".Length];
            var file = naming.ToCamelCase(OriginalNameMap.GetTypeOriginalName(context.DocumentContext, typeName));
            module = layout.SeparateModels ? $"{file}/{file}.schema" : $"{file}.schema";
        }
        var directory = (layout.ModelsPath ?? "models").Replace('\\', '/');
        var path = Path.GetRelativePath("signalr", $"{directory}/{module}").Replace('\\', '/');
        return new ImportNode([new(symbol)], path.StartsWith('.') ? path : "./" + path);
    }
}
