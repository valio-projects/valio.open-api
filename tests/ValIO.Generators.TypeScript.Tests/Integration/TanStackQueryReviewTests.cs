using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks that framework hooks keep the selected client's options, cancellation and query cache contracts.</summary>
[TestFixture]
public sealed class TanStackQueryReviewTests
{
    /// <summary>Checks signal placement in non-React hooks and the extra Ky argument after its injected client.</summary>
    /// <param name="framework">The framework wrapper to generate.</param>
    /// <returns>The generation and emitted signature checks.</returns>
    [TestCase("tanstack-vue")]
    [TestCase("tanstack-angular")]
    [TestCase("tanstack-solid")]
    [TestCase("tanstack-svelte")]
    public async Task FrameworkHooksForwardCancellationAndOptionalCallObservers(string framework)
    {
        var plain = await Generate(framework, "fetch", false);
        var read = Module(plain, "ping");
        read.Should().MatchRegex(@"ping\(\s*undefined,\s*context\.signal\s*\)\.then\(\(\) => null\)")
            .And.NotContain("callOptions").And.NotContain("request?:");
        Module(plain, "resetState").Should().Contain("resetState()").And.NotContain(".then(() => null)");

        var fetch = await Generate(framework, "fetch", true);
        Module(fetch, "ping").Should().Contain("request?: Parameters<typeof ping>[0]")
            .And.MatchRegex(@"ping\(\s*request,\s*context\.signal\s*\)");
        Module(fetch, "resetState").Should().Contain("resetState(request)");

        var ky = await Generate(framework, "ky", true);
        var argument = framework == "tanstack-vue" ? @"unref\(params\)" : "params";
        Module(ky, "readItem").Should().Contain("callOptions?: Parameters<typeof readItem>[4]")
            .And.MatchRegex($@"readItem\(\s*{argument},\s*request,\s*context\.signal,\s*undefined,\s*callOptions\s*\)");
        Module(ky, "resetState").Should().Contain("callOptions?: Parameters<typeof resetState>[3]")
            .And.MatchRegex(@"resetState\(\s*request,\s*undefined,\s*undefined,\s*callOptions\s*\)");
    }

