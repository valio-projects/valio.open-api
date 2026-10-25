using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks explicit read-only, cursor and safe-error policies through generated clients and real TanStack Query.</summary>
[TestFixture]
public sealed class TanStackQueryPolicyRuntimeTests
{
    /// <summary>Creates policy independently from the generated output and operation-name heuristics.</summary>
    /// <returns>The Axios/Zod/React configuration for the public synthetic fixture.</returns>
    private static TypeScriptGenerationOptions Options() => new()
    {
        Transports = ["axios"], ValidationLibrary = "zod4", QueryWrapper = "tanstack-react",
        ReadOnlyOperations = ["queryGraph", "queryScopedGraph", "queryBodyPresence"],
        CursorPagination = new(StringComparer.Ordinal)
        {
            ["listCredentials"] = new() { CursorParameter = "afterId", NextCursorPath = "nextAfterId" },
            ["listProjects"] = new() { CursorParameter = "afterId", NextCursorPath = "paging.nextCursor", HasMorePath = "paging.hasMore" }
        },
        QueryErrorMessages = new(StringComparer.Ordinal)
        {
            ["listCredentials"] = "Credential metadata could not be loaded.",
            ["queryGraph"] = "Graph query could not be loaded."
        }
    };

    /// <summary>Ensures configured POSTs emit query hooks and opaque cursor code while ordinary POSTs remain mutations.</summary>
    /// <returns>The generated source and default-compatibility assertions.</returns>
    [Test]
    public async Task ExplicitPolicies_ChangeOnlyConfiguredOperations()
    {
        using var harness = new PipelineTestHarness();
        var document = await PipelineTestHarness.LoadDocumentAsync("query-policy-runtime.json");
        var configured = await harness.RunAsync(document, Options());
        var graph = configured.GeneratedFiles.Single(file => file.RelativePath.EndsWith("queryGraph.query.ts", StringComparison.Ordinal)).Content;
        graph.Should().Contain("useQueryGraph").And.Contain("getQueryGraphQueryOptions").And.NotContain("useMutation(");
        var graphKey = configured.GeneratedFiles.Single(file => file.RelativePath.EndsWith("queryGraph.query-keys.ts", StringComparison.Ordinal)).Content;
        graphKey.Should().Contain("\"POST\"").And.Contain("params.body");
        configured.GeneratedFiles.Single(file => file.RelativePath.EndsWith("queryScopedGraph.query-keys.ts", StringComparison.Ordinal)).Content
            .Should().Contain("params.route.project_id").And.NotContain("\"{project-id}\"");
        var credentials = configured.GeneratedFiles.Single(file => file.RelativePath.EndsWith("listCredentials.query.ts", StringComparison.Ordinal)).Content;
        credentials.Should().Contain("context.pageParam").And.Contain("string | undefined")
            .And.Contain("nextAfterId").And.Contain("allPageParams.includes(cursor)");
        var projects = configured.GeneratedFiles.Single(file => file.RelativePath.EndsWith("listProjects.query.ts", StringComparison.Ordinal)).Content;
        projects.Should().Contain("params.query").And.Contain("paging?.nextCursor");

        var ordinary = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["axios"], QueryWrapper = "tanstack-react" });
        ordinary.GeneratedFiles.Single(file => file.RelativePath.EndsWith("queryGraph.query.ts", StringComparison.Ordinal)).Content.Should().Contain("useMutation(");
        ordinary.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith("queryGraph.query-keys.ts", StringComparison.Ordinal));
    }

    /// <summary>Checks every generated module against the actual TypeScript and TanStack declarations.</summary>
    /// <returns>The asynchronous strict compiler gate.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ConfiguredPolicies_CompileAgainstNativeTypeScriptAndTanStack()
    {
        using var harness = new PipelineTestHarness();
        var document = await PipelineTestHarness.LoadDocumentAsync("query-policy-runtime.json");
        var generated = await harness.RunAsync(document, Options());
        await GeneratedTypeScriptCompiler.Compile(generated.GeneratedFiles, "explicit query policies");
    }

    /// <summary>Executes cache, refetch, pagination, cancellation and safe failure behavior against local HTTP.</summary>
    /// <returns>The asynchronous generated runtime contract gate.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task GeneratedQueries_CacheRefetchPageAndCancelWithoutCachingFailures()
    {
        using var harness = new PipelineTestHarness();
        var document = await PipelineTestHarness.LoadDocumentAsync("query-policy-runtime.json");
        var generated = await harness.RunAsync(document, Options());
        using var stream = typeof(TanStackQueryPolicyRuntimeTests).Assembly.GetManifestResourceStream("ValIO.Generators.TypeScript.Tests.TestData.query-policy-runtime.cjs")
            ?? throw new InvalidOperationException("Missing generated query runtime fixture.");
        using var reader = new StreamReader(stream);
        var output = await GeneratedTypeScriptRuntime.Run(generated, await reader.ReadToEndAsync());
        output.Should().Contain("generated query policies passed");
    }
}
