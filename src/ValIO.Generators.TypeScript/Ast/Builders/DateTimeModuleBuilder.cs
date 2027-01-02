using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Steps;
using ValIO.Generators.TypeScript.Validation;
using ValIO.Generators.TypeScript.Zod.Ast.Builders;
using ValIO.Generators.TypeScript.Zod.Ast.Nodes;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Composes decoded declarations and bidirectional schemas without altering the wire AST.</summary>
internal sealed class DateTimeModuleBuilder
{
    /// <summary>The graph shared by type references and codec references.</summary>
    private readonly DateTimeProjection _projection;

    /// <summary>The TypeScript type builder reserved for projected declarations.</summary>
    private readonly TypeScriptAstBuilder _types;

    /// <summary>The Zod builder that inserts codecs at selected time fields.</summary>
    private readonly ZodAstBuilder _schemas;

    /// <summary>Maps exported identifiers to extensionless SDK module paths, including forward references.</summary>
    private readonly Dictionary<string, string> _modules = new(StringComparer.Ordinal);

    /// <summary>Indexes wire exports and reserves companion symbols before resolving recursive imports.</summary>
    /// <param name="context">The SDK after normal model and schema generation.</param>
    /// <param name="naming">The shared TypeScript file naming policy.</param>
    /// <param name="options">The validated options for this SDK.</param>
    /// <exception cref="InvalidOperationException">Two exports need the same public name.</exception>
    internal DateTimeModuleBuilder(GenerationContext context, INamingConverter naming, TypeScriptGenerationOptions options)
    {
        var document = context.DocumentContext;
        _projection = new DateTimeProjection(document, options.UsesDateTimeAdapter, options.UsesCalendarAdapter,
            options.UsesDurationAdapter);
        _types = new TypeScriptAstBuilder(document, naming, options) { TimeProjection = _projection };
        // An exclusive union counts matches on the wire value before its selected arm decodes timestamps.
        var wireTypes = new TypeScriptAstBuilder(document, naming, options);
        _schemas = new ZodAstBuilder(document, naming, wireTypes.BuildType, uuidFormat: options.UuidFormat,
            exactJsonNumbers: options.ExactJsonNumbers, detailedValidation: options.DetailedValidation)
            { TimeProjection = _projection, AllowLocalTime = options.UsesCalendarAdapter };
        foreach (var (path, exports) in TypeScriptModuleFiles.Exports(context))
            foreach (var export in exports)
                _modules.TryAdd(export.Name, path[..^3]);

        Reserve(DateTimeProjection.WireCodec, "runtime/wire-codec");
        if (options.UsesDateTimeAdapter)
        {
            Reserve(DateTimeProjection.Instant, "runtime/date-time-adapter");
            Reserve(DateTimeProjection.InstantCodec, "runtime/date-time-codec");
        }
        if (options.UsesCalendarAdapter)
        {
            Reserve(DateTimeProjection.Date, "runtime/calendar-adapter");
            Reserve(DateTimeProjection.Time, "runtime/calendar-adapter");
            Reserve(DateTimeProjection.DateCodec, "runtime/calendar-adapter");
            Reserve(DateTimeProjection.TimeCodec, "runtime/calendar-adapter");
        }
        if (options.UsesDurationAdapter)
        {
            Reserve(DateTimeProjection.Duration, "runtime/duration-adapter");
            Reserve(DateTimeProjection.DurationCodec, "runtime/duration-adapter");
        }
        var files = context.Configuration.FileOrganization;
        var root = files.ModelsPath ?? "models";
        foreach (var model in document.ModelsInDependencyOrder.Where(HasCompanion))
        {
            var file = naming.ToCamelCase(model.OriginalName);
            var path = files.SeparateModels ? $"{root}/{file}/{file}.time" : $"{root}/{file}.time";
            Reserve(DateTimeProjection.View(model.Name), path);
            Reserve(DateTimeProjection.Codec(model.Name), path);
        }
    }

    /// <summary>Checks whether a model or a nested value uses any selected time format.</summary>
    /// <param name="model">The wire model.</param>
    /// <returns>True when a companion must be emitted.</returns>
    internal bool HasCompanion(IrModel model) => _projection.Contains(model.Name);

