namespace ValIO.Generators.Python.Options;

/// <summary>
/// Configures Python model and HTTPX client generation.
/// </summary>
public sealed class PythonGenerationOptions
{
    /// <summary>Sets the target Python interpreter version.</summary>
    /// <value>The supported major and minor version, defaulting to 3.11.</value>
    public string PythonVersion { get; set; } = "3.11";

    /// <summary>Sets the HTTPX transport mode.</summary>
    /// <value>Either async (default) or sync.</value>
    public string HttpxMode { get; set; } = PythonOptionIds.HttpxMode.Async;

    /// <summary>Enables a per-operation observer for HTTPX dispatch and response failures.</summary>
    /// <value>False by default to retain the original constructor and transport calls.</value>
    public bool TransportDiagnostics { get; set; }

    /// <summary>Selects the model validator.</summary>
    /// <value>The supported validator identifier, currently pydantic.</value>
    public string Validator { get; set; } = PythonOptionIds.Validator.Pydantic;

    /// <summary>Names the generated Python package.</summary>
    /// <value>The root module name, defaulting to generated.</value>
    public string RootModule { get; set; } = "generated";
}
