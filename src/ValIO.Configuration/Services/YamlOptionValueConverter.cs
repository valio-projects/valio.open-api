using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace ValIO.Configuration.Services;

/// <summary>Preserves typed plugin options when a CLI project with generation hooks is written in YAML.</summary>
/// <remarks>Only the open-ended option values require a JSON representation. Hook arguments stay literal strings.</remarks>
internal sealed class YamlOptionValueConverter : IYamlTypeConverter
{
    /// <inheritdoc />
    public bool Accepts(Type type) => type == typeof(JsonElement);

    /// <summary>Deserializes the current YAML value using the same scalar rules as an untyped mapping.</summary>
    /// <param name="parser">The parser positioned at the option value.</param>
    /// <param name="type">The expected JSON element type.</param>
    /// <param name="rootDeserializer">The configured deserializer for the pending YAML node.</param>
    /// <returns>A JSON element suitable for the existing plugin options descriptor.</returns>
    /// <exception cref="JsonException">The value cannot be represented as JSON.</exception>
    public object ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        => JsonSerializer.SerializeToElement(rootDeserializer(typeof(object)));

    /// <summary>Rejects use by a serializer because this converter is registered only for reading configuration.</summary>
    /// <param name="emitter">The YAML writer.</param>
    /// <param name="value">The value to write.</param>
    /// <param name="type">The expected JSON element type.</param>
    /// <param name="serializer">The configured YAML serializer.</param>
    /// <exception cref="NotSupportedException">Always thrown for this input-only converter.</exception>
    public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
        => throw new NotSupportedException("YAML option conversion is read-only.");
}
