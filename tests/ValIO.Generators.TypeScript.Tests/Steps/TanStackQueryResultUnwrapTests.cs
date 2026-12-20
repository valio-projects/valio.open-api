using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Steps;

/// <summary>
/// Golden-file tests for the TanStack Query (React) hook files with and without the optional
/// <c>tanstack.resultUnwrapPath</c>/<c>resultUnwrapName</c> setting.
/// </summary>
/// <remarks>
/// The <c>default/*</c> snapshots were captured from the generator before the option existed, so they pin the
/// byte-for-byte output that every consumer without the option keeps receiving.
/// </remarks>
[TestFixture]
public class TanStackQueryResultUnwrapTests
{
    /// <summary>The shared pipeline harness for the fixture.</summary>
    private PipelineTestHarness _harness = null!;

    /// <summary>Creates the shared pipeline harness.</summary>
    [OneTimeSetUp]
    public void Setup() => _harness = new PipelineTestHarness();

    /// <summary>Disposes the shared pipeline harness.</summary>
    [OneTimeTearDown]
    public void Teardown() => _harness.Dispose();

    /// <summary>Without the option every hook file keeps the pre-existing output.</summary>
    /// <param name="operationFileName">The operation's file-name stem.</param>
    [TestCase("listNotes")]
    [TestCase("createNote")]
    [TestCase("deleteNote")]
    [TestCase("archiveNote")]
    public async Task NoUnwrapOption_HookFile_MatchesDefaultSnapshot(string operationFileName)
    {
        var files = await GenerateAsync(DefaultOptions());

        Snapshot.Match(FindFile(files, $"{operationFileName}.query.ts"), $"TanStackQueryStep/default/{operationFileName}");
    }

    /// <summary>With the option the hook files unwrap the client result (query, infinite query, mutation).</summary>
    /// <param name="operationFileName">The operation's file-name stem.</param>
    [TestCase("listNotes")]
    [TestCase("createNote")]
    [TestCase("deleteNote")]
    public async Task UnwrapOption_HookFile_MatchesUnwrapSnapshot(string operationFileName)
    {
        var files = await GenerateAsync(DefaultOptions(UnwrapOptions()));

        Snapshot.Match(FindFile(files, $"{operationFileName}.query.ts"), $"TanStackQueryStep/unwrap/{operationFileName}");
    }

    /// <summary>
    /// The unwrap function is imported by its normalised specifier and finishes every <c>queryFn</c>/<c>mutationFn</c>;
    /// the hook data becomes the success body.
    /// </summary>
    [Test]
    public async Task UnwrapOption_QueryAndMutation_UnwrapClientResult()
    {
        var files = await GenerateAsync(DefaultOptions(UnwrapOptions()));

        var listNotes = FindFile(files, "listNotes.query.ts");
        listNotes.Should().Contain("import { unwrapValioResult } from \"#api/valio\";");
        listNotes.Should().Contain("export type ListNotesQueryResult = Extract<ListNotesResults, { isSuccessful: true }>[\"body\"];");
        listNotes.Should().Contain("UseQueryOptions<ListNotesQueryResult, Error, TData, readonly unknown[]>");
        listNotes.Should().Contain("export const useListNotes = <TData = ListNotesQueryResult>(");
        listNotes.Should().Contain("UseInfiniteQueryOptions<ListNotesQueryResult, Error, TData, readonly unknown[], number>");
        listNotes.Should().Contain("export const useListNotesInfinite = <TData = InfiniteData<ListNotesQueryResult>>(");
        CountOccurrences(listNotes, ").then(unwrapValioResult)").Should().Be(2, "both queryFn (useQuery and useInfiniteQuery) unwrap");

        var createNote = FindFile(files, "createNote.query.ts");
        createNote.Should().Contain("export type CreateNoteMutationResult = Extract<CreateNoteResults, { isSuccessful: true }>[\"body\"];");
        createNote.Should().Contain("UseMutationOptions<CreateNoteMutationResult, Error, CreateNoteParams>");
        CountOccurrences(createNote, ").then(unwrapValioResult)").Should().Be(1);
    }

    /// <summary>
    /// An operation without any response body has no result union to unwrap: its hook file is byte-identical to the
    /// output without the option and does not import the unwrap function.
    /// </summary>
    [Test]
    public async Task UnwrapOption_OperationWithoutResponseBody_KeepsDefaultHookFile()
    {
        var defaultFiles = await GenerateAsync(DefaultOptions());
        var unwrapFiles = await GenerateAsync(DefaultOptions(UnwrapOptions()));

        FindFile(unwrapFiles, "archiveNote.query.ts").Should().Be(FindFile(defaultFiles, "archiveNote.query.ts"));
        FindFile(unwrapFiles, "archiveNote.query.ts").Should().NotContain("unwrapValioResult");
    }

    /// <summary>The option changes only <c>*.query.ts</c> files: clients, results, params and keys stay identical.</summary>
    [Test]
    public async Task UnwrapOption_ChangesOnlyHookFiles()
    {
        var defaultFiles = await GenerateAsync(DefaultOptions());
        var unwrapFiles = await GenerateAsync(DefaultOptions(UnwrapOptions()));

        unwrapFiles.Keys.Should().BeEquivalentTo(defaultFiles.Keys);
        foreach (var (path, content) in defaultFiles.Where(entry => !entry.Key.EndsWith(".query.ts", StringComparison.Ordinal)))
            unwrapFiles[path].Should().Be(content, $"{path} must not depend on the unwrap option");
    }