    /// <summary>Executes generated callbacks and the Fetch transport with only the UI hook registration replaced.</summary>
    /// <param name="framework">The framework that registers the query and mutation callbacks.</param>
    /// <returns>Assertions for empty query data, HEAD result envelopes, observer events and in-flight cancellation.</returns>
    [TestCase("tanstack-vue")]
    [TestCase("tanstack-angular")]
    [TestCase("tanstack-solid")]
    [TestCase("tanstack-svelte")]
    [Category("NodeIntegration")]
    public async Task FrameworkCallbacksReachFetchAndAbortInFlight(string framework)
    {
        var context = await Generate(framework, "fetch", true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const loadDependency = nativeModuleLoader._load;
            const register = options => typeof options === "function" ? options() : options;
            nativeModuleLoader._load = function(request, ...args) {
              if (request === "vue") return { computed: read => read(), unref: value => value };
              if (request.startsWith("@tanstack/")) return {
                useQuery: register, injectQuery: register, createQuery: register,
                useMutation: register, injectMutation: register, createMutation: register
              };
              return loadDependency.call(this, request, ...args);
            };
            const { usePing } = require(path.join(root, "api/ping/ping.query.js"));
            const { useInspectPing } = require(path.join(root, "api/inspectPing/inspectPing.query.js"));
            const { useResetState } = require(path.join(root, "api/resetState/resetState.query.js"));
            nativeModuleLoader._load = loadDependency;
            const events = [];
            const request = { onValioDiagnostic(event) { events.push(event.code); } };
            const query = usePing({ retry: false }, request);
            const mutation = useResetState(undefined, request);
            const controller = new AbortController();
            const signal = controller.signal;
            (async () => {
              globalThis.fetch = async (_, init) => {
                assert.ok(!("onValioDiagnostic" in init));
                if (init.method === "GET") assert.equal(init.signal, signal);
                return new Response(null, { status: 204 });
              };
              assert.equal(query.retry, false);
              assert.equal(await query.queryFn({ signal }), null);
              assert.deepEqual(await useInspectPing().queryFn({ signal }),
                { status: 204, body: undefined, isSuccessful: true, isFailed: false });
              assert.equal(await mutation.mutationFn(), undefined);
              assert.deepEqual(events, ["request_sent", "response_received", "request_sent", "response_received"]);
              globalThis.fetch = (_, init) => new Promise((resolve, reject) => {
                assert.equal(init.signal, signal);
                init.signal.addEventListener("abort", () => reject(init.signal.reason), { once: true });
                controller.abort();
              });
              await assert.rejects(query.queryFn({ signal }), error =>
                error.diagnostic?.code === "cancelled" && error.cause === signal.reason);
              assert.deepEqual(events.slice(-2), ["request_sent", "cancelled"]);
              console.log("framework cancellation passed");
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);
        output.Should().Contain("framework cancellation passed");
    }

    /// <summary>Compiles callback consumers and exercises a real TanStack query cache with controlled transport responses.</summary>
    /// <param name="transport">The selected client whose argument order the wrapper must preserve.</param>
    /// <returns>Strict TypeScript and real React Query runtime assertions.</returns>
    [TestCase("axios")]
    [TestCase("fetch")]
    [TestCase("ky")]
    [Category("NodeIntegration")]
    public async Task ReactHooksForwardObserversWithoutChangingCacheIdentity(string transport)
    {
        var context = await Generate("tanstack-react", transport, true);
        var slot = transport == "ky" ? "callOptions" : "request";
        var consumer = new GeneratedFile("hook-consumer.ts", $$"""
            import { getPingQueryOptions, type PingQueryResult } from "./api/ping/ping.query";
            import { getReadItemInfiniteQueryOptions } from "./api/readItem/readItem.query";
            import { getResetStateMutationOptions, type ResetStateMutationResult } from "./api/resetState/resetState.query";
            import { getWriteItemMutationOptions } from "./api/writeItem/writeItem.query";
            const cached: PingQueryResult = null;
            const mutated: ResetStateMutationResult = undefined;
            getPingQueryOptions({ {{slot}}: { onValioDiagnostic(event) { void event.stage; } } });
            getReadItemInfiniteQueryOptions({ id: "a" }, { {{slot}}: { onValioDiagnostic(event) { void event.stage; } } });
            getResetStateMutationOptions({ {{slot}}: { onValioDiagnostic(event) { void event.stage; } } });
            getWriteItemMutationOptions({ {{slot}}: { onValioDiagnostic(event) { void event.stage; } } });
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer], transport + " hook observers");
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { QueryClient } = require("@tanstack/react-query");
            const transport = "__transport__";
            const observed = { onValioDiagnostic() {} };
            const options = transport === "ky" ? { callOptions: observed } : { request: observed };
            const calls = new Map();
            const load = name => {
              const file = path.join(root, "api", name, name);
              require(file + "." + transport + ".js")[name] = async (...args) => {
                calls.set(name, args);
                if (name === "readItem") throw Object.assign(new Error("private body"), { status: 501 });
              };
              return require(file + ".query.js");
            };
            const ping = load("ping");
            const reset = load("resetState");
            const read = load("readItem");
            const write = load("writeItem");
            const signal = new AbortController().signal;
            const item = { id: "a" };
            (async () => {
              const cache = new QueryClient();
              const query = ping.getPingQueryOptions(options);
              assert.deepEqual(query.queryKey, ping.getPingQueryOptions().queryKey);
              assert.equal(await cache.fetchQuery(query), null);
              assert.equal(cache.getQueryData(query.queryKey), null);
              assert.equal(cache.getQueryState(query.queryKey).status, "success");
              assert.ok(calls.get("ping")[1] instanceof AbortSignal);
              const pages = await cache.fetchInfiniteQuery(ping.getPingInfiniteQueryOptions(options));
              assert.deepEqual(pages.pages, [null]);
              const failure = read.getReadItemInfiniteQueryOptions(item, options);
              await assert.rejects(failure.queryFn({ signal }), error =>
                error.message === "Read failed" && error.status === 0 && !("cause" in error));
              assert.equal(calls.get("readItem")[2], signal);
              assert.equal(await reset.getResetStateMutationOptions(options).mutationFn(), undefined);
              await write.getWriteItemMutationOptions(options).mutationFn(item);
              assert.equal(calls.get("writeItem")[0], item);
              for (const [name, args] of calls) {
                const index = name.endsWith("Item") ? 1 : 0;
                assert.equal(args[index + (transport === "ky" ? 3 : 0)], observed);
                if (transport === "ky") assert.equal(args[index + 2], undefined);
              }
              cache.clear();
              console.log("hook observer contract passed");
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """.Replace("__transport__", transport, StringComparison.Ordinal),
            transport == "fetch" ? ["@tanstack/react-query"] : ["@tanstack/react-query", transport]);
        output.Should().Contain("hook observer contract passed");
    }

    /// <summary>Ensures diagnostic wrappers retain issued validation issues without trusting arbitrary error causes.</summary>
    /// <returns>The query and prefetch assertions with generated Fetch validation enabled.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task DiagnosticErrorsPreserveOnlyIssuedValidationFailures()
    {
        var context = await Generate("tanstack-react", "fetch", true, detailed: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { QueryClient } = require("@tanstack/react-query");
            const query = require(path.join(root, "api/readItem/readItem.query.js"));
            const { ValioValidationError, valioQueryFailure, valioPrefetchFailure } = require(path.join(root, "runtime/validation.js"));
            const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
            const item = { id: "a" };
            const events = [];
            const options = { request: { onValioDiagnostic(event) { events.push(event.code); } } };
            const check = error => {
              assert.ok(error instanceof ValioValidationError);
              assert.equal(error.message, "Read failed");
              assert.equal(error.status, 200);
              assert.equal(error.issues[0].path, "response.body.count");
              assert.ok(!JSON.stringify(error).includes("private body"));
              assert.ok(!("cause" in error));
              return true;
            };
            (async () => {
              globalThis.fetch = async () => Response.json({ count: "private body" });
              await assert.rejects(client.fetchQuery(query.getReadItemQueryOptions(item, options)), check);
              await assert.rejects(query.prefetchReadItemQuery(client, item, options), check);
              assert.ok(events.includes("response_validation_failed"));
              let reads = 0;
              const getter = { get cause() { reads++; throw new Error("private body"); } };
              const forged = { cause: new ValioValidationError({ status: 501, path: "private body" }, []) };
              for (const error of [getter, forged]) {
                assert.equal(valioQueryFailure(error, "Read failed").status, 0);
                assert.equal(valioPrefetchFailure(error), undefined);
              }
              assert.equal(reads, 0);
              client.clear();
              console.log("trusted diagnostic causes passed");
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@tanstack/react-query");
        output.Should().Contain("trusted diagnostic causes passed");
    }

    /// <summary>Finds one hook module by operation ID.</summary>
    /// <param name="context">The completed generator invocation.</param>
    /// <param name="operation">The ID of the requested operation.</param>
    /// <returns>The emitted TypeScript source without any normalization.</returns>
    private static string Module(GenerationContext context, string operation) =>
        context.GeneratedFiles.Single(file => file.RelativePath == $"api/{operation}/{operation}.query.ts").Content;

    /// <summary>Generates void, HEAD and parameterized reads and mutations for one wrapper and transport.</summary>
    /// <param name="wrapper">The selected TanStack framework.</param>
    /// <param name="transport">The generated client transport.</param>
    /// <param name="diagnostics">Whether transport callbacks are enabled.</param>
    /// <param name="detailed">Whether to generate structured validation and schema checks.</param>
    /// <returns>The generated SDK used by the compile and runtime checks.</returns>
    private static async Task<GenerationContext> Generate(string wrapper, string transport, bool diagnostics, bool detailed = false)
    {
        const string contract = """
            {
              "openapi":"3.1.0", "info":{"title":"Hook contracts","version":"1"},
              "paths":{
                "/ping":{
                  "get":{"operationId":"ping","responses":{"204":{"description":"OK"}}},
                  "head":{"operationId":"inspectPing","responses":{"2XX":{"description":"Probe",
                    "content":{"application/json":{"schema":{"type":"string"}}}}}},
                  "post":{"operationId":"resetState","responses":{"204":{"description":"OK"}}}
                },
                "/items/{id}":{
                  "parameters":[{"in":"path","name":"id","required":true,"schema":{"type":"string"}}],
                  "get":{"operationId":"readItem","responses":{"200":{"description":"OK","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Item"}}}}}},
                  "put":{"operationId":"writeItem","responses":{"204":{"description":"OK"}}}
                }
              },
              "components":{"schemas":{"Item":{"type":"object","required":["count"],"properties":{"count":{"type":"integer"}}}}}
            }
            """;
        using var harness = new PipelineTestHarness();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var document = await OpenApiDocument.LoadAsync(stream, "json");
        document.Diagnostic?.Errors.Should().BeEmpty();
        var options = new TypeScriptGenerationOptions
        {
            Transports = [transport],
            QueryWrapper = wrapper,
            TransportDiagnostics = diagnostics,
            DetailedValidation = detailed
        };
        if (wrapper == "tanstack-react")
            options.QueryErrorMessages.Add("readItem", "Read failed");
        return await harness.RunAsync(document.Document!, options);
    }
}
