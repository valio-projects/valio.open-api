using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises opt-in date-time conversion alongside the unchanged HTTP contract.</summary>
[TestFixture]
public sealed class DateTimeAdapterTests
{
    /// <summary>Describes a recursive event graph with temporal and ordinary wire fields.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Event dates","version":"1"},
          "paths":{"/events":{"post":{
            "operationId":"echoEvent",
            "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Event"}}}},
            "responses":{"200":{"description":"Event","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Event"}}}}}
          }}},
          "components":{"schemas":{
            "Calendar":{"type":"object","required":["events","area","kind"],"properties":{
              "events":{"type":"array","items":{"$ref":"#/components/schemas/Event"}},
              "area":{"$ref":"#/components/schemas/Area"},
              "secondary":{"$ref":"#/components/schemas/Area"},
              "kind":{"$ref":"#/components/schemas/Kind"}
            }},
            "Area":{"type":"object","required":["id"],"properties":{"id":{"type":"integer","minimum":1}}},
            "Kind":{"type":"string","enum":["meeting","work"]},
            "Window":{"type":"object","required":["begin"],"properties":{
              "begin":{"type":"string","format":"date-time","pattern":"Z$"}
            }},
            "NamedWindow":{"allOf":[{"$ref":"#/components/schemas/Window"},
              {"type":"object","required":["label"],"properties":{"label":{"type":"string"}}}]},
            "Event":{"type":"object","required":["at","samples","schedule","nullableAt","snapshot","backup","label","dateOnly","timeOnly"],
              "properties":{
                "at":{"type":"string","format":"date-time"},
                "samples":{"type":"array","items":{"type":["string","null"],"format":"date-time"}},
                "schedule":{"type":"object","additionalProperties":{"type":"string","format":"date-time"}},
                "optionalAt":{"type":"string","format":"date-time"},
                "nullableAt":{"type":["string","null"],"format":"date-time"},
                "combinedAt":{"type":["string","null"],"format":"date-time"},
                "snapshot":{"$ref":"#/components/schemas/EventDetail"},
                "backup":{"$ref":"#/components/schemas/EventDetail"},
                "label":{"type":"string"},
                "dateOnly":{"type":"string","format":"date"},
                "timeOnly":{"type":"string","format":"time"}
              }},
            "EventDetail":{"type":"object","required":["recordedAt"],"properties":{
              "recordedAt":{"type":"string","format":"date-time"},
              "previous":{"$ref":"#/components/schemas/Event"}
            }}
          }}
        }
        """;

    /// <summary>Checks that companion generation adds modules without changing the emitted wire DTOs and clients.</summary>
    /// <param name="adapter">The date-time representation selected by the generator.</param>
    /// <returns>The asynchronous generation and file comparison.</returns>
    [TestCase("dayjs")]
    [TestCase("date")]
    public async Task OptInAddsCompanionsWithoutChangingWireModules(string adapter)
    {
        var baseline = await Generate();
        var enabled = await Generate(adapter);

        baseline.GeneratedFiles.Should().NotContain(file =>
            file.RelativePath.EndsWith(".time.ts", StringComparison.Ordinal) ||
            file.RelativePath.StartsWith("runtime/date-time-", StringComparison.Ordinal));
        baseline.GeneratedFiles.Should().NotContain(file => file.Content.Contains("dayjs", StringComparison.Ordinal));

        var baselineByPath = baseline.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        var enabledByPath = enabled.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        foreach (var (path, content) in baselineByPath.Where(file => file.Key != "index.ts"))
        {
            enabledByPath.Should().ContainKey(path).WhoseValue.Should().Be(content);
        }

        enabledByPath.Should().ContainKeys("models/event/event.time.ts", "models/eventDetail/eventDetail.time.ts",
            "runtime/date-time-adapter.ts", "runtime/date-time-codec.ts");
        enabledByPath.Should().ContainKeys("models/calendar/calendar.time.ts", "models/namedWindow/namedWindow.time.ts");
        enabledByPath.Should().NotContainKeys("models/area/area.time.ts", "models/kind/kind.time.ts");
        if (adapter == "date")
        {
            enabled.GeneratedFiles.Should().NotContain(file => file.Content.Contains("dayjs", StringComparison.Ordinal));
        }
    }

    /// <summary>Compiles typed consumers and round-trips nested timestamps through Zod and a generated Fetch client.</summary>
    /// <param name="adapter">The date-time representation selected by the generator.</param>
    /// <returns>The strict TypeScript compile and Node runtime assertions.</returns>
    [TestCase("dayjs")]
    [TestCase("date")]
    [Category("NodeIntegration")]
    public async Task CompanionsConvertOnlyDeclaredInstantsAndKeepWirePrecision(string adapter)
    {
        var context = await Generate(adapter);
        var instantType = adapter == "dayjs" ? "import('dayjs').Dayjs" : "Date";
        var consumer = new GeneratedFile("time-consumer.ts", $$"""
            import { z } from 'zod/v4';
            import { echoEvent, EventTimeCodec, type Event, type EventWithTime } from './index';
            import { type CalendarWithTime, type Area, type Kind, type NamedWindowWithTime } from './index';
            import type { ValioInstant } from './runtime/date-time-adapter';

            type Equal<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : false;
            type Assert<T extends true> = T;
            type Instant = Assert<Equal<ValioInstant, {{instantType}}>>;
            type ProjectedWrapper = Assert<Equal<CalendarWithTime['events'][number]['at'], ValioInstant>>;
            type ReusedArea = Assert<Equal<CalendarWithTime['area'], Area>>;
            type ReusedKind = Assert<Equal<CalendarWithTime['kind'], Kind>>;
            type Inheritance = Assert<Equal<NamedWindowWithTime['begin'], ValioInstant>>;
            type WireTimestamp = Assert<Equal<Event['at'], string>>;
            type InstantField = Assert<Equal<EventWithTime['at'], ValioInstant>>;
            type ArrayElement = Assert<Equal<EventWithTime['samples'][number], ValioInstant | null>>;
            type DictValue = Assert<Equal<EventWithTime['schedule'][string], ValioInstant>>;
            type Optional = Assert<Equal<EventWithTime['optionalAt'], ValioInstant | undefined>>;
            type Nullable = Assert<Equal<EventWithTime['nullableAt'], ValioInstant | null>>;
            type OptionalNullable = Assert<Equal<EventWithTime['combinedAt'], ValioInstant | null | undefined>>;
            type Nested = Assert<Equal<EventWithTime['snapshot']['recordedAt'], ValioInstant>>;
            type Repeated = Assert<Equal<EventWithTime['backup']['recordedAt'], ValioInstant>>;
            type Recursive = Assert<Equal<NonNullable<EventWithTime['snapshot']['previous']>['at'], ValioInstant>>;
            type PlainFormats = Assert<Equal<Pick<EventWithTime, 'label' | 'dateOnly' | 'timeOnly'>,
                Pick<Event, 'label' | 'dateOnly' | 'timeOnly'>>>;
            type CodecInput = Assert<Equal<z.input<typeof EventTimeCodec>, Event>>;
            type CodecOutput = Assert<Equal<z.output<typeof EventTimeCodec>, EventWithTime>>;

            declare const body: Event;
            const decoded = EventTimeCodec.parse(body);
            void echoEvent({ body: z.encode(EventTimeCodec, decoded) });
            // @ts-expect-error The HTTP client requires the encoded string fields.
            void echoEvent({ body: decoded });
            // @ts-expect-error The codec encoder requires decoded instant fields.
            z.encode(EventTimeCodec, body);
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            $"{adapter} date-time companion types", noUncheckedIndexedAccess: true);

        var requiredPackages = adapter == "dayjs" ? new[] { "dayjs" } : Array.Empty<string>();
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { z } = require('zod/v4');
            const useDayjs = {{(adapter == "dayjs" ? "true" : "false")}};
            const dayjs = useDayjs ? require('dayjs') : undefined;
            const load = (name, suffix) => require(path.join(root, 'models', name, name + suffix + '.js'));
            const { EventDetailTimeCodec } = load('eventDetail', '.time');
            const { EventTimeCodec } = load('event', '.time');
            const { EventSchema } = load('event', '.schema');
            const { CalendarTimeCodec } = load('calendar', '.time');
            const { NamedWindowTimeCodec } = load('namedWindow', '.time');
            const { echoEvent } = require(path.join(root, 'api', 'echoEvent', 'echoEvent.fetch.js'));
            const { isValioInstant, parseValioDateTime, formatValioDateTime } = require(path.join(root, 'runtime/date-time-adapter.js'));
            const { valioDateTimeCodec } = require(path.join(root, 'runtime/date-time-codec.js'));

            const offset = '2024-02-29T01:02:03.1234567+05:30';
            const sameMillisecond = '2024-02-28T19:32:03.1239876Z';
            const utc = '2024-02-29T01:02:03.1234567Z';
            const negativeOffset = '2024-02-29T01:02:03.7654321-03:30';
            const base = {
                at: offset, samples: [sameMillisecond, utc, null], schedule: {start: negativeOffset},
                nullableAt: null, combinedAt: negativeOffset,
                snapshot: {recordedAt: utc}, backup: {recordedAt: offset}, label: offset,
                dateOnly: '2024-02-29', timeOnly: '01:02:03.1234567+05:30'
            };
            const wire = { ...base, snapshot: { recordedAt: utc, previous: { ...base, combinedAt: null, optionalAt: utc } } };

            function assertInstant(instant, iso) {
                assert.equal(isValioInstant(instant), true);
                assert.equal(useDayjs ? dayjs.isDayjs(instant) : instant instanceof Date, true);
                if (useDayjs) assert.equal(instant.isUTC(), true);
                assert.equal(instant.toISOString(), iso);
            }
            const offsetIso = '2024-02-28T19:32:03.123Z';
            const utcIso = '2024-02-29T01:02:03.123Z';
            const negativeIso = '2024-02-29T04:32:03.765Z';
            assertInstant(parseValioDateTime(offset), offsetIso);
            assert.equal(formatValioDateTime(valioDateTimeCodec.parse(offset)), offset);
            assert.equal(z.encode(valioDateTimeCodec, valioDateTimeCodec.parse(sameMillisecond)), sameMillisecond);

            assert.deepEqual(EventSchema.parse(wire), wire);
            const calendar = { events: [wire], area: {id: 42}, kind: 'work' };
            const projected = CalendarTimeCodec.parse(calendar);
            assertInstant(projected.events[0].at, offsetIso);
            assert.deepEqual(z.encode(CalendarTimeCodec, projected), calendar);
            assert.equal(CalendarTimeCodec.safeParse({...calendar, area: {id: 0} }).success, false);
            assert.equal(CalendarTimeCodec.safeParse({...calendar, kind: 'unknown'}).success, false);
            const window = {begin: utc, label: 'New York'};
            const view = NamedWindowTimeCodec.parse(window);
            assertInstant(view.begin, utcIso);
            assert.deepEqual(z.encode(NamedWindowTimeCodec, view), window);
            assert.equal(NamedWindowTimeCodec.safeParse({...window, begin: offset}).success, false);
            assert.equal(z.safeEncode(NamedWindowTimeCodec, {...view, begin: projected.events[0].at}).success, false);
            const decoded = EventTimeCodec.parse(wire);
            assertInstant(decoded.at, offsetIso);
            assertInstant(decoded.samples[0], offsetIso);
            assertInstant(decoded.samples[1], utcIso);
            assert.equal(decoded.samples[2], null);
            assertInstant(decoded.schedule.start, negativeIso);
            assert.equal(Object.hasOwn(decoded, 'optionalAt'), false);
            assert.equal(EventTimeCodec.parse({ ...wire, optionalAt: undefined }).optionalAt, undefined);
            assert.equal(decoded.nullableAt, null);
            assertInstant(decoded.combinedAt, negativeIso);
            assertInstant(decoded.snapshot.recordedAt, utcIso);
            assertInstant(decoded.snapshot.previous.at, offsetIso);
            assertInstant(decoded.snapshot.previous.optionalAt, utcIso);
            assert.equal(decoded.snapshot.previous.combinedAt, null);
            assertInstant(decoded.backup.recordedAt, offsetIso);
            assertInstant(EventDetailTimeCodec.parse(wire.snapshot).previous.at, offsetIso);
            assert.equal(decoded.label, offset);
            assert.equal(decoded.dateOnly, wire.dateOnly);
            assert.equal(decoded.timeOnly, wire.timeOnly);
            assert.deepEqual(z.encode(EventTimeCodec, decoded), wire);

            const fresh = useDayjs ? dayjs(offsetIso) : new Date(offsetIso);
            assert.equal(z.encode(EventTimeCodec, { ...decoded, at: fresh }).at, offsetIso);
            const changed = useDayjs ? decoded.at.add(1, 'millisecond') : decoded.at;
            if (!useDayjs) changed.setTime(changed.getTime() + 1);
            assert.equal(z.encode(EventTimeCodec, { ...decoded, at: changed }).at, '2024-02-28T19:32:03.124Z');

            for (const invalid of ['invalid', '2023-02-29T01:02:03Z', '2024-02-29T01:02:03', '2016-12-31T23:59:60Z', null, undefined]) {
                assert.equal(valioDateTimeCodec.safeParse(invalid).success, false, String(invalid));
                assert.equal(EventTimeCodec.safeParse({ ...wire, at: invalid }).success, false, String(invalid));
            }
            for (const invalid of [[offset], { toString() { throw new Error('do not coerce timestamps'); } }, Symbol('time')]) {
                assert.equal(parseValioDateTime(invalid), undefined);
            }
            const leapSecond = '2016-12-31T23:59:60Z';
            assert.equal(EventSchema.parse({ ...wire, at: leapSecond }).at, leapSecond);
            assert.equal(EventTimeCodec.safeParse({ ...wire, nullableAt: undefined }).success, false);
            const badNested = EventTimeCodec.safeParse({ ...wire, snapshot: { recordedAt: 'garbage' } });
            assert.equal(badNested.success, false);
            assert.deepEqual(badNested.error.issues[0].path, ['snapshot', 'recordedAt']);
            const invalidInstant = useDayjs ? dayjs(NaN) : new Date(NaN);
            assert.equal(isValioInstant(invalidInstant), false);
            assert.equal(z.safeEncode(EventTimeCodec, { ...decoded, at: invalidInstant }).success, false);

            (async () => {
                const result = await echoEvent({ body: wire }, undefined, undefined, async (_, init) => {
                    assert.deepEqual(JSON.parse(init.body), wire);
                    return Response.json(wire);
                });
                assert.equal(result.status, 200);
                assert.deepEqual(result.body, wire);
                console.log('date-time companion contracts passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, requiredPackages);
        output.Should().Contain("date-time companion contracts passed");
    }

    /// <summary>Exercises aliases, dictionaries, and exclusive variants in both directions.</summary>
    /// <param name="adapter">The instant implementation to use in generated views.</param>
    /// <returns>The compiler and runtime contract assertions.</returns>
    [TestCase("date")]
    [TestCase("dayjs")]
    [Category("NodeIntegration")]
    public async Task RoundTripsInstantAliasesAndExclusiveVariants(string adapter)
    {
        const string aggregate = """
            {
              "openapi":"3.1.0", "info":{"title":"Schedule","version":"1"}, "paths":{},
              "components":{"schemas":{
                "Instant":{"type":"string","format":"date-time"},
                "Scheduled":{"type":"object","required":["at"],"properties":{
                  "at":{"$ref":"#/components/schemas/Instant"}
                }},
                "Unscheduled":{"type":"object","required":["reason"],"properties":{
                  "reason":{"type":"string","minLength":1}
                }},
                "Slot":{"oneOf":[{"$ref":"#/components/schemas/Scheduled"},{"$ref":"#/components/schemas/Unscheduled"}]},
                "Timetable":{"type":"object","required":["slots","stamps"],"properties":{
                  "slots":{"type":"array","items":{"$ref":"#/components/schemas/Slot"}},
                  "stamps":{"type":"object","additionalProperties":{"$ref":"#/components/schemas/Instant"}}
                }}
              }}
            }
            """;
        var context = await Generate(adapter, contract: aggregate);
        var consumer = new GeneratedFile("schedule-consumer.ts", """
            import { z } from "zod/v4";
            import { TimetableTimeCodec, type TimetableWithTime, type ValioInstant, type Timetable } from "./index";

            export function convert(body: Timetable): Timetable {
                const schedule: TimetableWithTime = z.decode(TimetableTimeCodec, body);
                for (const slot of schedule.slots) {
                    if ("at" in slot) {
                        const at: ValioInstant = slot.at;
                        void at;
                    } else {
                        const reason: string = slot.reason;
                        void reason;
                    }
                }
                return z.encode(TimetableTimeCodec, schedule);
            }
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            $"{adapter} instant aliases and exclusive variants", noUncheckedIndexedAccess: true);

        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { z } = require("zod/v4");
            const { TimetableTimeCodec, SlotTimeCodec, isValioInstant } = require(path.join(root, "index.js"));
            const stamp = "2024-02-29T04:05:06.0100001-04:00";
            const wire = { slots: [{ at: stamp }, { reason: "closed" }], stamps: { updated: stamp } };
            const schedule = TimetableTimeCodec.parse(wire);
            assert.ok(isValioInstant(schedule.slots[0].at));
            assert.ok(isValioInstant(schedule.stamps.updated));
            assert.deepEqual(z.encode(TimetableTimeCodec, schedule), wire);
            assert.equal(SlotTimeCodec.safeParse({ at: stamp, reason: "both" }).success, false);
            assert.equal(SlotTimeCodec.safeParse({ at: "today" }).success, false);
            assert.equal(z.safeEncode(SlotTimeCodec, { at: "not-an-instant" }).success, false);
            assert.equal(z.safeEncode(SlotTimeCodec, { reason: "" }).success, false);
            console.log("schedule passed");
            """, adapter == "dayjs" ? ["dayjs"] : []);
        output.Should().Contain("schedule passed");
    }

    /// <summary>Compiles compound validators and checks that every constraint survives decoding and encoding.</summary>
    /// <param name="adapter">The instant implementation to use in generated views.</param>
    /// <param name="detailed">Preserve additional JSON keys on open schemas.</param>
    /// <returns>The compiler and runtime contract assertions.</returns>
    [TestCase("date", false)]
    [TestCase("dayjs", true)]
    [TestCase("dayjs", false)]
    [Category("NodeIntegration")]
    public async Task ValidatesConstrainedTimeModelsBeforeProjection(string adapter, bool detailed)
    {
        const string aggregate = """
            {
              "openapi":"3.1.0", "info":{"title":"Schedule","version":"1"}, "paths":{},
              "components":{"schemas":{
                "Origin":{"type":"object","required":["at"],"properties":{
                  "at":{"type":"string","format":"date-time","pattern":"Z$"},
                  "note":{"type":"string","minLength":1}
                }},
                "Recorded":{"type":"object","required":["at","seq"],"properties":{
                  "at":{"type":"string","format":"date-time","maxLength":28},
                  "seq":{"type":"integer","minimum":1}
                }},
                "Slot":{"allOf":[{"$ref":"#/components/schemas/Origin"},{"$ref":"#/components/schemas/Recorded"},
                    {"type":"object","required":["label"],"properties":{"label":{"type":"string","minLength":2}}}]},
                "History":{"type":"object","minProperties":2,"maxProperties":5,"additionalProperties":true,
                  "required":["ticks"],"properties":{
                  "ticks":{"type":"array","uniqueItems":true,"items":{"type":"string","format":"date-time"}},
                  "byName":{"type":"object","minProperties":1,"additionalProperties":{"type":"string","format":"date-time"}},
                  "slot":{"$ref":"#/components/schemas/Slot"}
                }}
              }}
            }
            """;
        var context = await Generate(adapter, contract: aggregate, detailed: detailed);
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles,
            $"{adapter} compound validator, detailed: {detailed}", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { z } = require("zod/v4");
            const { SlotTimeCodec, HistoryTimeCodec, isValioInstant } = require(path.join(root, "index.js"));
            const first = "2024-02-29T04:05:06.0100001Z";
            const later = "2024-02-29T04:05:06.0100002Z";
            const slot = { at: first, seq: 2, label: "ok", note: "kept" };
            const input = { ticks: [first, later], byName: { premiere: first }, slot };
            if ({{(detailed ? "true" : "false")}}) {
                slot.extension = { at: first };
                input.other = { at: first };
            }
            const projected = HistoryTimeCodec.parse(input);
            assert.ok(isValioInstant(projected.slot.at));
            assert.ok(isValioInstant(projected.byName.premiere));
            assert.equal(projected.other?.at, input.other?.at);
            assert.equal(projected.slot.extension?.at, input.slot.extension?.at);
            assert.deepEqual(z.encode(HistoryTimeCodec, projected), input);
            assert.equal(HistoryTimeCodec.safeParse({ ticks: [first] }).success, false);
            assert.equal(HistoryTimeCodec.safeParse({ ...input, byName: {} }).success, false);
            assert.equal(HistoryTimeCodec.safeParse({ ...input, ticks: [first, first] }).success, false);
            assert.equal(z.safeEncode(HistoryTimeCodec, { ...projected, ticks: [projected.slot.at, projected.slot.at] }).success, false);
            assert.equal(z.safeEncode(HistoryTimeCodec, { ...projected, byName: {} }).success, false);
            for (const change of [{at:first.replace("Z","+01:00")}, { at:first.replace("1Z","12Z") }, { seq: 0 }, { note: "" }, { label: "X" }]) {
                assert.equal(SlotTimeCodec.safeParse({ ...slot, ...change }).success, false);
            }
            assert.equal(z.safeEncode(SlotTimeCodec, { ...projected.slot, seq: 0 }).success, false);
            console.log("compound checks passed");
            """, adapter == "dayjs" ? ["dayjs"] : []);
        output.Should().Contain("compound checks passed");
    }

    /// <summary>Preserves exact numeric tokens and ordinary integers when encoding a time-aware payload.</summary>
    /// <returns>The compiler and runtime assertions for the lossless JSON profile.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ProjectedInstantsCoexistWithLosslessNumbers()
    {
        const string aggregate = """
            {
              "openapi":"3.1.0", "info":{"title":"Ledger","version":"1"}, "paths":{},
              "components":{"schemas":{
                "Units":{"type":"object","required":["amount"],"properties":{"amount":{"type":"integer","format":"int32","minimum":1}}},
                "Ledger":{"type":"object","required":["at","id","price","count","units"],"properties":{
                  "at":{"type":"string","format":"date-time"},
                  "id":{"type":"integer","format":"int64"},
                  "price":{"type":"number","format":"decimal"},
                  "count":{"type":"integer","format":"int32","minimum":1},
                  "units":{"$ref":"#/components/schemas/Units"}
                }}
              }}
            }
            """;
        var context = await Generate("dayjs", contract: aggregate, exact: true);
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "lossless time codec", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { z } = require("zod/v4");
            const json = require("lossless-json");
            const { LedgerTimeCodec, LedgerSchema, isValioInstant } = require(path.join(root, "index.js"));
            const raw = '{"at":"2024-02-29T04:05:06.0100001Z","id":9007199254740993,"price":0.0012300,"count":3,"units":{"amount":2}}';
            const tokens = json.parse(raw);
            const wire = LedgerSchema.parse(tokens);
            for (const input of [tokens, wire]) {
                const projected = LedgerTimeCodec.parse(input);
                assert.ok(isValioInstant(projected.at));
                assert.equal(projected.count, 3);
                assert.equal(projected.units.amount, 2);
                assert.equal(json.stringify(z.encode(LedgerTimeCodec, projected)), raw);
                assert.equal(z.safeEncode(LedgerTimeCodec, { ...projected, count: 0 }).success, false);
                assert.equal(z.safeEncode(LedgerTimeCodec, { ...projected, units: { amount: 0 } }).success, false);
            }
            console.log("lossless time passed");
            """, "dayjs", "lossless-json");
        output.Should().Contain("lossless time passed");
    }

    /// <summary>Verifies that SDK path selection follows original names while references follow configured affixes.</summary>
    /// <returns>A task completed once the module layout and relative imports have been checked.</returns>
    [Test]
    public async Task ResolvesFlatCustomLayoutAndAffixedModelNames()
    {
        var context = await Generate("date", new FileOrganization { SeparateModels = false, ModelsPath = "client/dto" },
            new NamingConventions { ModelPrefix = "Api", ModelSuffix = "Data" });
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        files["client/dto/calendar.time.ts"].Should().Contain("ApiCalendarDataWithTime")
            .And.Contain("ApiEventDataTimeCodec").And.Contain("from \"./event.time\"")
            .And.Contain("from \"./area.schema\"");
        files["client/dto/event.time.ts"].Should().Contain("from \"../../runtime/date-time-adapter\"");
    }

    /// <summary>Rejects a duplicate companion symbol instead of silently publishing the wrong barrel export.</summary>
    /// <returns>A task completed after generation rejects the colliding schema name.</returns>
    [Test]
    public async Task RejectsExistingCompanionSymbol()
    {
        var collision = Contract.Replace("\"Calendar\":", "\"EventWithTime\":", StringComparison.Ordinal);
        Func<Task> generate = () => Generate("date", contract: collision);
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*EventWithTime*");
    }

    /// <summary>Runs generation for the event contract with ordinary Fetch and Zod 4 enabled.</summary>
    /// <param name="adapter">The optional date-time companion representation.</param>
    /// <param name="files">The optional file layout override.</param>
    /// <param name="naming">The optional type name policy.</param>
    /// <param name="contract">The OpenAPI test document to generate.</param>
    /// <param name="detailed">Preserve additional JSON keys on open schemas.</param>
    /// <param name="exact">Retain exact JSON numeric tokens.</param>
    /// <returns>The emitted model, validator, runtime, and transport modules.</returns>
    private static async Task<GenerationContext> Generate(string? adapter = null, FileOrganization? files = null,
        NamingConventions? naming = null, string contract = Contract, bool detailed = false, bool exact = false)
    {
        using var harness = new PipelineTestHarness();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        var options = new TypeScriptGenerationOptions
        {
            Transports = ["fetch"],
            ValidationLibrary = "zod4",
            DetailedValidation = detailed,
            ExactJsonNumbers = exact,
        };
        if (adapter is not null)
            options.DateTimeAdapter = adapter;
        return await harness.RunAsync(parsed.Document!, options, files, naming);
    }
}
