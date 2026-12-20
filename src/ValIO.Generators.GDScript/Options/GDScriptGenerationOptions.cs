namespace ValIO.Generators.GDScript.Options;

/// <summary>Describes the engine stack and the injectable transport used by generated clients.</summary>
public sealed class GDScriptGenerationOptions
{
    /// <summary>Defines the default runtime location relative to the Godot project.</summary>
    public const string DefaultTransportPath = "res://addons/valio/valio_transport.gd";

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
}
