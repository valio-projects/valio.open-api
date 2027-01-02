namespace ValIO.Generators.Swift.Options;

/// <summary>
/// Generation options for the Swift plugin.
/// </summary>
public sealed class SwiftGenerationOptions
{
    /// <summary>
    /// Module/sources directory name (single folder for generated Swift files,
    /// since Swift uses a flat compile unit per module).
    /// </summary>
    /// <value>The output module name, defaulting to <c>Generated</c>.</value>
    public string ModuleName { get; set; } = "Generated";

    /// <summary>
    /// Strategy for mapping IR <c>Any</c> to a Swift type.
    /// Defaults to <see cref="SwiftOptionIds.AnyMapping.AnyCodable"/>.
    /// </summary>
    /// <value>The configured Swift representation of unconstrained values.</value>
    public string AnyMapping { get; set; } = SwiftOptionIds.AnyMapping.AnyCodable;

    /// <summary>Whether to emit a <c>Package.swift</c> manifest. Disabled by default.</summary>
    /// <value>True when the generated module includes a Swift Package Manager manifest.</value>
    public bool GenerateBuildFiles { get; set; } = false;

    /// <summary>Enables the optional diagnostic observer on generated URLSession clients.</summary>
    /// <value>True to emit per-call transport metadata. Defaults to false.</value>
    public bool TransportDiagnostics { get; set; }
}
