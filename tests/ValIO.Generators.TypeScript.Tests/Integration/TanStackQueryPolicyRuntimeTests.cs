using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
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
        var document = await OpenApiFixture.LoadAsync("TypeScript/query-policy-runtime.json");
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
        var document = await OpenApiFixture.LoadAsync("TypeScript/query-policy-runtime.json");
        var generated = await harness.RunAsync(document, Options());
        await GeneratedTypeScriptCompiler.Compile(generated.GeneratedFiles, "explicit query policies");
    }

    /// <summary>Provides the same projection to all unwrapped query scenarios.</summary>
    /// <returns>A consumer module that rejects failed HTTP results and returns the successful body verbatim.</returns>
    private static GeneratedFile UnwrapModule() => new("unwrap.ts", """
            type Success<R> = Extract<R, { isSuccessful: true }>;
            export function unwrap<R extends { isSuccessful: boolean; body?: unknown }>(response: R): Success<R>["body"] {
              if (!response.isSuccessful) throw new Error("failed response reached unwrap");
              return response.body as Success<R>["body"];
            }
            """);

    /// <summary>Verifies that a projected GET with mixed body and bodyless successes never caches undefined.</summary>
    /// <returns>A task completed after strict compilation and execution against a real query cache.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task UnwrappedGetCachesNoContentAsNullAndPreservesBodiesAndFailures()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/result-unwrap.json");
        document.Paths!["/notes"].Operations![HttpMethod.Get].Responses!["204"] =
            document.Paths!["/notes/{id}"].Operations![HttpMethod.Delete].Responses!["204"];
        var generated = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["axios"], QueryWrapper = "tanstack-react",
            TanStack = new() { ResultUnwrapName = "unwrap", ResultUnwrapPath = "../../unwrap.ts" }
        });
        generated.GeneratedFiles.Add(UnwrapModule());
        var hooks = generated.GeneratedFiles.Single(file => file.RelativePath.EndsWith("listNotes.query.ts", StringComparison.Ordinal));
        hooks.Content.Should().Contain("ListNotesQueryResult = Exclude<Extract<ListNotesResults, { isSuccessful: true }>[\"body\"], undefined> | null;");
        await GeneratedTypeScriptCompiler.Compile(generated.GeneratedFiles, "projected GET with an empty success variant");
        var output = await GeneratedTypeScriptRuntime.Run(generated, """
            const { QueryClient } = require('@tanstack/react-query');
            const hooks = require(path.join(root, 'api/listNotes/listNotes.query.js'));
            const client = new QueryClient();
            const request = (status, data) => ({
              request: { adapter: async config => ({ status, data, config, headers: {} }) }
            });
            (async () => {
              const empty = hooks.getListNotesQueryOptions({}, request(204, ''));
              assert.equal(await client.fetchQuery(empty), null);
              assert.equal(client.getQueryData(empty.queryKey), null);
              assert.equal(client.getQueryState(empty.queryKey).status, 'success');
              const pages = await client.fetchInfiniteQuery(hooks.getListNotesInfiniteQueryOptions({}, request(204, '')));
              assert.deepEqual(pages.pages, [null]);
              const notes = [{ id: 'one', text: 'first' }];
              assert.deepEqual(await client.fetchQuery(hooks.getListNotesQueryOptions({}, request(200, notes))), notes);
              await assert.rejects(client.fetchQuery(hooks.getListNotesQueryOptions({}, request(400, {}))),
                /failed response reached unwrap/);
              assert.deepEqual(client.getQueryData(empty.queryKey), notes);
              console.log('empty query success cached');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios", "@tanstack/react-query");
        output.Should().Contain("empty query success cached");
    }

    /// <summary>Checks projected queries against the same effective success variants as the generated Fetch client.</summary>
    /// <returns>Strict consumer checks and real QueryClient assertions for ordinary and infinite reads.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task UnwrappedQueriesCacheEmptyRangesHeadAndProtocolOverridesAsNull()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/bodyless-range-3.1.json");
        var paths = document.Paths!;
        // Isolate protocol overrides from any other explicitly empty successful response.
        paths["/range"].Operations![HttpMethod.Get].Responses!.Remove("202");
        var exact = paths["/exact"].Operations![HttpMethod.Get].Responses!;
        exact["204"] = exact["205"] = exact["200"];
        var empty = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        paths["/slow"] = empty.Paths!["/slow"];
        paths["/ping"] = empty.Paths["/ping"];
        paths["/ping"].Operations![HttpMethod.Post].Responses!["204"] = exact["200"];
        var generated = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"], QueryWrapper = "tanstack-react",
            TanStack = new() { ResultUnwrapName = "unwrap", ResultUnwrapPath = "../../unwrap.ts" }
        });
        generated.GeneratedFiles.Add(UnwrapModule());
        var consumer = new GeneratedFile("consumer.ts", """
            import type { ReadMixedQueryResult, InspectMixedQueryResult, ReadRangeQueryResult,
              ReadFallbackQueryResult, ReadExactQueryResult, SlowQueryResult, PingMutationResult } from './index';
            type Same<A, B> = [A, B] extends [B, A] ? true : false;
            type Expect<T extends true> = T;
            type Results = [
              Expect<Same<ReadMixedQueryResult, string | null>>,
              Expect<Same<InspectMixedQueryResult, null>>,
              Expect<Same<ReadRangeQueryResult, string | number | null>>,
              Expect<Same<ReadFallbackQueryResult, null>>,
              Expect<Same<ReadExactQueryResult, string | null>>,
              Expect<Same<SlowQueryResult, null>>,
              Expect<Same<PingMutationResult, undefined>>
            ];
            """);
        await GeneratedTypeScriptCompiler.Compile([.. generated.GeneratedFiles, consumer],
            "unwrapped success ranges, HEAD and protocol overrides", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(generated, """
            const { QueryClient } = require('@tanstack/react-query');
            const cache = new QueryClient({ defaultOptions: { queries: { retry: false } } });
            const hooks = name => require(path.join(root, 'api', name, name + '.query.js'));
            async function check(name, status, data) {
              const label = name + ' ' + status;
              const expected = data === undefined ? null : data;
              globalThis.fetch = async () => data === undefined
                ? new Response(null, { status }) : Response.json(data, { status });
              const api = hooks(name);
              const get = 'get' + name[0].toUpperCase() + name.slice(1);
              const query = api[get + 'QueryOptions']();
              assert.equal(await cache.fetchQuery(query), expected, label);
              assert.equal(cache.getQueryState(query.queryKey).status, 'success', label);
              assert.equal(cache.getQueryData(query.queryKey), expected, label);
              const pages = await cache.fetchInfiniteQuery(api[get + 'InfiniteQueryOptions']());
              assert.deepEqual(pages.pages, [expected], label);
            }
            (async () => {
              await check('readMixed', 200, '');
              await check('readMixed', 201);
              await check('readFallback', 299);
              await check('inspectMixed', 200);
              await check('inspectMixed', 201);
              await check('readRange', 201, 0);
              for (const status of [204, 205]) {
                await check('readRange', status);
                await check('readExact', status);
              }
              await check('slow', 204);
              globalThis.fetch = async () => new Response(null, { status: 204 });
              assert.equal(await hooks('ping').getPingMutationOptions().mutationFn(), undefined);
              globalThis.fetch = async () => Response.json('missing', { status: 404 });
              const failed = hooks('readMixed').getReadMixedQueryOptions();
              await assert.rejects(cache.fetchQuery(failed), /failed response reached unwrap/);
              assert.equal(cache.getQueryData(failed.queryKey), null);
              cache.clear();
              console.log('effective query results passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@tanstack/react-query");
        output.Should().Contain("effective query results passed");
    }

    /// <summary>Checks cursor validation and safe HTTP errors before exposing a projected page to TanStack.</summary>
    /// <returns>A task completed after compilation and execution with a local Axios adapter.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task UnwrappedQueriesRetainCursorsAndSafeFailures()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/query-policy-runtime.json");
        var options = Options();
        options.TanStack = new TypeScriptTanStackOptions
        {
            ResultUnwrapName = "unwrap",
            ResultUnwrapPath = "../../unwrap.ts",
        };
        var generated = await harness.RunAsync(document, options);
        generated.GeneratedFiles.Add(UnwrapModule());
        await GeneratedTypeScriptCompiler.Compile(generated.GeneratedFiles, "projected pages with cursor and error policies");
        var output = await GeneratedTypeScriptRuntime.Run(generated, """
            const hooks = require(path.join(root, 'api/listCredentials/listCredentials.query.js'));
            const page = { items: ['row'], vaultConfigured: true, nextAfterId: 'cursor/+?#%' };
            const context = { signal: new AbortController().signal, client: { getQueryData: () => undefined } };
            const options = (status, data) => hooks.getListCredentialsInfiniteQueryOptions({}, {
              request: { adapter: async config => ({ status, data, config, headers: {} }) }
            });
            (async () => {
              const valid = options(200, page);
              const body = await valid.queryFn(context);
              assert.deepEqual(body, page);
              assert.equal(valid.getNextPageParam(body, [body], undefined, []), page.nextAfterId);
              assert.equal(valid.getNextPageParam(body, [body], page.nextAfterId, []), undefined);
              await assert.rejects(valid.queryFn({ ...context, pageParam: page.nextAfterId }), {
                message: 'Credential metadata could not be loaded.', status: 0
              });
              await assert.rejects(options(403, { message: 'sensitive body' }).queryFn(context), {
                message: 'Credential metadata could not be loaded.', status: 403
              });
              console.log('projected query policies passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios", "@tanstack/react-query");
        output.Should().Contain("projected query policies passed");
    }

    /// <summary>Executes cache, refetch, pagination, cancellation and safe failure behavior against local HTTP.</summary>
    /// <returns>The asynchronous generated runtime contract gate.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task GeneratedQueries_CacheRefetchPageAndCancelWithoutCachingFailures()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/query-policy-runtime.json");
        var generated = await harness.RunAsync(document, Options());
        var output = await GeneratedTypeScriptRuntime.Run(generated, FixtureFile.Read("Runtime/TypeScript/query-policy-runtime.cjs"));
        output.Should().Contain("generated query policies passed");
    }
}
