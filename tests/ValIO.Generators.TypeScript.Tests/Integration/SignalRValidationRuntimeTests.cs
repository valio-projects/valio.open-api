using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the generated SignalR validation tables against the public client and real Zod libraries.</summary>
[TestFixture]
public sealed class SignalRValidationRuntimeTests
{
    /// <summary>Checks opt-in imports for the hub containing the only UUID in the document.</summary>
    /// <param name="enabled">Whether the profile emits wire checks for the hub.</param>
    /// <returns>The module and per-member schema assertions.</returns>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ImportsOnlyTheSchemasAndHelpersUsedByEachHub(bool enabled)
    {
        var context = await Generate("zod4", enabled: enabled, regex: true);
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        var support = files["signalr/supportSignalR.ts"];
        var notifications = files["signalr/notificationsSignalR.ts"];
        files.ContainsKey("models/formats.ts").Should().Be(enabled);
        notifications.Should().NotContain("from \"zod").And.NotContain(".schema\"").And.NotContain("UUID_REGEX");
        if (!enabled)
        {
            support.Should().NotContain("SignalRChecks").And.NotContain(".schema\"").And.NotContain("from \"zod");
            return;
        }

        support.Should().Contain("from \"../models/formats\"").And.Contain("z.string().regex(UUID_REGEX)")
            .And.Contain("from \"../models/realtimeResult/realtimeResult.schema\"")
            .And.Contain("from \"../models/supportChanged/supportChanged.schema\"")
            .And.Contain("SubscribeTicket: RealtimeResultSchema")
            .And.Contain("Heartbeat: []").And.Contain("WalletChanged: []")
            .And.Contain("SupportChanged: [SupportChangedSchema, z.number()").And.Contain(".nullable()]");
        notifications.Should().Contain("InboxChanged: []").And.Contain("WalletChanged: []").And.Contain("PaymentsChanged: []");
    }

