using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR.Constraints;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>Shares wire-level checks whose semantics differ across validation libraries.</summary>
internal static class ConstraintPredicates
{
    /// <summary>Identifies the generated helper module independently of schema nesting.</summary>
    private const string Module = "runtime/constraints";

    /// <summary>Names the namespace imported only by schemas that use these checks.</summary>
    private const string Runtime = "valioConstraints";

    /// <summary>Returns the representable range of an integer format in ordinary JavaScript numbers.</summary>
    /// <param name="format">The normalized OpenAPI numeric format.</param>
    /// <returns>Inclusive endpoints, or null when the schema does not declare a known width.</returns>
    public static (long Minimum, long Maximum)? IntegerRange(string? format) => format switch
    {
        "int8" or "sbyte" => (sbyte.MinValue, sbyte.MaxValue),
        "uint8" => (byte.MinValue, byte.MaxValue),
        "int16" or "short" => (short.MinValue, short.MaxValue),
        "uint16" or "ushort" => (ushort.MinValue, ushort.MaxValue),
        "int32" => (int.MinValue, int.MaxValue),
        "uint32" => (uint.MinValue, uint.MaxValue),
        "int64" => (-9_007_199_254_740_991L, 9_007_199_254_740_991L),
        "uint64" => (0L, 9_007_199_254_740_991L),
        _ => null
    };

    /// <summary>Detects bounds changed by the round trip through a JavaScript number.</summary>
    /// <param name="bound">The constraint as read from the document.</param>
    /// <returns>Whether a decimal string comparison is required.</returns>
    public static bool NeedsExactBound(decimal bound) =>
        !decimal.TryParse(((double)bound).ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var roundTrip) || roundTrip != bound;

    /// <summary>Creates a predicate, binding the constraint argument when one is required.</summary>
    /// <param name="rule">The exported rule name in the constraints runtime.</param>
    /// <param name="bound">A limit, a regular expression string or an exact decimal string.</param>
    /// <returns>A function that accepts an unknown input and returns a boolean.</returns>
    public static ExpressionNode Predicate(string rule, ExpressionNode? bound = null)
    {
        var predicate = Member(Id(Runtime), rule);
        return bound is null ? predicate : Call(predicate, bound);
    }

    /// <summary>Reads a numeric text input only when decimal round-tripping is lossless.</summary>
    /// <returns>The preprocess callback for numeric parameters.</returns>
    internal static ExpressionNode NumberParameter() => Member(Id(Runtime), "numberParameter");

    /// <summary>Applies sibling rules of a reference without assuming the target is always an object.</summary>
    /// <param name="rules">The independent keywords carried by this use of the reference.</param>
    /// <returns>Applicable predicates paired with stable diagnostic codes.</returns>
    internal static IEnumerable<(ExpressionNode Predicate, string Code)> ReferenceRules(IrPropertyConstraints? rules)
    {
        if (rules is null)
            yield break;
        foreach (var (amount, name, code) in new[] {
                     (rules.Min, "minimum", "MINIMUM"), (rules.Max, "maximum", "MAXIMUM"),
                     (rules.ExclusiveMin, "exclusiveMinimum", "EXCLUSIVE_MINIMUM"),
                     (rules.ExclusiveMax, "exclusiveMaximum", "EXCLUSIVE_MAXIMUM"),
                     (rules.MultipleOf, "multipleOf", "MULTIPLE_OF") })
        {
            if (amount is not { } number)
                continue;
            var value = new LiteralExpressionNode(number.ToString(CultureInfo.InvariantCulture), LiteralKind.String);
            yield return (Predicate("whenNumber", Predicate(name, value)), code);
        }
        foreach (var (size, guard, name, code) in new[] {
                     (rules.MinLength, "whenString", "minLength", "MIN_LENGTH"),
                     (rules.MaxLength, "whenString", "maxLength", "MAX_LENGTH"),
                     (rules.MinItems, "whenArray", "minItems", "MIN_ITEMS"),
                     (rules.MaxItems, "whenArray", "maxItems", "MAX_ITEMS"),
                     (rules.MinProperties, "whenObject", "minProperties", "MIN_PROPERTIES"),
                     (rules.MaxProperties, "whenObject", "maxProperties", "MAX_PROPERTIES") })
            if (size is { } count)
                yield return (Predicate(guard, Predicate(name, new LiteralExpressionNode(count, LiteralKind.Number))), code);
        if (rules.UniqueItems == true)
            yield return (Predicate("whenArray", Predicate("uniqueItems")), "UNIQUE_ITEMS");
        if (rules.Pattern is { Length: > 0 } pattern)
            yield return (Predicate("whenString", Predicate("pattern", new LiteralExpressionNode(pattern, LiteralKind.String))), "FORMAT");
    }

    /// <summary>Imports the runtime at the final module path, emitting its source on first use.</summary>
    /// <param name="context">The active generation that owns the module registry.</param>
    /// <param name="file">The complete schema, operation or client source tree.</param>
    /// <param name="path">The relative path of the consuming module.</param>
    /// <returns>The source with the required namespace import, or the unchanged tree.</returns>
    /// <exception cref="InvalidOperationException">The runtime resource is missing from the package.</exception>
    internal static SourceFileNode Bind(GenerationContext context, SourceFileNode file, string path)
    {
        if (!TypeScriptIdentifierUsage.References(file, Runtime))
            return file;

        EmitRuntime(context);
        var relative = Path.GetRelativePath(Path.GetDirectoryName(path)!, Module).Replace('\\', '/');
        if (!relative.StartsWith('.'))
            relative = "./" + relative;
        var imports = file.Imports.Append(new ImportNode([new(Runtime)], relative, ImportKind.Namespace));
        return new SourceFileNode(imports.ToList(), file.Exports, file.Declarations, file.Metadata, file.FileDocumentation);
    }

    /// <summary>Provides the shared predicates once for generated validators and standalone runtime adapters.</summary>
    /// <param name="context">The active generation that owns the module registry.</param>
    /// <exception cref="InvalidOperationException">The runtime resource is missing from the package.</exception>
    internal static void EmitRuntime(GenerationContext context)
    {
        if (context.StepData.TryAdd("typescript-constraint-runtime", true))
        {
            using var resource = typeof(ConstraintPredicates).Assembly.GetManifestResourceStream("ValIO.TypeScript.constraints.ts")
                ?? throw new InvalidOperationException("The TypeScript constraints runtime is missing.");
            using var reader = new StreamReader(resource);
            // These utility names are private to the validators and can overlap user-defined operations.
            context.GeneratedFiles.Add(new GeneratedFile(Module + ".ts", reader.ReadToEnd()));
        }
    }
}
