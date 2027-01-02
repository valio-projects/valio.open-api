using Microsoft.OpenApi;
using NUnit.Framework;

namespace ValIO.Generators.TypeScript.Tests.TestHelpers;

/// <summary>Reads required parts of a parsed fixture and identifies the failing contract member in NUnit.</summary>
internal static class DocumentAssertions
{
    /// <summary>Gets one named declaration from the fixture's components.</summary>
    /// <param name="document">The parser output under test.</param>
    /// <param name="name">The original component name.</param>
    /// <returns>The exact schema object exposed by the reader.</returns>
    /// <exception cref="AssertionException">The component could not be resolved.</exception>
    public static IOpenApiSchema RequireSchema(this OpenApiDocument document, string name) =>
        document.Components?.Schemas?.TryGetValue(name, out var schema) == true && schema is not null
            ? schema
            : throw new AssertionException($"Missing schema at components.schemas.{name}.");

    /// <summary>Checks an inline or referenced property without masking a missing property map.</summary>
    /// <param name="schema">The contract that owns the property.</param>
    /// <param name="name">The property's wire name.</param>
    /// <returns>The property's original schema, preserving reference identity.</returns>
    /// <exception cref="AssertionException">The property has no schema.</exception>
    public static IOpenApiSchema RequireProperty(this IOpenApiSchema schema, string name) =>
        schema.Properties?.TryGetValue(name, out var property) == true && property is not null
            ? property
            : throw new AssertionException($"Missing property schema for '{name}'.");

    /// <summary>Finds the expected method by name without relying on dictionary order.</summary>
    /// <param name="document">The parsed OpenAPI document.</param>
    /// <param name="path">The endpoint's unexpanded path.</param>
    /// <param name="method">The HTTP operation explicitly under test.</param>
    /// <returns>The matching endpoint in the parsed fixture.</returns>
    /// <exception cref="AssertionException">The fixture has no matching operation.</exception>
    public static OpenApiOperation RequireOperation(this OpenApiDocument document, string path, HttpMethod method) =>
        document.Paths?.TryGetValue(path, out var item) == true &&
        item.Operations?.TryGetValue(method, out var operation) == true && operation is not null
            ? operation
            : throw new AssertionException($"Missing operation {method} {path}.");
}