    /// <summary>Checks that flat schemas, nested references and shared format helpers follow the actual model directory.</summary>
    /// <param name="separate">Whether each model has its own directory.</param>
    /// <param name="library">The Zod generation profile under strict TypeScript compilation.</param>
    /// <returns>The import layout assertions and strict SDK compilation.</returns>
    [TestCase(false, "zod3")]
    [TestCase(true, "zod4")]
    [Category("NodeIntegration")]
    public async Task ResolvesSharedModelSchemasInBothLayouts(bool separate, string library)
    {
        var source = JsonNode.Parse(OpenApiFixture.Read("SignalR/support.json"))!;
        var properties = source["components"]!["schemas"]!["SupportChanged"]!["properties"]!;
        properties["ticketId"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" };
        properties["previous"] = new JsonObject { ["$ref"] = "#/components/schemas/RealtimeResult" };
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(source.ToJsonString()));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            SignalRValidation = true, ValidationLibrary = library, UuidFormat = "regex"
        }, new FileOrganization
        {
            ModelsPath = "contracts/wire", SchemasPath = "unrelated/schema", SeparateModels = separate
        });
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        var eventFile = separate ? "supportChanged/supportChanged" : "supportChanged";
        var nestedModel = separate ? "../realtimeResult/realtimeResult" : "./realtimeResult";
        var formats = separate ? "../formats" : "./formats";
        files["signalr/supportSignalR.ts"].Should().Contain($"from \"../contracts/wire/{eventFile}.schema\"")
            .And.Contain("from \"../contracts/wire/formats\"")
            .And.Contain(library == "zod4" ? "from \"zod/v4\"" : "from \"zod\"");
        files[$"contracts/wire/{eventFile}.ts"].Should().Contain($"from \"{nestedModel}\"");
        files[$"contracts/wire/{eventFile}.schema.ts"].Should().Contain($"from \"{nestedModel}.schema\"")
            .And.Contain($"from \"{formats}\"");
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles,
            $"SignalR validation with separate models = {separate}", noUncheckedIndexedAccess: true);
    }

    /// <summary>Validates positional arguments before dispatch, method results and events before delivery.</summary>
    /// <param name="library">The Zod generation profile.</param>
    /// <param name="package">The runtime import that owns the corresponding error type.</param>
    /// <returns>The assertions on original values, structured failures and listener lifetime.</returns>
    [TestCase("zod3", "zod")]
    [TestCase("zod4", "zod/v4")]
    [Category("NodeIntegration")]
    public async Task ValidatesBothDirectionsAndPreservesWireValues(string library, string package)
    {
        var context = await Generate(library);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { ZodError } = require("{{package}}");
            const { createSupportSignalRClient, createSupportSignalRDiagnostics, ValioSignalRError } =
                require(path.join(root, "index.js"));
            (async () => {
                const calls = [], failures = [], handlers = new Map(), delivered = [];
                let result = { succeeded: true, extra: "retained" };
                const connection = {
                    state: "Connected",
                    async invoke(...args) { calls.push(args); return result; },
                    async send(...args) { calls.push(args); },
                    on(name, handler) { handlers.set(name, handler); },
                    off(name, handler) { assert.equal(handlers.get(name), handler); handlers.delete(name); },
                };
                const options = { onFailure: event => failures.push(event) };
                const store = createSupportSignalRDiagnostics(options);
                const client = createSupportSignalRClient(connection, undefined, store);
                // Argument validation can report synchronously before the promise is returned.
                // Invoke through a thunk only after recording the starting observation count.
                const reject = async (operation, stage, code, member, index, path) => {
                    const count = failures.length;
                    await assert.rejects(operation, error => {
                        assert.ok(error instanceof ValioSignalRError);
                        assert.equal(error.stage, stage);
                        assert.equal(error.code, code);
                        assert.equal(error.diagnostic.member, member);
                        assert.equal(error.diagnostic.argumentIndex, index);
                        assert.ok(error.cause instanceof ZodError);
                        assert.deepEqual(error.cause.issues[0].path, path);
                        assert.equal(JSON.stringify(error).includes("private-value"), false);
                        assert.equal(failures.at(-1), error.diagnostic);
                        return true;
                    });
                    assert.equal(failures.length, count + 1);
                };
                const method = "SubscribeTicket", event = "SupportChanged";
                const ticket = "fb45bf78-64ea-40d1-b229-3d198de05dda";
                await reject(() => client.methods.SubscribeTicket("private-value"), "argument-validation",
                    "invalid_arguments", method, 0, []);
                await assert.rejects(store.send("Heartbeat", "private-value"), error => {
                    assert.equal(error.code, "invalid_arguments");
                    assert.equal(error.diagnostic.expectedArity, 0);
                    assert.equal(error.diagnostic.receivedArity, 1);
                    assert.equal(error.diagnostic.argumentIndex, undefined);
                    return true;
                });
                assert.equal(calls.length, 0);
                assert.equal(await client.methods.SubscribeTicket(ticket), result);
                assert.deepEqual(calls, [[method, ticket]]);
                result = { succeeded: "private-value" };
                await reject(() => client.methods.SubscribeTicket(ticket), "result-validation",
                    "invalid_result", method, undefined, ["succeeded"]);
                assert.equal(store.getSnapshot().inFlight, 0);
                await client.methods.Heartbeat();
                await client.send.Heartbeat();
                assert.deepEqual(calls.slice(-2), [["Heartbeat"], ["Heartbeat"]]);

                const off = client.events.SupportChanged((...args) => delivered.push(args));
                const notify = handlers.get(event);
                const message = { visibleSequence: "2", extra: "retained" };
                await notify(message, null);
                await notify(message, 1);
                assert.equal(delivered[0][0], message);
                assert.deepEqual(delivered, [[message, null], [message, 1]]);
                await reject(() => notify({ visibleSequence: 4 }, 0), "event-validation",
                    "invalid_event", event, 0, ["visibleSequence"]);
                await reject(() => notify(message, 0.5), "event-validation", "invalid_event", event, 1, []);
                await assert.rejects(notify(message), error => {
                    assert.equal(error.code, "invalid_event");
                    assert.equal(error.diagnostic.expectedArity, 2);
                    assert.equal(error.diagnostic.receivedArity, 1);
                    assert.equal(error.diagnostic.argumentIndex, undefined);
                    return true;
                });
                assert.equal(delivered.length, 2);
                assert.equal(failures.length, 6);
                assert.equal(JSON.stringify(failures).includes("private-value"), false);
                off();
                assert.equal(handlers.has(event), false);

                const reporting = createSupportSignalRClient(connection, undefined, { ...options, eventFailure: "report" });
                const close = reporting.events.WalletChanged(() => delivered.push("wallet"));
                await handlers.get("WalletChanged")("private-value");
                assert.equal(failures.length, 7);
                assert.equal(failures.at(-1).code, "invalid_event");
                assert.equal(failures.at(-1).expectedArity, 0);
                assert.equal(failures.at(-1).receivedArity, 1);
                assert.equal(delivered.length, 2);
                await handlers.get("WalletChanged")();
                assert.equal(delivered.at(-1), "wallet");
                close();
                console.log("SignalR validation passed");
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@microsoft/signalr");
        output.Should().Contain("SignalR validation passed");
    }

    /// <summary>Generates the shared two-hub fixture without requiring an explicit diagnostics flag.</summary>
    /// <param name="library">The selected Zod profile.</param>
    /// <param name="enabled">Whether to emit the positional checks.</param>
    /// <param name="regex">Whether UUID checks require the shared formats module.</param>
    /// <returns>The complete generated SDK and runtime dependencies.</returns>
    private static async Task<GenerationContext> Generate(string library, bool enabled = true, bool regex = false)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("SignalR/support.json");
        return await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            SignalRValidation = enabled, ValidationLibrary = library, UuidFormat = regex ? "regex" : "guid"
        });
    }
}