    /// <summary>A half-configured option (path without name) does not change the output.</summary>
    [Test]
    public async Task UnwrapOption_WithoutName_KeepsDefaultOutput()
    {
        var defaultFiles = await GenerateAsync(DefaultOptions());
        var partialFiles = await GenerateAsync(DefaultOptions(new TypeScriptTanStackOptions { ResultUnwrapPath = "#api/valio.ts" }));

        partialFiles.Should().BeEquivalentTo(defaultFiles);
    }

    /// <summary>The descriptor parses the nested <c>tanstack</c> object and validates it.</summary>
    [Test]
    public void TypeScriptOptionsDescriptor_TanStackResultUnwrap_ParsedAndValidated()
    {
        var descriptor = new TypeScriptOptionsDescriptor();

        var parsed = descriptor.ParseOptions(
            ParseRaw("{\"queryWrapper\":\"tanstack-react\",\"tanstack\":{\"resultUnwrapPath\":\"#api/valio.ts\",\"resultUnwrapName\":\"unwrapValioResult\"}}"),
            out var errors);
        errors.Should().BeEmpty();
        var tanStack = parsed.Should().BeOfType<TypeScriptGenerationOptions>().Subject.TanStack;
        tanStack.Should().NotBeNull();
        tanStack!.ResultUnwrapPath.Should().Be("#api/valio.ts");
        tanStack.ResultUnwrapName.Should().Be("unwrapValioResult");

        descriptor.ParseOptions(ParseRaw("{\"queryWrapper\":\"tanstack-react\"}"), out _)
            .Should().BeOfType<TypeScriptGenerationOptions>()
            .Which.TanStack.Should().BeNull();

        descriptor.ParseOptions(ParseRaw("{\"queryWrapper\":\"tanstack-react\",\"tanstack\":{\"resultUnwrapPath\":\"#api/valio.ts\"}}"), out var partialErrors);
        partialErrors.Should().ContainSingle(error => error.Contains("resultUnwrapName", StringComparison.Ordinal));

        descriptor.ParseOptions(ParseRaw("{\"queryWrapper\":\"tanstack-vue\",\"tanstack\":{\"resultUnwrapPath\":\"#api/valio.ts\",\"resultUnwrapName\":\"unwrapValioResult\"}}"), out var wrapperErrors);
        wrapperErrors.Should().ContainSingle(error => error.Contains("tanstack-react", StringComparison.Ordinal));
    }

    /// <summary>Builds the TanStack React options used by every test of the fixture.</summary>
    /// <param name="tanStack">The optional TanStack Query wrapper settings.</param>
    /// <returns>The generation options.</returns>
    private static TypeScriptGenerationOptions DefaultOptions(TypeScriptTanStackOptions? tanStack = null) => new()
    {
        Transports = ["axios"],
        QueryWrapper = TypeScriptOptionIds.QueryWrapper.TanStackReact,
        ValidationLibrary = TypeScriptOptionIds.Validation.Zod4,
        TanStack = tanStack,
    };

    /// <summary>The unwrap settings used by the PIN admin: a path with a <c>.ts</c> extension and a named export.</summary>
    /// <returns>The TanStack Query wrapper settings.</returns>
    private static TypeScriptTanStackOptions UnwrapOptions() => new()
    {
        ResultUnwrapPath = "#api/valio.ts",
        ResultUnwrapName = "unwrapValioResult",
    };

    /// <summary>Parses a raw options JSON object into the dictionary the descriptor receives.</summary>
    /// <param name="json">The options object.</param>
    /// <returns>The raw options keyed by name.</returns>
    private static Dictionary<string, JsonElement> ParseRaw(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
    }

    /// <summary>Counts the non-overlapping occurrences of <paramref name="fragment"/> in <paramref name="text"/>.</summary>
    /// <param name="text">The text to search.</param>
    /// <param name="fragment">The fragment to count.</param>
    /// <returns>The number of occurrences.</returns>
    private static int CountOccurrences(string text, string fragment) =>
        (text.Length - text.Replace(fragment, string.Empty, StringComparison.Ordinal).Length) / fragment.Length;

    /// <summary>Runs the pipeline over <c>result-unwrap.json</c>.</summary>
    /// <param name="options">The generation options.</param>
    /// <returns>Generated file contents keyed by their forward-slash relative path.</returns>
    private async Task<IReadOnlyDictionary<string, string>> GenerateAsync(TypeScriptGenerationOptions options)
    {
        var document = await OpenApiFixture.LoadAsync("TypeScript/result-unwrap.json");
        var context = await _harness.RunAsync(document, options);

        return context.GeneratedFiles.ToDictionary(
            file => file.RelativePath.Replace('\\', '/'),
            file => file.Content,
            StringComparer.Ordinal);
    }

    /// <summary>Finds the single generated file whose path ends with <paramref name="fileName"/>.</summary>
    /// <param name="files">The generated files keyed by relative path.</param>
    /// <param name="fileName">The file name to look up, e.g. <c>listNotes.query.ts</c>.</param>
    /// <returns>The file content.</returns>
    private static string FindFile(IReadOnlyDictionary<string, string> files, string fileName) =>
        files.Single(entry => entry.Key.EndsWith($"/{fileName}", StringComparison.Ordinal)).Value;
}
