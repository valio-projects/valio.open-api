using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Verifies opt-in UI bindings over the immutable per-client SignalR diagnostics store.</summary>
[TestFixture]
public sealed class SignalRFrameworkRuntimeTests
{
    /// <summary>Checks that each framework can be selected independently of the others and of OpenTelemetry.</summary>
    /// <param name="framework">The selected UI framework.</param>
    /// <param name="factory">The public function exported by the generated adapter.</param>
    /// <returns>The generation and dependency assertions.</returns>
    [TestCase("react", "useValioSignalR")]
    [TestCase("vue", "useValioSignalRRef")]
    [TestCase("angular", "valioSignalRSignal")]
    public async Task GeneratesOnlyTheSelectedBinding(string framework, string factory)
    {
        var context = await Generate(framework);
        var modules = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        modules.Should().ContainKeys("runtime/signalr-observation.ts", "runtime/signalr-lifecycle.ts",
            "runtime/signalr-protocol.ts", "runtime/signalr-diagnostics.ts");
        modules[$"runtime/signalr-{framework}.ts"].Should().Contain($"export function {factory}(");
        modules["index.ts"].Should().Contain($"./runtime/signalr-{framework}");
        foreach (var other in new[] { "react", "vue", "angular", "telemetry" }.Except([framework]))
            modules.Should().NotContainKey($"runtime/signalr-{other}.ts");
    }