    /// <summary>Locates the module where the decoded declaration and its codec are exported together.</summary>
    /// <param name="model">A model with a time projection.</param>
    /// <returns>The extensionless module path relative to the SDK root.</returns>
    internal string Module(IrModel model) => _modules[DateTimeProjection.View(model.Name)];

    /// <summary>Builds the decoded type and documents both sides of the codec in its type arguments.</summary>
    /// <param name="model">The untouched wire model.</param>
    /// <returns>The AST of the companion module.</returns>
    internal SourceFileNode Build(IrModel model)
    {
        var view = _types.BuildTimeDeclaration(model);
        var schema = _schemas.BuildZodSchemaFromIrModel(model);
        var type = new GenericTypeNode(new("ZodType"), [new SimpleTypeNode(view.Name), new SimpleTypeNode(new(model.Name))]);
        var codec = new VariableDeclarationNode(new(DateTimeProjection.Codec(model.Name)), type: type, initializer: schema,
            isExported: true, documentation: new CommentNode(
                $"Decodes {model.Name} time fields. Use z.encode to restore the wire contract.", CommentKind.JSDoc));
        var path = Module(model);
        var header = TypeScriptDoc.FileHeader(Path.GetFileName(path) + ".ts", Path.GetDirectoryName(path)!.Replace('\\', '/'),
            $"Time-aware model and bidirectional Zod codec for {model.Name}.");
        return new SourceFileNode(imports: Imports(path, view, codec), declarations: [view, codec], fileDocumentation: header);
    }

    /// <summary>Protects public barrel exports against ambiguous type or codec names.</summary>
    /// <param name="symbol">The projected public name.</param>
    /// <param name="path">The declaring SDK module.</param>
    /// <exception cref="InvalidOperationException">An existing SDK module already owns this name.</exception>
    private void Reserve(string symbol, string path)
    {
        if (!_modules.TryAdd(symbol, path))
            throw new InvalidOperationException($"Time adapter symbol '{symbol}' conflicts with '{_modules[symbol]}'.");
    }

    /// <summary>Imports only symbols used in the rendered tree, excluding inherited members and local recursive names.</summary>
    /// <param name="module">The declaring module.</param>
    /// <param name="view">The decoded model declaration.</param>
    /// <param name="codec">The bidirectional schema declaration.</param>
    /// <returns>Stable type-only and runtime imports, compatible with flat and nested output.</returns>
    private List<ImportNode> Imports(string module, DeclarationNode view, DeclarationNode codec)
    {
        var imports = new List<ImportNode> { new([new("ZodType")], "zod/v4", isTypeOnly: true) };
        var symbols = References(view).Concat(References(codec)).Distinct().OrderBy(symbol => symbol.Name, StringComparer.Ordinal);
        foreach (var (name, typeOnly) in symbols)
        {
            if (name == "z")
                imports.Add(new ImportNode([new("z")], "zod/v4"));
            else if (name == TypeScriptExactJson.RuntimeName)
                imports.Add(TypeScriptExactJson.Import());
            else if (_modules.TryGetValue(name, out var target) && module != target && target != ZodJsonValue.Module)
            {
                var relative = Path.GetRelativePath(Path.GetDirectoryName(module)!, target).Replace('\\', '/');
                imports.Add(new ImportNode([new(name)], relative.StartsWith('.') ? relative : "./" + relative, isTypeOnly: typeOnly));
            }
        }
        return imports;
    }

    /// <summary>Finds identifier uses including Zod references rendered by the schema visitor.</summary>
    /// <param name="node">The current declaration, type or expression.</param>
    /// <returns>The used symbols and whether each is erased by TypeScript.</returns>
    private static IEnumerable<(string Name, bool TypeOnly)> References(AstNode node)
    {
        switch (node)
        {
            case SimpleTypeNode type:
                yield return (type.Name.Name, true);
                break;
            case IdentifierExpressionNode expression:
                yield return (expression.Identifier.Name, false);
                break;
            case ZodPrimitiveSchemaNode { SchemaReference: { } reference }:
                yield return (reference, false);
                break;
        }
        if (node is ZodSchemaNode)
            yield return ("z", false);
        foreach (var child in node.Children)
            foreach (var reference in References(child))
                yield return reference;
    }
}
