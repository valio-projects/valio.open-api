namespace ValIO.Generators.TypeScript.Options;

/// <summary>Configures opaque cursor pagination without inventing HTTP parameter or response semantics.</summary>
public sealed class TypeScriptCursorPaginationOptions
{
    /// <summary>Gets or sets the original OpenAPI name of an optional string query parameter.</summary>
    /// <value>The exact wire parameter name; its generated member name is resolved from the operation.</value>
    public string CursorParameter { get; set; } = string.Empty;

    /// <summary>Gets or sets the dot-separated cursor field path relative to a successful response body.</summary>
    /// <value>A bounded schema-backed path whose terminal value is string, optionally nullable or absent.</value>
    public string NextCursorPath { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional boolean continuation field path in the successful response body.</summary>
    /// <value>Null when cursor presence alone determines continuation.</value>
    public string? HasMorePath { get; set; }
}