    /// <summary>Checks public imports, read-only snapshot types and React's server snapshot requirement.</summary>
    /// <returns>The strict TypeScript compilation against the installed framework declarations.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ExposesReadonlyFrameworkTypes()
    {
        var context = await Generate("react", "vue", "angular");
        var consumer = new GeneratedFile("framework-consumer.ts", """
            import { useValioSignalR, useValioSignalRSelector, useValioSignalRRef, valioSignalRSignal,
                type ValioSignalRSnapshot, type ValioSignalRDiagnostics } from "./index";
            import type { DestroyRef, Signal } from "@angular/core";
            import type { ShallowRef } from "vue";
            declare const client: ValioSignalRDiagnostics;
            declare const destroy: DestroyRef;
            const store = { subscribe: client.subscribe, getSnapshot: client.getSnapshot };
            const react: ValioSignalRSnapshot = useValioSignalR(client);
            const attempts: number = useValioSignalRSelector(client, value => value.attempt);
            // @ts-expect-error The selected state is not an invocation count.
            const count: number = useValioSignalRSelector(client, value => value.state);
            const vue = useValioSignalRRef(store);
            const shallow: Readonly<ShallowRef<ValioSignalRSnapshot>> = vue;
            const angular = valioSignalRSignal(store, destroy);
            const current: Signal<ValioSignalRSnapshot> = angular;
            const injected: Signal<ValioSignalRSnapshot> = valioSignalRSignal(client);
            // @ts-expect-error React needs a stable server snapshot for hydration.
            useValioSignalR(store);
            // @ts-expect-error Consumers cannot replace the Vue snapshot.
            vue.value = react;
            // @ts-expect-error The Angular signal has no writable API.
            angular.set(react);
            // @ts-expect-error The snapshot is owned by diagnostics.
            react.inFlight = 42;
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            "SignalR framework snapshot contracts", noUncheckedIndexedAccess: true);
    }

    /// <summary>Exercises React server rendering and captures the client hook registration without a browser DOM.</summary>
    /// <returns>The server snapshot, stable method identity and independent unsubscription assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ReactUsesServerSnapshotAndForwardsTheStableStoreMethods()
    {
        var output = await GeneratedTypeScriptRuntime.Run(await Generate("react"), """
            const React = require("react");
            const { renderToStaticMarkup } = require("react-dom/server");
            const { configureValioSignalR } = require(path.join(root, "runtime/signalr-diagnostics.js"));
            const store = configureValioSignalR("Support");
            let reconnect, restore;
            store.bind({
              state: "Connected",
              onreconnecting(callback) { reconnect = callback; },
              onreconnected(callback) { restore = callback; }
            });
            const clients = [];
            let server = true;
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function(request, ...args) {
              if (request !== "react") return load.call(this, request, ...args);
              return { useSyncExternalStore(subscribe, read, initial) {
                assert.equal(subscribe, store.subscribe);
                assert.equal(read, store.getSnapshot);
                assert.equal(initial, store.getServerSnapshot);
                if (server) return React.useSyncExternalStore(subscribe, read, initial);
                const view = { current: read() };
                view.detach = subscribe(() => { view.current = read(); });
                clients.push(view);
                return view.current;
              } };
            };
            const { useValioSignalR } = require(path.join(root, "runtime/signalr-react.js"));
            nativeModuleLoader._load = load;
            function Panel() { return React.createElement("span", null, useValioSignalR(store).state); }
            assert.equal(renderToStaticMarkup(React.createElement(Panel)), "<span>disconnected</span>");
            assert.equal(store.getSnapshot().state, "connected");
            server = false;
            assert.equal(useValioSignalR(store), store.getSnapshot());
            assert.equal(useValioSignalR(store), store.getSnapshot());
            reconnect();
            assert.equal(clients[0].current.state, "reconnecting");
            assert.equal(clients[1].current, store.getSnapshot());
            clients[0].detach();
            restore();
            assert.equal(clients[0].current.state, "reconnecting");
            assert.equal(clients[1].current.state, "connected");
            clients[1].detach();
            console.log("React SignalR store passed");
            """, "react", "react-dom", "@microsoft/signalr");
        output.Should().Contain("React SignalR store passed");
    }

    /// <summary>Checks SSR stability and selection identity when protocol events change unrelated fields.</summary>
    /// <returns>Completion after the React adapter has selected over a real observed client.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ReactSelectorKeepsSeparateHydrationAndLiveCaches()
    {
        var output = await GeneratedTypeScriptRuntime.Run(await Generate("react"), """
            const { configureValioSignalR } = require(path.join(root, "runtime/signalr-diagnostics.js"));
            const source = configureValioSignalR("Support");
            let restore;
            source.bind({ state: "Connected", on() {}, off() {}, invoke() { return Promise.resolve(); },
              onreconnecting(callback) { restore = callback; } });
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function(request, ...args) {
              if (request !== "react") return load.call(this, request, ...args);
              return { useMemo: create => create(), useSyncExternalStore: (subscribe, read, initial) => ({ subscribe, read, initial }) };
            };
            const { useValioSignalRSelector } = require(path.join(root, "runtime/signalr-react.js"));
            nativeModuleLoader._load = load;
            let reads = 0;
            const channel = useValioSignalRSelector(source, value => {
              reads++;
              return { state: value.state };
            }, (a,b) => a.state === b.state);
            const initial = channel.initial();
            const connected = channel.read();
            assert.equal(initial.state, "disconnected");
            assert.equal(connected.state, "connected");
            assert.equal(channel.read(), connected);
            assert.equal(reads, 2);
            const remove = source.listen("Visible", 0, () => {});
            assert.equal(channel.read(), connected);
            assert.equal(reads, 3);
            remove();
            assert.equal(channel.read(), connected);
            restore();
            assert.equal(channel.read().state, "reconnecting");
            assert.notEqual(channel.read(), connected);
            assert.equal(channel.initial(), initial);
            assert.equal(channel.subscribe, source.subscribe);
            source.dispose();
            console.log("React SignalR selection passed");
            """, "react", "@microsoft/signalr");
        output.Should().Contain("React SignalR selection passed");
    }

    /// <summary>Exercises real Vue effect scopes and Angular injectors sharing one active SignalR store.</summary>
    /// <returns>The synchronous update, object identity and ownership assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task VueAndAngularOnlyUnsubscribeTheirOwnView()
    {
        var output = await GeneratedTypeScriptRuntime.Run(await Generate("vue", "angular"), """
            const { effectScope, isReadonly, watch } = require("vue");
            require("@angular/compiler");
            const { createEnvironmentInjector, runInInjectionContext, computed } = require("@angular/core");
            const { configureValioSignalR } = require(path.join(root, "runtime/signalr-diagnostics.js"));
            const { useValioSignalRRef } = require(path.join(root, "runtime/signalr-vue.js"));
            const { valioSignalRSignal } = require(path.join(root, "runtime/signalr-angular.js"));
            const store = configureValioSignalR("Support");
            let reconnect, restore, close;
            store.bind({
              state: "Connected",
              onreconnecting(callback) { reconnect = callback; },
              onreconnected(callback) { restore = callback; },
              onclose(callback) { close = callback; }
            });
            const scope = effectScope();
            const observed = [];
            const vue = scope.run(() => {
              const value = useValioSignalRRef(store);
              watch(value, snapshot => observed.push(snapshot), { flush: "sync" });
              return value;
            });
            assert.ok(isReadonly(vue));
            assert.equal(vue.value, store.getSnapshot());
            assert.throws(() => useValioSignalRRef(store), /active Vue effect scope/);
            const injector = createEnvironmentInjector([], null);
            const angular = runInInjectionContext(injector, () => valioSignalRSignal(store));
            const state = computed(() => angular().state);
            assert.equal(angular(), store.getSnapshot());
            assert.equal(state(), "connected");
            reconnect();
            assert.equal(observed[0], store.getSnapshot());
            assert.equal(vue.value, angular());
            assert.equal(state(), "reconnecting");
            scope.stop();
            restore();
            assert.equal(vue.value.state, "reconnecting");
            assert.equal(state(), "connected");
            assert.equal(angular(), store.getSnapshot());
            injector.destroy();
            close();
            assert.equal(angular().state, "connected");
            assert.equal(store.getSnapshot().state, "disconnected");
            console.log("Vue and Angular SignalR stores passed");
            """, "vue", "@angular/core", "@angular/compiler", "@microsoft/signalr");
        output.Should().Contain("Vue and Angular SignalR stores passed");
    }

    /// <summary>Runs generation with the requested adapters and no explicit diagnostics or OpenTelemetry switches.</summary>
    /// <param name="frameworks">The framework identifiers selected for this SDK.</param>
    /// <returns>The generated SignalR modules and complete runtime dependency graph.</returns>
    private static async Task<GenerationContext> Generate(params string[] frameworks)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("SignalR/support.json");
        return await harness.RunAsync(document, new TypeScriptGenerationOptions { SignalRFrameworks = frameworks });
    }
}
