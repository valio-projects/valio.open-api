namespace ValIO.Generators.Php.Options;

/// <summary>
/// Options for PHP code generation.
/// </summary>
public sealed class PhpGenerationOptions
{
    /// <summary>
    /// Root namespace for generated PHP classes (default: <c>App\Generated</c>).
    /// </summary>
    /// <value>The namespace shared by generated clients and supporting types.</value>
    public string Namespace { get; set; } = "App\\Generated";

    /// <summary>
    /// HTTP client transport: <c>guzzle</c> (default) or <c>laravel</c> (reserved).
    /// </summary>
    /// <value>The canonical identifier of the configured transport.</value>
    public string UseHttpClient { get; set; } = PhpOptionIds.HttpClient.Guzzle;

    /// <summary>
    /// If true, emit a <c>composer.json</c> with required dependencies.
    /// </summary>
    /// <value>Whether to include the Composer manifest in the generated files.</value>
    public bool GenerateComposerJson { get; set; } = false;

    /// <summary>Emits an optional per-call observer for Guzzle transport metadata.</summary>
    /// <value>Whether generated clients accept a diagnostic callback. Defaults to false.</value>
    public bool TransportDiagnostics { get; set; }
}
