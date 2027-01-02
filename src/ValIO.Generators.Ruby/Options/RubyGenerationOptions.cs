namespace ValIO.Generators.Ruby.Options;

/// <summary>
/// Generation options for the Ruby plugin.
/// </summary>
public sealed class RubyGenerationOptions
{
    /// <summary>
    /// Root directory name (single folder for generated Ruby files).
    /// </summary>
    /// <value>The directory that contains generated models and clients.</value>
    public string ModuleName { get; set; } = "generated";

    /// <summary>Enables the metadata-only observer on generated Faraday services.</summary>
    /// <value>Whether to generate the diagnostic runtime and wire it to service calls.</value>
    public bool TransportDiagnostics { get; set; }
}
