using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks date validation and DTO names shared with generated SignalR values and TypeScript helpers.</summary>
[TestFixture]
[NonParallelizable]
public sealed class SignalRDateBoundaryTests
{
    /// <summary>A hub using a timestamp alias alongside same-named DTOs, validators and factories.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Schedule","version":"1"}, "paths":{},
          "components":{"schemas":{
            "Clock":{"type":"string","format":"date-time"},
            "ClockSchema":{"type":"object","required":["id"],"properties":{
              "id":{"type":"integer"}, "day":{"type":"string","format":"date"},
              "label":{"$ref":"#/components/schemas/Date"}
            }},
            "Date":{"type":"string"},
            "Parameters":{"type":"string"},
            "createScheduleSignalRClient":{"type":"string"},
            "createScheduleSignalRDiagnostics":{"type":"string"}
          }},
          "x-valio-signalr":{"hubs":[{
            "name":"Schedule", "path":"/hubs/schedule",
            "methods":[{"name":"Read","parameters":[
              {"name":"clock","schema":{"$ref":"#/components/schemas/Clock"}}
            ],"result":{"$ref":"#/components/schemas/ClockSchema"}}],
            "events":[{"name":"Changed","parameters":[
              {"name":"clock","schema":{"$ref":"#/components/schemas/Clock"}},
              {"name":"items","schema":{"type":"array","items":{"$ref":"#/components/schemas/ClockSchema"}}},
              {"name":"day","schema":{"type":"string","format":"date"}},
              {"name":"time","schema":{"type":"string","format":"time"}},
              {"name":"note","schema":{"$ref":"#/components/schemas/Date"}},
              {"name":"parameters","schema":{"$ref":"#/components/schemas/Parameters"}},
              {"name":"client","schema":{"$ref":"#/components/schemas/createScheduleSignalRClient"}},
              {"name":"diagnostics","schema":{"$ref":"#/components/schemas/createScheduleSignalRDiagnostics"}}
            ]}]
          }]}
        }
        """;

    /// <summary>Asserts that both Zod generations retain wire strings and reject invalid dates before event delivery.</summary>
    /// <param name="library">The requested version of the generated Zod validators.</param>
    /// <param name="calendar">The optional adapter enabling local clock readings in the wire contract.</param>
    /// <returns>The strict TypeScript consumer check and the assertions against real generated Node modules.</returns>
    [TestCase("zod3", "none")]
    [TestCase("zod4", "temporal")]
    [Category("NodeIntegration")]
    public async Task MaintainsTypesAndValuesAcrossTheHubAndBarrel(string library, string calendar)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            SignalRValidation = true, ValidationLibrary = library, CalendarAdapter = calendar, DateTimeAdapter = calendar
        });
        var consumer = new GeneratedFile("schedule-consumer.ts", """
            import { ClockSchema, createScheduleSignalRClient, createScheduleSignalRDiagnostics } from "./index";
            import type { ValioSignalRConnection } from "./runtime/signalr-lifecycle";
            declare const connection: ValioSignalRConnection;
            const wire: ClockSchema = { id: 1 };
            const name: createScheduleSignalRClient = "schedule";
            const key: createScheduleSignalRDiagnostics = "calendar";
            const client = createScheduleSignalRClient(connection, undefined, createScheduleSignalRDiagnostics());
            const clock: string = ClockSchema.parse("2024-02-29T00:00:00Z");
            const result: Promise<ClockSchema> = client.methods.Read(clock);
            client.events.Changed((at, items, day, time, note, parameters, clientName, diagnostics) => {
              const fields: string[] = [at, day, time, note, parameters, clientName, diagnostics];
              const payload: ClockSchema[] = items;
            });
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            $"SignalR date boundaries with {library}", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const sdk = require(path.join(root, 'index.js'));
            const hub = require(path.join(root, 'signalr/scheduleSignalR.js'));
            const schemas = require(path.join(root, 'models/clock/clock.schema.js'));
            assert.equal(sdk.createScheduleSignalRClient, hub.createScheduleSignalRClient);
            assert.equal(sdk.createScheduleSignalRDiagnostics, hub.createScheduleSignalRDiagnostics);
            assert.equal(sdk.ClockSchema, schemas.ClockSchema);
            const calls = [], delivered = [], handlers = new Map();
            const connection = {
              state: 'Connected',
              on: (name, handler) => handlers.set(name, handler),
              off: name => handlers.delete(name),
              async invoke(...args) { calls.push(args); return { id: 1 }; }
            };
            (async () => {
              const store = sdk.createScheduleSignalRDiagnostics();
              const client = sdk.createScheduleSignalRClient(connection, undefined, store);
              const wire = '2024-02-29T01:02:03.12345678901+04:00';
              assert.deepEqual(await client.methods.Read(wire), { id: 1 });
              assert.deepEqual(calls, [['Read', wire]]);
              const off = client.events.Changed((...args) => delivered.push(args));
              const notify = handlers.get('Changed');
              const clock = '{{calendar}}' === 'temporal' ? '01:02:03' : '01:02:03Z';
              const message = [wire, [{ id: 1 }], '2024-02-29', clock, 'date', 'parameters', 'client', 'diagnostics'];
              if ('{{calendar}}' === 'temporal') {
                const projected = sdk.ClockSchemaTimeCodec.parse({ id: 1, day: '2024-02-29', label: 'wire' });
                assert.equal(projected.day.toString(), '2024-02-29');
                assert.equal(projected.label, 'wire');
              }
              await notify(...message);
              assert.deepEqual(delivered, [message]);
              assert.equal(delivered[0][1], message[1]);
              for (const [index, invalid] of [[0, '2024-02-30T00:00:00Z'], [1, [{ id: 'bad' }]],
                                               [2, '2023-02-29'], [3, '24:00:00Z']]) {
                const args = [...message];
                args[index] = invalid;
                await assert.rejects(notify(...args), error => error.code === 'invalid_event' &&
                  error.diagnostic.argumentIndex === index);
              }
              assert.equal(delivered.length, 1);
              off();
              console.log('SignalR date boundaries passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@microsoft/signalr", "@js-temporal/polyfill");
        output.Should().Contain("SignalR date boundaries passed");
    }
}
