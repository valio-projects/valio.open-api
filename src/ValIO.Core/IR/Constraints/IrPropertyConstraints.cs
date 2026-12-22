namespace ValIO.Core.IR.Constraints;

/// <summary>Retains the validation keywords and optional initialization value of one schema.</summary>
/// <remarks>Missing keywords remain null so an explicit zero or false is observable by generators.</remarks>
public sealed class IrPropertyConstraints : IEquatable<IrPropertyConstraints>
{
    /// <summary>Creates a schema with no declared constraints.</summary>
    public IrPropertyConstraints()
    {
    }

    /// <summary>Copies all keywords so callers can override individual annotations without dropping others.</summary>
    /// <param name="source">The constraints to copy.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    public IrPropertyConstraints(IrPropertyConstraints source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Min = source.Min;
        Max = source.Max;
        ExclusiveMin = source.ExclusiveMin;
        ExclusiveMax = source.ExclusiveMax;
        MultipleOf = source.MultipleOf;
        MinLength = source.MinLength;
        MaxLength = source.MaxLength;
        Pattern = source.Pattern;
        MinItems = source.MinItems;
        MaxItems = source.MaxItems;
        UniqueItems = source.UniqueItems;
        MinProperties = source.MinProperties;
        MaxProperties = source.MaxProperties;
        DefaultValue = source.DefaultValue;
        IsExplicitNullDefault = source.IsExplicitNullDefault;
    }

    /// <summary>Gets the inclusive lower bound.</summary>
    /// <value>The smallest accepted number, if specified.</value>
    public decimal? Min { get; init; }

    /// <summary>Gets the inclusive upper bound.</summary>
    /// <value>The largest accepted number, if specified.</value>
    public decimal? Max { get; init; }

    /// <summary>Gets the exclusive lower bound.</summary>
    /// <value>The number that accepted values must exceed, if specified.</value>
    public decimal? ExclusiveMin { get; init; }

    /// <summary>Gets the exclusive upper bound.</summary>
    /// <value>The number that accepted values must be below, if specified.</value>
    public decimal? ExclusiveMax { get; init; }

    /// <summary>Gets the required numeric divisibility step.</summary>
    /// <value>A positive decimal divisor, or null when no step was declared.</value>
    public decimal? MultipleOf { get; init; }

    /// <summary>Gets the inclusive lower bound on string length.</summary>
    /// <value>The minimum Unicode code point count, if specified.</value>
    public int? MinLength { get; init; }

    /// <summary>Gets the inclusive upper bound on string length.</summary>
    /// <value>The maximum Unicode code point count, if specified.</value>
    public int? MaxLength { get; init; }

    /// <summary>Gets the regular expression applied to string values.</summary>
    /// <value>The source pattern, if specified.</value>
    public string? Pattern { get; init; }

    /// <summary>Gets the inclusive lower bound on array length.</summary>
    /// <value>The minimum number of array elements, if specified.</value>
    public int? MinItems { get; init; }

    /// <summary>Gets the inclusive upper bound on array length.</summary>
    /// <value>The maximum number of array elements, if specified.</value>
    public int? MaxItems { get; init; }

    /// <summary>Gets the uniqueness rule for array elements.</summary>
    /// <value>True to require distinct elements, false to allow duplicates explicitly, or null when omitted.</value>
    public bool? UniqueItems { get; init; }

    /// <summary>Gets the inclusive lower bound on object size.</summary>
    /// <value>The minimum number of object members, if specified.</value>
    public int? MinProperties { get; init; }

    /// <summary>Gets the inclusive upper bound on object size.</summary>
    /// <value>The maximum number of object members, if specified.</value>
    public int? MaxProperties { get; init; }

    /// <summary>Gets the schema annotation used when initializing values.</summary>
    /// <value>The original scalar or structured JSON value, or null for a missing or null default.</value>
    public object? DefaultValue { get; init; }

    /// <summary>Distinguishes an explicit JSON null from an omitted default annotation.</summary>
    /// <value>True when the schema declares a null default.</value>
    public bool IsExplicitNullDefault { get; init; }

    /// <summary>Indicates that initialization metadata was supplied, including a null default.</summary>
    /// <value>True for any declared default, including false, zero, empty collections and null.</value>
    public bool HasDefault => DefaultValue is not null || IsExplicitNullDefault;

    /// <summary>Determines whether another value has the same stored members.</summary>
    /// <param name="other">The instance to compare.</param>
    /// <returns>True when all stored members are equal.</returns>
    public bool Equals(IrPropertyConstraints? other) => other is not null
        && EqualityComparer<decimal?>.Default.Equals(Min, other.Min)
        && EqualityComparer<decimal?>.Default.Equals(Max, other.Max)
        && EqualityComparer<decimal?>.Default.Equals(ExclusiveMin, other.ExclusiveMin)
        && EqualityComparer<decimal?>.Default.Equals(ExclusiveMax, other.ExclusiveMax)
        && MultipleOf == other.MultipleOf
        && EqualityComparer<int?>.Default.Equals(MinLength, other.MinLength)
        && EqualityComparer<int?>.Default.Equals(MaxLength, other.MaxLength)
        && EqualityComparer<string?>.Default.Equals(Pattern, other.Pattern)
        && MinItems == other.MinItems
        && MaxItems == other.MaxItems
        && UniqueItems == other.UniqueItems
        && MinProperties == other.MinProperties
        && MaxProperties == other.MaxProperties
        && IsExplicitNullDefault == other.IsExplicitNullDefault
        && EqualityComparer<object?>.Default.Equals(DefaultValue, other.DefaultValue);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is IrPropertyConstraints other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Min);
        hash.Add(Max);
        hash.Add(ExclusiveMin);
        hash.Add(ExclusiveMax);
        hash.Add(MultipleOf);
        hash.Add(MinLength);
        hash.Add(MaxLength);
        hash.Add(Pattern);
        hash.Add(MinItems);
        hash.Add(MaxItems);
        hash.Add(UniqueItems);
        hash.Add(MinProperties);
        hash.Add(MaxProperties);
        hash.Add(IsExplicitNullDefault);
        hash.Add(DefaultValue);
        return hash.ToHashCode();
    }

    /// <summary>Compares two values for equality.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    /// <returns>True when both are null or carry the same member values.</returns>
    public static bool operator ==(IrPropertyConstraints? left, IrPropertyConstraints? right) => Equals(left, right);

    /// <summary>Compares two values for inequality.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    /// <returns>True when the values differ.</returns>
    public static bool operator !=(IrPropertyConstraints? left, IrPropertyConstraints? right) => !Equals(left, right);
}
