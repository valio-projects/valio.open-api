using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Zod.Ast.Nodes;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>Shares the open JSON value contract across detailed Zod 3 and 4 schemas.</summary>
internal static class ZodJsonValue
{
    /// <summary>Path to the generated type and runtime predicate.</summary>
    internal const string Module = "runtime/json-value";

    /// <summary>Checks whether the profile uses the JSON-safe Zod schemas.</summary>
    /// <param name="options">The selected TypeScript options.</param>
    /// <returns>True when detailed validation and a Zod library are both selected.</returns>
    internal static bool Enabled(TypeScriptGenerationOptions? options) =>
        options is { DetailedValidation: true, ValidationLibrary: "zod3" or "zod4" };

    /// <summary>Distinguishes an unconstrained schema from an empty object-only schema.</summary>
    /// <param name="model">The named model carrying the original wire contract.</param>
    /// <returns>True if the component admits arbitrary JSON values, including null.</returns>
    internal static bool IsUnconstrained(IrModel model) =>
        model.ScalarType == null && model.Composition == null && model.Properties.Count == 0 &&
        model.OriginalSchema is { Type: null, AdditionalPropertiesAllowed: true, AdditionalProperties: null } schema &&
        schema.Required is not { Count: > 0 };

    /// <summary>Creates a Zod schema that rejects undefined even for required untyped fields in Zod 3.</summary>
    /// <returns>The typed, non-transforming validation expression.</returns>
    internal static ZodExpressionSchemaNode Schema() => new(new CallExpressionNode(Member(Id("z"), "custom"),
        [Id("isValioJsonValue")], genericTypeArgument: new SimpleTypeNode(new("ValioJsonValue"))));

    /// <summary>Adds only the relative imports referenced by this schema, model or inline parser.</summary>
    /// <param name="file">The complete module tree.</param>
    /// <param name="path">The actual emitted module path.</param>
    /// <returns>The module with its JSON bindings when needed.</returns>
    internal static SourceFileNode Bind(SourceFileNode file, string path)
    {
        var runtime = TypeScriptIdentifierUsage.References(file, "isValioJsonValue");
        if (!runtime && !file.Declarations.OfType<TypeAliasDeclarationNode>()
            .Any(alias => alias.Type is SimpleTypeNode { Name.Name: "ValioJsonValue" }))
            return file;
        var module = Path.GetRelativePath(Path.GetDirectoryName(path)!, Module).Replace('\\', '/');
        if (!module.StartsWith('.'))
            module = "./" + module;
        var imports = file.Imports.ToList();
        if (runtime)
            imports.Add(new ImportNode([new("isValioJsonValue")], module));
        imports.Add(new ImportNode([new("ValioJsonValue")], module, isTypeOnly: true));
        return new SourceFileNode(imports, file.Exports, file.Declarations, file.Metadata, file.FileDocumentation);
    }
}
