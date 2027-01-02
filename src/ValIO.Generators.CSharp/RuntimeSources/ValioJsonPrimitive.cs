#nullable enable

/// <summary>Retains the JSON kind and spelling of a scalar accepted by one of the declared primitive alternatives.</summary>
/// <typeparam name="TChoices">A tuple whose element types define the permitted wire values.</typeparam>
[global::System.Text.Json.Serialization.JsonConverterAttribute(typeof(ValioJsonPrimitiveConverter))]
public readonly struct ValioJsonPrimitive<TChoices> : global::System.IFormattable where TChoices : struct
{
    /// <summary>The declared wire alternatives, cached separately for each closed type.</summary>
    private static readonly global::System.Type[] Choices = typeof(TChoices).GetGenericArguments();

    /// <summary>Checks and takes an independent copy of a JSON scalar.</summary>
    /// <param name="value">One string, boolean or number from the declared alternatives.</param>
    /// <exception cref="global::System.Text.Json.JsonException">The value has an unsupported kind or numeric domain.</exception>
    public ValioJsonPrimitive(global::System.Text.Json.JsonElement value)
    {
        Validate(value);
        Value = value.Clone();
    }

    /// <summary>Gets the original JSON scalar, distinguishing numbers from numeric strings.</summary>
    /// <value>The checked token, or an undefined token for an uninitialized struct.</value>
    public global::System.Text.Json.JsonElement Value { get; }

    /// <summary>Checks the declared JSON kinds and numeric widths, including on writes of default values.</summary>
    /// <param name="value">The scalar to inspect without coercion.</param>
    /// <exception cref="global::System.Text.Json.JsonException">No primitive alternative can represent the token.</exception>
    internal static void Validate(global::System.Text.Json.JsonElement value)
    {
        foreach (var choice in Choices)
        {
            if (value.ValueKind switch
            {
                global::System.Text.Json.JsonValueKind.String => choice == typeof(string),
                global::System.Text.Json.JsonValueKind.True or global::System.Text.Json.JsonValueKind.False => choice == typeof(bool),
                global::System.Text.Json.JsonValueKind.Number => global::System.Type.GetTypeCode(choice) switch
                {
                    global::System.TypeCode.SByte => value.TryGetSByte(out _),
                    global::System.TypeCode.Byte => value.TryGetByte(out _),
                    global::System.TypeCode.Int16 => value.TryGetInt16(out _),
                    global::System.TypeCode.UInt16 => value.TryGetUInt16(out _),
                    global::System.TypeCode.Int32 => value.TryGetInt32(out _),
                    global::System.TypeCode.UInt32 => value.TryGetUInt32(out _),
                    global::System.TypeCode.Int64 => value.TryGetInt64(out _),
                    global::System.TypeCode.UInt64 => value.TryGetUInt64(out _),
                    global::System.TypeCode.Single => value.TryGetSingle(out var single) && float.IsFinite(single),
                    global::System.TypeCode.Double => value.TryGetDouble(out var number) && double.IsFinite(number),
                    global::System.TypeCode.Decimal => value.TryGetDecimal(out _),
                    _ => false
                },
                _ => false
            })
                return;
        }
        throw new global::System.Text.Json.JsonException("The JSON scalar does not match a declared primitive type.");
    }

    /// <summary>Formats an HTTP parameter without quoting text or using the current culture.</summary>
    /// <param name="format">Ignored because the schema determines the representation.</param>
    /// <param name="formatProvider">Ignored because the wire value is culture independent.</param>
    /// <returns>The unquoted text or original JSON primitive token.</returns>
    /// <exception cref="global::System.Text.Json.JsonException">The parameter has not been initialized.</exception>
    string global::System.IFormattable.ToString(string? format, global::System.IFormatProvider? formatProvider)
    {
        Validate(Value);
        return Value.ValueKind == global::System.Text.Json.JsonValueKind.String ? Value.GetString()! : Value.GetRawText();
    }
}

/// <summary>Provides a converter for each tuple of JSON primitive alternatives used by a generated contract.</summary>
internal sealed class ValioJsonPrimitiveConverter : global::System.Text.Json.Serialization.JsonConverterFactory
{
    /// <inheritdoc />
    public override bool CanConvert(global::System.Type typeToConvert) =>
        typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(ValioJsonPrimitive<>);

    /// <inheritdoc />
    public override global::System.Text.Json.Serialization.JsonConverter CreateConverter(global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options) =>
        (global::System.Text.Json.Serialization.JsonConverter)global::System.Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert.GetGenericArguments()))!;

    /// <summary>Reads and writes a single scalar without a surrounding JSON object.</summary>
    /// <typeparam name="TChoices">The tuple of wire alternatives for this declaration.</typeparam>
    private sealed class Converter<TChoices> : global::System.Text.Json.Serialization.JsonConverter<ValioJsonPrimitive<TChoices>> where TChoices : struct
    {
        /// <inheritdoc />
        public override ValioJsonPrimitive<TChoices> Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options) =>
            new(global::System.Text.Json.JsonElement.ParseValue(ref reader));

        /// <inheritdoc />
        public override void Write(global::System.Text.Json.Utf8JsonWriter writer, ValioJsonPrimitive<TChoices> value, global::System.Text.Json.JsonSerializerOptions options)
        {
            ValioJsonPrimitive<TChoices>.Validate(value.Value);
            value.Value.WriteTo(writer);
        }
    }
}
