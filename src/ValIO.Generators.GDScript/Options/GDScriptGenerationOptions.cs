namespace ValIO.Generators.GDScript.Options;

/// <summary>Describes the engine stack and the injectable transport used by generated clients.</summary>
public sealed class GDScriptGenerationOptions
{
    /// <summary>Defines the default runtime location relative to the Godot project.</summary>
    public const string DefaultTransportPath = "res://addons/valio/valio_transport.gd";

    /// <summary>Defines the default model validation resource shared with the transport.</summary>
    public const string DefaultValidationPath = "res://addons/valio/valio_validation.gd";

    /// <summary>Gets the diagnostics resource for generated models, including model-only packages.</summary>
    /// <value>The absolute resource path inside the Godot project.</value>
    public string ValidationPath { get; init; } = DefaultValidationPath;

    /// <summary>Gets the target engine API family.</summary>
    /// <value>Godot 4.</value>
    public string Stack { get; init; } = "godot";

    /// <summary>Gets the selected runtime adapter.</summary>
    /// <value>The Godot HTTPRequest transport identifier.</value>
    public string Transport { get; init; } = "httprequest";

    /// <summary>Gets the resource path referenced by the client preload expression.</summary>
    /// <value>A project-local GDScript resource.</value>
    public string TransportPath { get; init; } = DefaultTransportPath;

    /// <summary>Gets whether to emit operation-specific request and response types alongside direct methods.</summary>
    /// <value>True by default. False keeps only the compact direct API.</value>
    public bool GenerateContracts { get; init; } = true;

    /// <summary>Gets whether generated operations publish safe per-attempt transport diagnostics.</summary>
    /// <value>False by default to preserve the client surface and existing transport contract.</value>
    public bool TransportDiagnostics { get; init; }
}
