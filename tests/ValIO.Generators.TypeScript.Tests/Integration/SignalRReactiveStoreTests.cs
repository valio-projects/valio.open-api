using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks opt-in Solid and Svelte bindings against the same immutable client snapshots.</summary>
[TestFixture]
public sealed class SignalRReactiveStoreTests
{
    /// <summary>Checks the public option parser, adapter isolation and shared barrel exports.</summary>
    /// <param name="framework">The single selected framework.</param>
    /// <param name="factory">The function that must be exported by the generated adapter.</param>
    /// <returns>The asynchronous generation assertions.</returns>
    [TestCase("solid", "createValioSignalRSignal")]
    [TestCase("svelte", "valioSignalRStore")]
    public async Task FrameworkSelectionEmitsOnlyTheRequestedBinding(string framework, string factory)
    {
        var defaults = await Generate();
        defaults.GeneratedFiles.Should().NotContain(file =>
            file.RelativePath == "runtime/signalr-solid.ts" || file.RelativePath == "runtime/signalr-svelte.ts");
        var context = await Generate($" {framework.ToUpperInvariant()} ", framework);
        var modules = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        modules.Should().ContainKey("runtime/signalr-diagnostics.ts");
        var source = modules[$"runtime/signalr-{framework}.ts"];
        source.Should().Contain($"export function {factory}(").And.NotContain("from \"svelte/store\"");
        modules["index.ts"].Should().Contain($"./runtime/signalr-{framework}");
        foreach (var other in new[] { "react", "vue", "angular", "solid", "svelte", "telemetry" }.Except([framework]))
            modules.Should().NotContainKey($"runtime/signalr-{other}.ts");
        if (framework == "svelte")
            source.Should().NotContain("solid-js");
    }

