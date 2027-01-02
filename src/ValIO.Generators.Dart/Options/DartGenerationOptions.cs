namespace ValIO.Generators.Dart.Options;

/// <summary>
/// Generation options for the Dart Dio plugin.
/// </summary>
public sealed class DartGenerationOptions
{
    /// <summary>Top-level Dart package name (used in <c>library</c> directives if any).</summary>
    /// <value>The package identifier, defaulting to <c>generated</c>.</value>
    public string PackageName { get; set; } = "generated";

    /// <summary>How to map IR <c>Any</c> to a Dart type. Defaults to <c>dynamic</c>.</summary>
    /// <value>The configured Dart representation of unconstrained values.</value>
    public string AnyMapping { get; set; } = DartOptionIds.AnyMapping.Dynamic;

    /// <summary>Gets or sets whether to emit opt-in Dio call diagnostics.</summary>
    /// <value>Whether services expose the diagnostic observer and its runtime.</value>
    public bool TransportDiagnostics { get; set; }
}
