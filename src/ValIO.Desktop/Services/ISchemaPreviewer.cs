namespace ValIO.Desktop.Services;

/// <summary>
/// Reads just enough of a selected OpenAPI document to display its
/// title / version / counts in the UI. Errors are reported as null preview;
/// the caller decides whether to show a snackbar.
/// </summary>
public interface ISchemaPreviewer
{
    /// <summary>Reads preview metadata without running code generation.</summary>
    /// <param name="path">Path to the selected local schema.</param>
    /// <param name="ct">Cancellation requested by the caller when a new selection replaces the old one.</param>
    /// <returns>Document metadata, or null when the document cannot be previewed.</returns>
    Task<SchemaPreview?> PreviewAsync(string path, CancellationToken ct = default);
}
