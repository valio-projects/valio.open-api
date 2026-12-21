namespace ValIO.Generators.Cpp.Services;

/// <summary>Identifies a generated constant without embedding target language syntax in the caller.</summary>
internal enum UEFieldRule
{
    /// <summary>Inclusive lower numeric bound.</summary>
    Min,
    /// <summary>Inclusive upper numeric bound.</summary>
    Max,
    /// <summary>Open lower numeric bound.</summary>
    ExclusiveMin,
    /// <summary>Open upper numeric bound.</summary>
    ExclusiveMax,
    /// <summary>Ceiling of the inclusive minimum for integer comparisons.</summary>
    IntegerMin,
    /// <summary>Floor of the inclusive maximum for integer comparisons.</summary>
    IntegerMax,
    /// <summary>Floor of the excluded lower bound for integer comparisons.</summary>
    IntegerExclusiveMin,
    /// <summary>Ceiling of the excluded upper bound for integer comparisons.</summary>
    IntegerExclusiveMax,
    /// <summary>Divisor preserved as an exact decimal string.</summary>
    MultipleOf,
    /// <summary>Minimum number of Unicode code points.</summary>
    MinLength,
    /// <summary>Maximum number of Unicode code points.</summary>
    MaxLength,
    /// <summary>Unanchored schema regular expression.</summary>
    Pattern,
    /// <summary>Minimum array cardinality.</summary>
    MinItems,
    /// <summary>Maximum array cardinality.</summary>
    MaxItems,
    /// <summary>Whether equivalent array elements are forbidden.</summary>
    UniqueItems,
    /// <summary>Minimum number of object properties.</summary>
    MinProperties,
    /// <summary>Maximum number of object properties.</summary>
    MaxProperties,
    /// <summary>Native scalar initializer, including enum and GUID literals.</summary>
    DefaultValue,
    /// <summary>Lossless JSON encoding, including null, arrays and objects.</summary>
    DefaultJson
}

public sealed partial class UETypeMapper
{
    /// <summary>Gets the document's constant bindings for model initializers and validation predicates.</summary>
    /// <value>Isolated mappers retain literal expressions until attached to a document-wide generation plan.</value>
    internal UEContractRules Rules { get; set; } = new();
}
