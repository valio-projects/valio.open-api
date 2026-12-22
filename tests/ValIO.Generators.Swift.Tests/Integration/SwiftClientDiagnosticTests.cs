using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.Swift.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Swift.Tests.Integration;

/// <summary>Verifies safe point-of-failure diagnostics in generated Swift HTTP clients.</summary>
[TestFixture]
public sealed class SwiftClientDiagnosticTests
{
    /// <summary>Checks that optional strings use distinct length checks before the request.</summary>
    /// <returns>A task that completes after rendering and checking the client.</returns>
    [Test]
    public async Task ValidatesEachDeclaredStringBoundBeforeSending()
    {
        using var harness = new SwiftPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var parameters = document.Paths!["/entries/{entry-id}"].Operations![HttpMethod.Get].Parameters!;
        var path = (OpenApiSchema)parameters.Single(p => p.Name == "entry-id").Schema!;
        path.MinLength = 3;
        var query = (OpenApiSchema)parameters.Single(p => p.Name == "query.value").Schema!;
        query.MinLength = 2;
        query.MaxLength = 8;
        var context = await harness.RunAsync(document);
        var source = context.GeneratedFiles.Single(file => file.Content.Contains("class EntriesApi", StringComparison.Ordinal)).Content;

        AssertInOrder(source,
            "guard entryId.unicodeScalars.count >= 3 else {",
            "throw URLError(.badURL, userInfo: [NSLocalizedDescriptionKey: \"getEntry.path.entry-id requires at least 3 characters\"])",
            "if let queryValue = queryValue {",
            "guard queryValue.unicodeScalars.count >= 2 else {",
            "throw URLError(.badURL, userInfo: [NSLocalizedDescriptionKey: \"getEntry.query.query.value requires at least 2 characters\"])",
            "guard queryValue.unicodeScalars.count <= 8 else {",
            "throw URLError(.badURL, userInfo: [NSLocalizedDescriptionKey: \"getEntry.query.query.value allows at most 8 characters\"])",
            "try await session.data");
        source.Split('\n').Where(line => line.Contains("throw ", StringComparison.Ordinal))
            .Should().NotContain(line => line.Contains("queryValue", StringComparison.Ordinal)
                || line.Contains("entryId", StringComparison.Ordinal));
    }

    /// <summary>Checks that unrelated response failures have separate exits and omit payload values.</summary>
    /// <returns>A task that completes after rendering and checking the client.</returns>
    [Test]
    public async Task SeparatesResponseFailuresAndSkipsMissingBodiesForNoContent()
    {
        using var harness = new SwiftPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var context = await harness.RunAsync(document);
        var source = context.GeneratedFiles.Single(file => file.Content.Contains("class EntriesApi", StringComparison.Ordinal)).Content;

        AssertInOrder(source,
            "guard let httpResponse = response as? HTTPURLResponse else {",
            "throw URLError(.badServerResponse, userInfo: [NSLocalizedDescriptionKey: \"getEntry.response expected an HTTP response\"])",
            "guard httpResponse.statusCode >= 200 else {",
            "getEntry.response.status expected a final status of at least 200",
            "guard httpResponse.statusCode < 300 else {",
            "getEntry.response.status expected a success status below 300",
            "guard !data.isEmpty else {",
            "throw DecodingError.dataCorrupted(DecodingError.Context(codingPath: [], debugDescription: \"getEntry.response.body expected non-empty JSON\"))",
            "return try decoder.decode(Entry.self, from: data)");
        source.Should().NotContain("\\(data)");
        source.Should().NotContain("ping.response.body");
    }

    /// <summary>Checks that binary responses may be empty and bypass JSON decoding.</summary>
    /// <returns>A task that completes after rendering and checking the client.</returns>
    [Test]
    public async Task AcceptsEmptyBinaryPayloadsAfterStatusChecks()
    {
        using var harness = new SwiftPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Validators/binary-response.json");
        var context = await harness.RunAsync(document);
        var source = context.GeneratedFiles.Single(file => file.Content.Contains("try await session.data", StringComparison.Ordinal)).Content;

        AssertInOrder(source, "guard httpResponse.statusCode >= 200 else {",
            "guard httpResponse.statusCode < 300 else {", "return data");
        source.Should().NotContain("data.isEmpty").And.NotContain("decoder.decode");
    }

    /// <summary>Verifies the order of emitted expressions while allowing formatting changes.</summary>
    /// <param name="source">The generated client file.</param>
    /// <param name="fragments">The expected ordered fragments.</param>
    private static void AssertInOrder(string source, params string[] fragments)
    {
        var start = 0;
        foreach (var fragment in fragments)
        {
            var index = source.IndexOf(fragment, start, StringComparison.Ordinal);
            index.Should().BeGreaterThanOrEqualTo(start, "expected {0} in {1}", fragment, source);
            start = index + fragment.Length;
        }
    }
}
