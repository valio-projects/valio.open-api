namespace ValIO.Generators.FSharp.Options;

/// <summary>
/// Normalized identifiers for F# plugin options.
/// </summary>
public static class FSharpOptionIds
{
    /// <summary>Default top-level F# namespace/module name used when none is supplied.</summary>
    public const string DefaultNamespace = "Generated";

    /// <summary>Configuration key that enables diagnostics on generated HTTP operations.</summary>
    public const string TransportDiagnostics = "transportDiagnostics";
}