    /// <summary>Checks the Solid accessor and Svelte readable contract against the public SDK types.</summary>
    /// <returns>The strict TypeScript compilation task.</returns>
    [Test, Category("NodeIntegration")]
    public async Task ReactiveViewsExposeOnlyReadonlySnapshots()
    {
        var context = await Generate("solid", "svelte");
        var consumer = new GeneratedFile("reactive-consumer.ts", """
            import { createValioSignalRSignal, valioSignalRStore,
                type ValioSignalRSnapshot, type ValioSignalRDiagnostics } from './index';
            import type { Accessor } from 'solid-js';
            interface Readable<T> {
                subscribe(run: (value: T) => void, invalidate?: () => void): () => void;
            }
            declare const client: ValioSignalRDiagnostics;
            const source = { getSnapshot: client.getSnapshot, subscribe: client.subscribe };
            const view = createValioSignalRSignal(source);
            const current: Accessor<ValioSignalRSnapshot> = view.snapshot;
            const store = valioSignalRStore(source);
            const readable: Readable<ValioSignalRSnapshot> = store;
            const detach = readable.subscribe(value => { void value.state; }, () => {});
            // @ts-expect-error The Solid adapter does not expose a setter.
            view.snapshot = current;
            // @ts-expect-error Snapshots cannot be written through the Solid accessor.
            current().inFlight = 1;
            // @ts-expect-error The Svelte adapter is a readable store.
            store.set(current());
            detach();
            view.dispose();
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            "Solid and Svelte SignalR views", noUncheckedIndexedAccess: true);
    }

    /// <summary>Uses the real client-side Solid runtime to exercise dependency tracking and root cleanup.</summary>
    /// <returns>The owner-scoped and explicit disposal checks.</returns>
    [Test, Category("NodeIntegration")]
    public async Task SolidDisposesOnlyTheOwnedView()
    {
        var output = await GeneratedTypeScriptRuntime.Run(await Generate("solid"), """
            const { configureValioSignalR } = require(path.join(root, 'runtime/signalr-diagnostics.js'));
            // Node normally resolves Solid's SSR build. Use the actual browser runtime for reactive memo tracking.
            const solid = require('solid-js/dist/solid.cjs');
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function(request, ...args) {
              return request === 'solid-js' ? solid : load.call(this, request, ...args);
            };
            const { createValioSignalRSignal } = require(path.join(root, 'runtime/signalr-solid.js'));
            nativeModuleLoader._load = load;
            const client = configureValioSignalR('Support');
            let reconnect, restore;
            client.bind({
              state: 'Connected',
              onreconnecting(callback) { reconnect = callback; },
              onreconnected(callback) { restore = callback; }
            });
            let attached = 0;
            const source = {
              getSnapshot: client.getSnapshot,
              subscribe(listener) {
                const off = client.subscribe(listener);
                attached++;
                return () => { attached--; off(); };
              }
            };
            const outside = createValioSignalRSignal(source);
            const owner = solid.createRoot(dispose => {
              const view = createValioSignalRSignal(source);
              return { dispose, view, state: solid.createMemo(() => view.snapshot().state) };
            });
            assert.equal(attached, 2);
            assert.equal(owner.view.snapshot(), client.getSnapshot());
            assert.equal(owner.state(), 'connected');
            reconnect();
            assert.equal(owner.state(), 'reconnecting');
            assert.equal(outside.snapshot(), owner.view.snapshot());
            owner.dispose();
            owner.view.dispose();
            assert.equal(attached, 1);
            restore();
            assert.equal(owner.view.snapshot().state, 'reconnecting');
            assert.equal(outside.snapshot(), client.getSnapshot());
            assert.equal(outside.snapshot().state, 'connected');
            outside.dispose();
            outside.dispose();
            assert.equal(attached, 0);
            reconnect();
            assert.equal(client.getSnapshot().state, 'reconnecting');
            assert.equal(outside.snapshot().state, 'connected');
            console.log('Solid SignalR ownership passed');
            """, "solid-js", "@microsoft/signalr");
        output.Should().Contain("Solid SignalR ownership passed");
    }

    /// <summary>Checks synchronous delivery, invalidation and independent teardown without a Svelte runtime import.</summary>
    /// <returns>The readable-store runtime assertions.</returns>
    [Test, Category("NodeIntegration")]
    public async Task SvelteSubscribersOwnIndependentSynchronousSnapshots()
    {
        var output = await GeneratedTypeScriptRuntime.Run(await Generate("svelte"), """
            const { configureValioSignalR } = require(path.join(root, 'runtime/signalr-diagnostics.js'));
            const { valioSignalRStore } = require(path.join(root, 'runtime/signalr-svelte.js'));
            const client = configureValioSignalR('Support');
            let attached = 0;
            const store = valioSignalRStore({
              getSnapshot: client.getSnapshot,
              subscribe(listener) {
                const off = client.subscribe(listener);
                attached++;
                return () => { attached--; off(); };
              }
            });
            assert.equal(attached, 0);
            let reconnect, restore;
            client.bind({
              state: 'Connected',
              onreconnecting(callback) { reconnect = callback; },
              onreconnected(callback) { restore = callback; }
            });
            assert.throws(() => store.subscribe(() => { throw new Error('initial run failed'); }), /initial run failed/);
            assert.equal(attached, 0);
            const first = [], second = [];
            let detachSecond;
            const detachFirst = store.subscribe(value => {
              first.push(value);
              if (value.state === 'reconnecting') detachSecond();
            }, () => first.push('invalidated'));
            detachSecond = store.subscribe(value => second.push(value));
            const initial = client.getSnapshot();
            assert.deepEqual(first, [initial]);
            assert.equal(second[0], initial);
            assert.equal(attached, 2);
            reconnect();
            assert.deepEqual(first, [initial, 'invalidated', client.getSnapshot()]);
            assert.equal(first[2], client.getSnapshot());
            // The diagnostics publisher may already have copied this callback into its delivery queue.
            assert.deepEqual(second, [initial]);
            assert.equal(attached, 1);
            detachFirst();
            detachFirst();
            detachSecond();
            assert.equal(attached, 0);
            restore();
            assert.equal(first.length, 3);
            const latest = [];
            const detachLatest = store.subscribe(value => latest.push(value));
            assert.equal(latest[0], client.getSnapshot());
            assert.equal(latest[0].state, 'connected');
            client.dispose();
            assert.equal(latest.at(-1), client.getSnapshot());
            assert.equal(latest.at(-1).state, 'disposed');
            detachLatest();
            assert.equal(attached, 0);
            console.log('Svelte SignalR readable passed');
            """, "@microsoft/signalr");
        output.Should().Contain("Svelte SignalR readable passed");
    }

    /// <summary>Resolves the public profile and generates a hub with only the requested optional bindings.</summary>
    /// <param name="frameworks">The user-facing list of framework identifiers.</param>
    /// <returns>The complete generation result with the selected adapter modules.</returns>
    private static async Task<GenerationContext> Generate(params string[] frameworks)
    {
        var descriptor = new TypeScriptOptionsDescriptor();
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(new Dictionary<string, JsonElement>
        {
            ["signalRFrameworks"] = JsonSerializer.SerializeToElement(frameworks),
        }, out var errors)!;
        errors.Should().BeEmpty();
        descriptor.ValidateOptions(options).Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("SignalR/support.json");
        return await harness.RunAsync(document, options);
    }
}
