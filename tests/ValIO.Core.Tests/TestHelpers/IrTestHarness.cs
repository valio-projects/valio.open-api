using System.Text;
using Microsoft.OpenApi;
using ValIO.Core.IR;
using ValIO.Core.IR.Builders;
using ValIO.Core.Services;

namespace ValIO.Core.Tests.TestHelpers;

/// <summary>
/// Builds the IR through the actual JSON reader so fixtures exercise version-specific
/// nullable and reference normalization before the generator sees the schema.
/// </summary>
internal static class IrTestHarness
{
    /// <summary>Parses an inline JSON fixture with the OpenAPI reader.</summary>
    /// <param name="json">The complete OpenAPI document.</param>
    /// <returns>The reader's document before IR construction.</returns>
    /// <exception cref="InvalidOperationException">The reader did not produce a document.</exception>
    public static async Task<OpenApiDocument> LoadAsync(string json)
    {
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var result = await OpenApiDocument.LoadAsync(ms, "json");
        return result.Document
            ?? throw new InvalidOperationException(
                "Failed to parse OpenAPI document: " +
                (result.Diagnostic?.Errors.FirstOrDefault()?.Message ?? "unknown error"));
    }

    /// <summary>Builds a fixture document with the default naming policy.</summary>
    /// <param name="json">OpenAPI input to normalize.</param>
    /// <returns>The intermediate document with resolved references.</returns>
    /// <exception cref="InvalidOperationException">The input did not produce an OpenAPI document.</exception>
    public static async Task<IrDocument> BuildIrAsync(string json)
    {
        var doc = await LoadAsync(json);
        var resolver = new SchemaResolver(doc);
        var converter = new NamingConverter();
        return new IrBuilder(resolver, converter).BuildFromOpenApi(doc);
    }

    /// <summary>
    /// Applies configured prefixes and suffixes during IR naming.
    /// </summary>
    /// <param name="json">OpenAPI input to normalize.</param>
    /// <param name="affixOptions">The same affix policy used for declarations and references.</param>
    /// <returns>The intermediate document with renamed symbols.</returns>
    /// <exception cref="InvalidOperationException">The input did not produce an OpenAPI document.</exception>
    public static async Task<IrDocument> BuildIrAsync(string json, NameAffixOptions affixOptions)
    {
        var doc = await LoadAsync(json);
        var resolver = new SchemaResolver(doc);
        var converter = new NamingConverter();
        return new IrBuilder(resolver, converter).BuildFromOpenApi(doc, warnings: null, affixOptions: affixOptions);
    }
}
