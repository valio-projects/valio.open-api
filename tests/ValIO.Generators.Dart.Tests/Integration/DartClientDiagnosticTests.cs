using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.Dart.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Dart.Tests.Integration;

/// <summary>Verifies safe point-of-failure diagnostics in generated Dart HTTP clients.</summary>
[TestFixture]
public sealed class DartClientDiagnosticTests
{
    /// <summary>Checks that optional strings use distinct length checks before the request.</summary>
    /// <returns>A task that completes after rendering and checking the client.</returns>
    [Test]
    public async Task ValidatesEachDeclaredStringBoundBeforeSending()
    {
        using var harness = new DartPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var parameters = document.Paths!["/entries/{entry-id}"].Operations![HttpMethod.Get].Parameters!;
        var path = (OpenApiSchema)parameters.Single(p => p.Name == "entry-id").Schema!;
        path.MinLength = 3;
        var query = (OpenApiSchema)parameters.Single(p => p.Name == "query.value").Schema!;
        query.MinLength = 2;
        query.MaxLength = 8;
        var context = await harness.RunAsync(document);
        var source = context.GeneratedFiles.Single(file => file.Content.Contains("class EntriesService", StringComparison.Ordinal)).Content;

        AssertInOrder(source,
            "if (entryId.runes.length < 3) {",
            "throw ArgumentError('getEntry.path.entry-id requires at least 3 characters');",
            "if (queryValue != null) {",
            "if (queryValue.runes.length < 2) {",
            "throw ArgumentError('getEntry.query.query.value requires at least 2 characters');",
            "if (queryValue.runes.length > 8) {",
            "throw ArgumentError('getEntry.query.query.value allows at most 8 characters');",
            "await _dio.get");
        source.Split('\n').Where(line => line.Contains("throw ", StringComparison.Ordinal))
            .Should().NotContain(line => line.Contains("queryValue", StringComparison.Ordinal)
                || line.Contains("entryId", StringComparison.Ordinal));
    }

    /// <summary>Checks that unrelated response failures have separate exits and omit payload values.</summary>
    /// <returns>A task that completes after rendering and checking the client.</returns>
    [Test]
    public async Task SeparatesResponseFailuresAndSkipsMissingBodiesForNoContent()
    {
        using var harness = new DartPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var context = await harness.RunAsync(document);
        var source = context.GeneratedFiles.Single(file => file.Content.Contains("class EntriesService", StringComparison.Ordinal)).Content;

        AssertInOrder(source,
            "if (response.data == null) {",
            "throw FormatException('getEntry.response.body is required');",
            "if (response.data is! Entry) {",
            "throw FormatException('getEntry.response.body expected ${Entry}');",
            "return response.data;");
        source.Should().Contain("if (response.data is! List<Entry>) {");
        source.Should().NotContain("${response.data}");
        source.Should().NotContain("ping.response.body");
    }

    /// <summary>Checks that a nullable payload accepts null and still validates non-null data.</summary>
    /// <returns>A task that completes after rendering and checking the client.</returns>
    [Test]
    public async Task AcceptsNullBeforeCheckingNullableListType()
    {
        using var harness = new DartPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var response = document.Paths!["/entries"].Operations![HttpMethod.Get].Responses!["200"];
        var array = (OpenApiSchema)response.Content!["application/json"].Schema!;
        array.Type |= JsonSchemaType.Null;
        var context = await harness.RunAsync(document);
        var source = context.GeneratedFiles.Single(file => file.Content.Contains("class EntriesService", StringComparison.Ordinal)).Content;

        AssertInOrder(source, "Future<List<Entry>?> listEntries(", "if (response.data == null) {",
            "return null;", "if (response.data is! List<Entry>) {",
            "throw FormatException('listEntries.response.body expected ${List<Entry>}');");
        source.Should().NotContain("listEntries.response.body is required");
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
