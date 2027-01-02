namespace ValIO.Generators.FSharp.Options;

/// <summary>
/// Generation options for the F# plugin.
/// </summary>
public sealed class FSharpGenerationOptions
{
    /// <summary>
    /// Top-level F# namespace prefix used for emitted module declarations.
    /// </summary>
    public string Namespace { get; set; } = FSharpOptionIds.DefaultNamespace;

    /// <summary>Enables structured diagnostics for operations that use RestSharp.</summary>
    /// <value>True to generate diagnostic metadata and observation hooks. Defaults to false.</value>
    public bool TransportDiagnostics { get; set; }
}
