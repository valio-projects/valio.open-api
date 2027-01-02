using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>Links a private validator runtime to the AST modules that actually reference it.</summary>
/// <remarks>Each SDK emits its own copy. A schema without numeric constraints never imports their BigInt helpers merely to check a date.</remarks>
internal sealed class ValidationRuntimeModule
{
    /// <summary>Provides scalar and collection constraints shared across validation back ends.</summary>
    /// <value>The namespace bound to the embedded constraints module.</value>
    internal static ValidationRuntimeModule Constraints { get; } = new("constraints", "valioConstraints");

    /// <summary>Provides offset, calendar and UTC boundary checks independently of any provider.</summary>
    /// <value>The namespace bound to the embedded wire-time module.</value>
    internal static ValidationRuntimeModule WireTime { get; } = new("wire-time", "valioWireTime");

    /// <summary>Identifies the embedded TypeScript asset without an extension.</summary>
    private readonly string _name;

    /// <summary>Specifies the module-relative import target without an extension.</summary>
    private readonly string _path;

    /// <summary>Identifies the namespace in expressions and import declarations.</summary>
    private readonly string _identifier;

    /// <summary>Pairs a runtime asset with its private namespace.</summary>
    /// <param name="name">The resource name relative to RuntimeSources.</param>
    /// <param name="identifier">The TypeScript namespace to bind in consumers.</param>
    private ValidationRuntimeModule(string name, string identifier)
    {
        _name = name;
        _path = "runtime/" + name;
        _identifier = identifier;
    }

    /// <summary>Builds a reference to a runtime export without rendering any source text.</summary>
    /// <param name="member">The exported function consumed by the validator.</param>
    /// <returns>A member access that can be used as a callback or a function target.</returns>
    internal ExpressionNode Reference(string member) => Member(Id(_identifier), member);

    /// <summary>Imports the referenced namespace relative to the final SDK module path.</summary>
    /// <param name="context">The active generation and its output file registry.</param>
    /// <param name="file">The complete consumer tree, including nested schemas and client expressions.</param>
    /// <param name="path">The relative output path of the consumer.</param>
    /// <returns>The original tree when unused, otherwise the tree with one namespace import.</returns>
    /// <exception cref="InvalidOperationException">The runtime resource is missing from the package.</exception>
    internal SourceFileNode Bind(GenerationContext context, SourceFileNode file, string path)
    {
        if (!TypeScriptIdentifierUsage.References(file, _identifier))
            return file;

        Emit(context);
        var relative = Path.GetRelativePath(Path.GetDirectoryName(path)!, _path).Replace('\\', '/');
        if (!relative.StartsWith('.'))
            relative = "./" + relative;
        var imports = file.Imports.Append(new ImportNode([new(_identifier)], relative, ImportKind.Namespace));
        return new SourceFileNode(imports.ToList(), file.Exports, file.Declarations, file.Metadata, file.FileDocumentation);
    }

    /// <summary>Emits one implementation for all consumers, including standalone provider adapters.</summary>
    /// <param name="context">The SDK generation that owns the output and deduplication marker.</param>
    /// <exception cref="InvalidOperationException">The runtime resource is missing from the package.</exception>
    internal void Emit(GenerationContext context)
    {
        if (!context.StepData.TryAdd("typescript-validation-runtime:" + _name, true))
            return;

        using var resource = typeof(ValidationRuntimeModule).Assembly.GetManifestResourceStream($"ValIO.TypeScript.{_name}.ts")
            ?? throw new InvalidOperationException($"The TypeScript runtime '{_name}' is missing.");
        using var reader = new StreamReader(resource);
        // Keep private predicates out of index.ts, where they could shadow user-defined operations.
        context.GeneratedFiles.Add(new GeneratedFile(_path + ".ts", reader.ReadToEnd()));
    }
}
