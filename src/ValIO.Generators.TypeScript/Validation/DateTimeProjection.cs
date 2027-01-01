using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>Finds models that directly or transitively contain instants, including mutually recursive graphs.</summary>
internal sealed class DateTimeProjection
{
    /// <summary>The adapter-specific instant type shared by all companion declarations.</summary>
    internal const string Instant = "ValioInstant";

    /// <summary>The Zod codec that maps a single wire date-time to the selected instant type.</summary>
    internal const string InstantCodec = "valioDateTimeCodec";

    /// <summary>A bidirectional boundary for wire validators that preprocess lossless numeric tokens.</summary>
    internal const string WireCodec = "valioWireCodec";

    /// <summary>Names of the wire models that require a companion, in ordinal spelling.</summary>
    private readonly HashSet<string> _projected = new(StringComparer.Ordinal);

    /// <summary>Builds reverse references once and propagates the need for conversion to every parent.</summary>
    /// <param name="document">The resolved, named document shared by the wire and companion builders.</param>
    internal DateTimeProjection(IrDocumentContext document)
    {
        var parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var model in document.ModelsInDependencyOrder)
        {
            foreach (var leaf in Fields(model).SelectMany(Leaves))
            {
                if (leaf is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.DateTime })
                    _projected.Add(model.Name);
                if (leaf is not IrModelReference reference)
                    continue;
                if (!parents.TryGetValue(reference.ModelName, out var references))
                    parents.Add(reference.ModelName, references = new(StringComparer.Ordinal));
                references.Add(model.Name);
            }
        }

        var queue = new Queue<string>(_projected);
        while (queue.TryDequeue(out var name))
        {
            if (!parents.TryGetValue(name, out var references))
                continue;
            foreach (var parent in references)
                if (_projected.Add(parent))
                    queue.Enqueue(parent);
        }
    }

    /// <summary>Determines whether an IR model requires an additional decoded form.</summary>
    /// <param name="name">The final TypeScript symbol of the wire model.</param>
    /// <returns>True when the model can reach a date-time field.</returns>
    internal bool Contains(string name) => _projected.Contains(name);

    /// <summary>Resolves a type reference without duplicating models that contain no instants.</summary>
    /// <param name="name">The original model or enum symbol.</param>
    /// <returns>The appropriate decoded type symbol.</returns>
    internal string TypeName(string name) => Contains(name) ? View(name) : name;

    /// <summary>Resolves a schema reference using the same graph as the type builder.</summary>
    /// <param name="name">The original model or enum symbol.</param>
    /// <returns>The companion codec or the existing wire schema symbol.</returns>
    internal string SchemaName(string name) => Contains(name) ? Codec(name) : name + "Schema";

    /// <summary>Names the decoded counterpart of a wire declaration.</summary>
    /// <param name="name">The final wire declaration symbol.</param>
    /// <returns>The exported decoded type identifier.</returns>
    internal static string View(string name) => name + "WithTime";

    /// <summary>Names the bidirectional Zod schema for a projected declaration.</summary>
    /// <param name="name">The final wire declaration symbol.</param>
    /// <returns>The exported codec identifier.</returns>
    internal static string Codec(string name) => name + "TimeCodec";

    /// <summary>Enumerates root aliases, object members and composition operands.</summary>
    /// <param name="model">The model to inspect.</param>
    /// <returns>Its directly declared field types.</returns>
    private static IEnumerable<IrType> Fields(IrModel model)
    {
        if (model.ScalarType is { } scalar)
            yield return scalar;
        foreach (var property in model.Properties)
            yield return property.Type;
        if (model.Composition is { } composition)
            foreach (var type in composition.Types)
                yield return type;
    }

    /// <summary>Traverses value positions, leaving JSON object keys as strings and named references as graph edges.</summary>
    /// <param name="type">The field or nested element type.</param>
    /// <returns>Primitives and references that can carry an instant.</returns>
    private static IEnumerable<IrType> Leaves(IrType type) => IrTypeQueries.UnwrapNullableOptional(type) switch
    {
        IrArrayType array => Leaves(array.ElementType),
        IrDictionaryType map => Leaves(map.ValueType),
        IrUnionType union => union.Types.SelectMany(Leaves),
        IrIntersectionType intersection => intersection.Types.SelectMany(Leaves),
        var leaf => [leaf],
    };
}
