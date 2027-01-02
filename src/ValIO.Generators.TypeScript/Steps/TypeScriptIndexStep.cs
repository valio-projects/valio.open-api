using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Renderers;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Builds the root barrel from the exports recorded by TypeScript module trees.</summary>
public sealed class TypeScriptIndexStep : ICodeGenerationStep
{
    /// <inheritdoc />
    public string Name => "typescript-index";

    /// <inheritdoc />
    public int Order => 70;

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context) => TypeScriptModuleFiles.Exports(context).Count > 0;

    /// <inheritdoc />
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var root = context.Configuration.FileOrganization.ModelsPath ?? "models";
        var modelsPath = root.Replace('\\', '/').TrimEnd('/') + "/";
        var paths = TypeScriptModuleFiles.Exports(context)
            .Where(module => module.Key != "index.ts" && !module.Key.EndsWith("/index.ts", StringComparison.Ordinal))
            .OrderBy(module => !module.Key.StartsWith(modelsPath, StringComparison.Ordinal))
            .ThenBy(module => module.Key, StringComparer.Ordinal).ToArray();
        var shared = SharedNames(paths, modelsPath);
        var claimed = shared.Keys.ToHashSet(StringComparer.Ordinal);
        var declarations = new SortedDictionary<string, IReadOnlyList<ModuleReExportNode>>(StringComparer.Ordinal);
        foreach (var (path, exports) in paths)
        {
            ct.ThrowIfCancellationRequested();
            var module = "./" + path[..^3];
            var fresh = exports.Where(symbol => claimed.Add(symbol.Name)).ToArray();
            if (fresh.Length == exports.Count)
            {
                declarations.Add(path, [new ModuleReExportNode(module)]);
                continue;
            }

            var values = BuildNamedExports(fresh, isType: false);
            var types = BuildNamedExports(fresh, isType: true);
            var selected = new List<ModuleReExportNode>(2);
            if (values.Length > 0)
                selected.Add(new ModuleReExportNode(module, values));
            if (types.Length > 0)
                selected.Add(new ModuleReExportNode(module, types, typeOnly: true));
            declarations.Add(path, selected);
        }

        var reExports = declarations.Values.SelectMany(items => items).Cast<DeclarationNode>().ToList();
        var imports = new List<ImportNode>();
        foreach (var group in shared.GroupBy(entry => entry.Value.ValueModule, StringComparer.Ordinal))
        {
            // Separate re-export clauses cannot merge a value from one module with a type from another.
            var local = new IdentifierNode($"_valioExports{imports.Count}");
            while (!claimed.Add(local.Name))
                local = new IdentifierNode("_" + local.Name);
            imports.Add(new ImportNode([local], group.Key, ImportKind.Namespace));
            foreach (var (symbol, owner) in group)
            {
                var name = new IdentifierNode(symbol);
                reExports.Add(new TypeAliasDeclarationNode(name, new ImportTypeNode(owner.TypeModule, name)));
                var value = new MemberAccessExpressionNode(new IdentifierExpressionNode(local), name);
                reExports.Add(new VariableDeclarationNode(name, initializer: value, isExported: true));
            }
        }
        if (reExports.Count > 0)
        {
            var header = TypeScriptDoc.FileHeader("index.ts", "index", "Barrel file re-exporting all generated TypeScript modules.");
            var module = new SourceFileNode(imports: imports, declarations: reExports, fileDocumentation: header);
            var renderer = new TypeScriptAstRenderer();
            context.GeneratedFiles.Add(new GeneratedFile("index.ts", renderer.Render(module)));
        }
        return Task.CompletedTask;
    }

    /// <summary>Pairs DTO types with same-named validators and hub exports without changing single-namespace precedence.</summary>
    /// <param name="paths">Module symbols in their normal precedence order.</param>
    /// <param name="modelsPath">The normalized directory containing DTOs and their schemas.</param>
    /// <returns>Ambiguous names that require an explicit merged type and value in the barrel.</returns>
    private static Dictionary<string, (string TypeModule, string ValueModule)> SharedNames(
        KeyValuePair<string, IReadOnlyList<TypeScriptModuleFiles.Symbol>>[] paths, string modelsPath)
    {
        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, symbols) in paths)
        {
            if (!path.StartsWith(modelsPath, StringComparison.Ordinal))
                continue;
            foreach (var symbol in symbols)
                if (symbol.IsType)
                    models.TryAdd(symbol.Name, "./" + path[..^3]);
        }
        var shared = new Dictionary<string, (string TypeModule, string ValueModule)>(StringComparer.Ordinal);
        foreach (var (path, symbols) in paths)
        {
            if (!path.StartsWith("signalr/", StringComparison.Ordinal) && !path.EndsWith(".schema.ts", StringComparison.Ordinal))
                continue;
            foreach (var symbol in symbols)
                if (!symbol.IsType && models.TryGetValue(symbol.Name, out var type))
                    shared.TryAdd(symbol.Name, (type, "./" + path[..^3]));
        }
        return shared;
    }

    /// <summary>Sorts the named exports for one TypeScript namespace.</summary>
    /// <param name="symbols">The names still available in the barrel.</param>
    /// <param name="isType">The namespace to collect.</param>
    /// <returns>The identifiers for the named export clause.</returns>
    private static IdentifierNode[] BuildNamedExports(IEnumerable<TypeScriptModuleFiles.Symbol> symbols, bool isType) =>
        symbols.Where(symbol => symbol.IsType == isType).OrderBy(symbol => symbol.Name, StringComparer.Ordinal)
            .Select(symbol => new IdentifierNode(symbol.Name)).ToArray();
}
