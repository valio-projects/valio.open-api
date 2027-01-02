using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;

namespace ValIO.Generators.TypeScript.Validation;

/// <summary>Finds models that reach an enabled time format, including mutually recursive graphs.</summary>
internal sealed class DateTimeProjection
{
    /// <summary>The adapter-specific instant type shared by all companion declarations.</summary>
    internal const string Instant = "ValioInstant";

    /// <summary>The Zod codec that maps a single wire date-time to the selected instant type.</summary>
    internal const string InstantCodec = "valioDateTimeCodec";

    /// <summary>The adapter's date without a time of day.</summary>
    internal const string Date = "ValioDate";

    /// <summary>The adapter's time of day without a date.</summary>
    internal const string Time = "ValioTime";

    /// <summary>The codec for a single calendar date.</summary>
    internal const string DateCodec = "valioDateCodec";

    /// <summary>The codec for a single time of day.</summary>
    internal const string TimeCodec = "valioTimeCodec";

    /// <summary>The decoded value of a string with the duration format.</summary>
    internal const string Duration = "ValioDuration";

    /// <summary>The codec for a single wire duration.</summary>
    internal const string DurationCodec = "valioDurationCodec";

    /// <summary>A bidirectional boundary for wire validators that preprocess lossless numeric tokens.</summary>
    internal const string WireCodec = "valioWireCodec";

    /// <summary>Names of the wire models that require a companion, in ordinal spelling.</summary>
    private readonly HashSet<string> _projected = new(StringComparer.Ordinal);

    /// <summary>Pairs each enabled primitive's decoded type with its bidirectional schema.</summary>
    private readonly Dictionary<(IrPrimitiveKind Kind, string? Format), (string Type, string Codec)> _primitives = [];

    /// <summary>Builds reverse references once and propagates the need for conversion to every parent.</summary>
    /// <param name="document">The resolved, named document shared by the wire and companion builders.</param>
    /// <param name="instants">Whether the date-time adapter is enabled.</param>
    /// <param name="calendar">Whether date and time have their own adapter.</param>
    /// <param name="durations">Whether duration strings have their own adapter.</param>
    internal DateTimeProjection(IrDocumentContext document, bool instants = true, bool calendar = false, bool durations = false)
    {
        if (instants)
            _primitives.Add((IrPrimitiveKind.DateTime, null), (Instant, InstantCodec));
        if (calendar)
        {
            _primitives.Add((IrPrimitiveKind.Date, null), (Date, DateCodec));
            _primitives.Add((IrPrimitiveKind.Time, null), (Time, TimeCodec));
        }
        if (durations)
            _primitives.Add((IrPrimitiveKind.String, "duration"), (Duration, DurationCodec));

        var parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var model in document.ModelsInDependencyOrder)
        {
            foreach (var leaf in Fields(model).SelectMany(Leaves))
            {
                if (leaf is IrPrimitiveType primitive && Primitive(primitive) is not null)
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

    /// <summary>Resolves primitive names consistently for the declaration and its Zod pipeline.</summary>
    /// <param name="primitive">The primitive with its original string format, if any.</param>
    /// <returns>The decoded type and codec names, or null to preserve the original wire value.</returns>
    internal (string Type, string Codec)? Primitive(IrPrimitiveType primitive)
    {
        var format = primitive.PrimitiveKind == IrPrimitiveKind.String ? primitive.Format : null;
        return _primitives.TryGetValue((primitive.PrimitiveKind, format), out var projection) ? projection : null;
    }

    /// <summary>Determines whether an IR model requires an additional decoded form.</summary>
    /// <param name="name">The final TypeScript symbol of the wire model.</param>
    /// <returns>True when the model can reach a field with an enabled adapter.</returns>
    internal bool Contains(string name) => _projected.Contains(name);

    /// <summary>Resolves a type reference without duplicating models that need no conversion.</summary>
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
    /// <returns>Primitives and references that can carry a time value.</returns>
    private static IEnumerable<IrType> Leaves(IrType type) => IrTypeQueries.UnwrapNullableOptional(type) switch
    {
        IrArrayType array => Leaves(array.ElementType),
        IrDictionaryType map => Leaves(map.ValueType),
        IrUnionType union => union.Types.SelectMany(Leaves),
        IrIntersectionType intersection => intersection.Types.SelectMany(Leaves),
        var leaf => [leaf],
    };
}
