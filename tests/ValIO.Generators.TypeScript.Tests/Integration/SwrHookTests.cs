using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Swr.Ast.Builders;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the SWR 2 wrapper through the public generator, real library declarations and React.</summary>
[TestFixture]
public sealed class SwrHookTests
{
    /// <summary>Checks opt-in behavior, transport resolution, custom layout, affixes and barrel discovery.</summary>
    /// <returns>The generation and AST assertions.</returns>
    [Test]
    public async Task SwrUsesTheResolvedClientAndTheSharedModulePipeline()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var defaults = await harness.RunAsync(document, new TypeScriptGenerationOptions());
        defaults.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith(".swr.ts", StringComparison.Ordinal));
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            QueryWrapper = "swr", QueryTransport = "ky", Transports = ["fetch"], TransportDiagnostics = true,
        }, new FileOrganization { ClientsPath = "generated/clients", ModelsPath = "types" },
            new NamingConventions { MethodSuffix = "ForShop" });

        const string stem = "generated/clients/getUserById/getUserById";
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == stem + ".ky.ts");
        var source = context.GeneratedFiles.Single(file => file.RelativePath == stem + ".swr.ts").Content;
        source.Should().Contain("import useSWR from \"swr\"").And.Contain("from \"./getUserById.ky\"")
            .And.Contain("useGetUserByIdForShop").And.Contain("options?.callOptions")
            .And.NotContain("from \"./getUserById.fetch\"").And.NotContain("AbortController")
            .And.NotContain("JSON.stringify").And.NotContain("catch (");
        context.GeneratedFiles.Single(file => file.RelativePath == "index.ts").Content.Should().Contain(stem + ".swr");
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith(".query.ts", StringComparison.Ordinal));

        var operation = context.IrDocument.Clients.SelectMany(client => client.Operations)
            .Single(candidate => candidate.OriginalMethodName == "getUserById");
        var module = new SwrHookAstBuilder(new NamingConverter(), "ky", true).BuildHookSourceFile(operation, false);
        var hook = module.Declarations.OfType<FunctionDeclarationNode>().Single(fn => fn.Name.Name.StartsWith("use", StringComparison.Ordinal));
        var body = hook.Body!.Statements.Single().Should().BeOfType<ReturnStatementNode>().Which;
        var swr = body.Value.Should().BeOfType<CallExpressionNode>().Which;
        swr.TypeArguments.Should().HaveCount(2);
        swr.Arguments[0].Should().BeOfType<ConditionalExpressionNode>();
        var fetcher = swr.Arguments[1].Should().BeOfType<ArrowFunctionExpressionNode>().Which;
        fetcher.BodyExpression.Should().BeOfType<CallExpressionNode>().Which.Arguments.Should().HaveCount(5);
    }

    /// <summary>Checks typed and empty success variants against the actual SWR and client declarations.</summary>
    /// <param name="transport">The transport whose native request and client types must be preserved.</param>
    /// <param name="diagnostics">Whether the transport also accepts a diagnostic observer.</param>
    /// <returns>The compiler assertion over all emitted modules and the consumer.</returns>
    [Category("NodeIntegration")]
    [TestCase("fetch", true)]
    [TestCase("axios", true)]
    [TestCase("ky", true)]
    [TestCase("ky", false)]
    public async Task SwrPreservesReadResultsAndMutationVariables(string transport, bool diagnostics)
    {
        var context = await Generate(transport, diagnostics);
        var files = context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".ts", StringComparison.Ordinal)).ToList();
        var observer = !diagnostics ? "" : transport == "ky"
            ? "callOptions: { onValioDiagnostic(event) { void event.stage; } },"
            : "request: { onValioDiagnostic(event) { void event.stage; } },";
        files.Add(new GeneratedFile("swr-consumer.ts", $$"""
            import { useResolveRepositoryRef, getResolveRepositoryRefSwrKey, useMixed, usePing, useSlow } from './index';
            import type { ResolveRepositoryRefSwrData, ResolveRepositoryRefSwrOptions, MixedSwrData } from './index';
            import type { SWRResponse } from 'swr';
            import { unstable_serialize } from 'swr';
            import { resolveRepositoryRef } from './api/resolveRepositoryRef/resolveRepositoryRef.{{transport}}';
            import { mixed } from './api/mixed/mixed.{{transport}}';

            const params = { route: { id: 'a/b' }, query: { ref: 'branch' } };
            const key: string = unstable_serialize(getResolveRepositoryRefSwrKey(params, 'tenant-42'));
            declare const client: NonNullable<Parameters<typeof resolveRepositoryRef>[3]>;
            const options: ResolveRepositoryRefSwrOptions = {
              scope: 'tenant-42', enabled: false, signal: new AbortController().signal, client,
              {{observer}}
              swr: { revalidateOnFocus: false, onSuccess(value) { const result: ResolveRepositoryRefSwrData = value; void result; } }
            };
            const read: SWRResponse<Awaited<ReturnType<typeof resolveRepositoryRef>>, unknown> = useResolveRepositoryRef(params, options);
            if (read.data?.isSuccessful && read.data.status === 200) { const ok: boolean = read.data.body.ok; void ok; }
            if (read.data?.isSuccessful && read.data.status === 204) { const body: undefined = read.data.body; void body; }
            const empty: null | undefined = useSlow().data;
            const mutation = useMixed({ swr: { onSuccess(value) { const result: MixedSwrData = value; void result; } } });
            const pending: Promise<Awaited<ReturnType<typeof mixed>>> = mutation.trigger({ body: 'value' });
            void usePing().trigger();
            // @ts-expect-error Route and query parameters are required for this read.
            useResolveRepositoryRef();
            // @ts-expect-error A number is not the documented mutation body.
            void mutation.trigger({ body: 14 });
            // @ts-expect-error The generated operation owns the fetcher.
            useSlow({ swr: { fetcher: () => null } });
            // @ts-expect-error A parameterless mutation rejects an arbitrary body.
            void usePing().trigger({ body: 'unexpected' });
            void [key, pending, empty];
            """));
        await GeneratedTypeScriptCompiler.Compile(files, $"SWR 2 with {transport}, diagnostics={diagnostics}",
            noUncheckedIndexedAccess: true);
    }

    /// <summary>Exercises generated fetchers through React middleware, distinguishing void reads from empty result envelopes.</summary>
    /// <returns>The asynchronous runtime checks.</returns>
    [Test, Category("NodeIntegration")]
    public async Task SwrUsesNativeCacheIdentityAndPreservesTheHttpBoundary()
    {
        var context = await Generate("fetch", true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const React = require('react');
            const { renderToString } = require('react-dom/server');
            const { SWRConfig, unstable_serialize } = require('swr');
            const sdk = operation => require(path.join(root, 'api', operation, operation + '.swr.js'));
            const { getResolveRepositoryRefSwrKey: key, useResolveRepositoryRef: useRead } = sdk('resolveRepositoryRef');
            const { useMixed } = sdk('mixed');
            const { useSlow } = sdk('slow');
            const { usePing } = sdk('ping');

            function render(useOperation) {
              const call = {};
              const inspect = next => (key, fetcher, config) => {
                Object.assign(call, { key, fetcher, config });
                return next(key, fetcher, config);
              };
              function Consumer() { call.result = useOperation(); return null; }
              renderToString(React.createElement(SWRConfig, { value: { use: [inspect] } }, React.createElement(Consumer)));
              return call;
            }

            (async () => {
              const params = { route: { id: 'a/b%?' }, query: { ref: 'branch & name' }, headers: { X_Request_ID: 'private-header' } };
              const events = [];
              const control = new AbortController();
              const request = { onValioDiagnostic: event => events.push(event.code) };
              const sent = [];
              const client = async (url, init) => {
                sent.push({ url: new URL(url, 'https://example.test'), init });
                return Response.json({ ok: true });
              };
              const options = { scope: 'tenant-1', signal: control.signal, request, client, swr: { revalidateOnFocus: false } };
              const read = render(() => useRead(params, options));
              const disabled = render(() => useRead(params, { ...options, enabled: false }));
              assert.equal(disabled.key, null);
              assert.equal(sent.length, 0);
              assert.equal(read.config.revalidateOnFocus, false);
              const id = unstable_serialize(read.key);
              assert.equal(id, unstable_serialize(key(params, 'tenant-1')));
              assert.ok(!id.includes('private-header'));
              assert.notEqual(id, unstable_serialize(key(params, 'tenant-2')));
              assert.notEqual(id, unstable_serialize(key({ ...params, route: { id: 'b' } }, 'tenant-1')));
              assert.notEqual(id, unstable_serialize(key({ ...params, query: { ref: 'other' } }, 'tenant-1')));
              const other = render(() => useRead({ ...params, headers: {} }, { scope: 'tenant-1', request: {} }));
              assert.equal(id, unstable_serialize(other.key));
              const result = await read.fetcher(read.key);
              assert.equal(result.body.ok, true);
              assert.deepEqual(events, ['request_sent', 'response_received']);
              assert.equal(sent[0].url.pathname, '/repositories/a%2Fb%25%3F/resolve');
              assert.equal(sent[0].url.searchParams.get('ref'), 'branch & name');
              assert.equal(sent[0].init.signal, control.signal);
              assert.equal(new Headers(sent[0].init.headers).get('X-Request-ID'), 'private-header');
              assert.equal('onValioDiagnostic' in sent[0].init, false);

              const native = new Error('native transport rejection');
              const failed = render(() => useRead(params, { scope: 'tenant-2', client: async () => { throw native; } }));
              await assert.rejects(failed.fetcher(failed.key), error =>
                error.cause === native && error.diagnostic.code === 'transport_failed');
              const owner = new AbortController();
              const cancelled = render(() => useRead(params, {
                scope: 'independent-read',
                signal: owner.signal,
                client: async (url, init) => new Promise((resolve, reject) => {
                  assert.equal(init.signal, owner.signal);
                  if (init.signal.aborted) reject(init.signal.reason);
                  else init.signal.addEventListener('abort', () => reject(init.signal.reason), { once: true });
                }),
              }));
              const pending = cancelled.fetcher(cancelled.key);
              const concurrent = read.fetcher(read.key);
              owner.abort(new DOMException('caller cancelled', 'AbortError'));
              await assert.rejects(pending, error =>
                error.cause === owner.signal.reason && error.diagnostic.code === 'cancelled');
              assert.equal((await concurrent).body.ok, true);
              assert.equal(control.signal.aborted, false);
              const empty = render(() => useSlow({ client: async () => new Response(null, { status: 204 }) }));
              assert.equal(await empty.fetcher(empty.key), null);
              const probe = render(() => useRead(params, { client: async () => new Response(null, { status: 204 }) }));
              assert.deepEqual(await probe.fetcher(probe.key),
                { status: 204, body: undefined, isSuccessful: true, isFailed: false });
              const mutation = render(() => useMixed({ client: async (url, init) => {
                assert.equal(init.method, 'POST');
                assert.equal(init.body, JSON.stringify('wire'));
                return Response.json({ reason: 'missing' }, { status: 404 });
              } }));
              const response = await mutation.result.trigger({ body: 'wire' });
              assert.equal(response.status, 404);
              assert.equal(response.isSuccessful, false);
              assert.deepEqual(response.body, { reason: 'missing' });
              const ping = render(() => usePing({ client: async () => new Response(null, { status: 204 }) }));
              assert.equal(await ping.result.trigger(), undefined);
              assert.equal(control.signal.aborted, false);
              console.log('SWR React transport passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "react", "react-dom", "swr");
        output.Should().Contain("SWR React transport passed");
    }

    /// <summary>Combines mixed statuses, an erroneous representation on 204 and void operations for one SWR consumer.</summary>
    /// <param name="transport">The client implementation wrapped by the hooks.</param>
    /// <param name="diagnostics">Whether to generate the native observer and its typed call errors.</param>
    /// <returns>The emitted client and SWR modules.</returns>
    private static async Task<GenerationContext> Generate(string transport, bool diagnostics)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/path-segment-encoding.json");
        var paths = document.Paths!;
        var responses = paths["/repositories/{id}/resolve"].Operations![HttpMethod.Get].Responses!;
        responses["204"] = responses["200"];
        paths["/repositories/{id}/resolve"].Operations![HttpMethod.Get].Parameters!.Add(new OpenApiParameter
        {
            Name = "X-Request-ID", In = Microsoft.OpenApi.ParameterLocation.Header,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        });
        var writes = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        paths["/mixed"] = writes.Paths!["/mixed"];
        var empty = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        paths["/ping"] = empty.Paths!["/ping"];
        paths["/slow"] = empty.Paths["/slow"];
        return await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [transport], QueryWrapper = "swr", TransportDiagnostics = diagnostics,
            ResultTypeSuffix = "Outcome", ValidationLibrary = "zod4",
        });
    }
}
