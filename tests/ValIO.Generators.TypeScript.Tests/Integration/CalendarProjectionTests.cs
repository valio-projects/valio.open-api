using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks independent calendar and instant conversion on generated SDKs.</summary>
[TestFixture]
public sealed class CalendarProjectionTests
{
    /// <summary>A recursive calendar graph and an unrelated instant graph meet at a common parent.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Calendar contracts","version":"1"},
          "paths":{"/clock":{"get":{
            "operationId":"readClock",
            "parameters":[{"in":"query","name":"at","required":true,"schema":{"type":"string","format":"time"}}],
            "responses":{"200":{"description":"Clock","content":{"application/json":{"schema":{"type":"string","format":"time"}}}}}
          }}},
          "components":{"schemas":{
            "Day":{"type":"string","format":"date"},
            "Shift":{"type":"object","required":["day","starts","breaks"],"properties":{
              "day":{"$ref":"#/components/schemas/Day"},
              "starts":{"type":"string","format":"time","pattern":"^09:"},
              "ends":{"type":["string","null"],"format":"time"},
              "breaks":{"type":"object","additionalProperties":{"type":"string","format":"time"}},
              "previous":{"$ref":"#/components/schemas/Roster"}
            }},
            "Roster":{"type":"object","required":["shifts"],"properties":{
              "shifts":{"type":"array","items":{"$ref":"#/components/schemas/Shift"}}
            }},
            "NamedShift":{"allOf":[{"$ref":"#/components/schemas/Shift"},
              {"type":"object","required":["label"],"properties":{"label":{"type":"string"}}}]},
            "Audit":{"type":"object","required":["at"],"properties":{"at":{"type":"string","format":"date-time"}}},
            "Schedule":{"type":"object","required":["roster","audit"],"properties":{
              "roster":{"$ref":"#/components/schemas/Roster"},"audit":{"$ref":"#/components/schemas/Audit"}
            }}
          }}
        }
        """;

    /// <summary>Verifies that each adapter reaches only its graph and never changes the string DTO declarations.</summary>
    /// <param name="calendar">The adapter selected for calendar dates and times of day.</param>
    /// <param name="instant">The separate adapter selected for date-time values.</param>
    /// <returns>The generation and module layout assertions.</returns>
    [TestCase("none", "none")]
    [TestCase("temporal", "none")]
    [TestCase("none", "temporal")]
    [TestCase("temporal", "luxon")]
    public async Task ProjectsOnlyEnabledFormats(string calendar, string instant)
    {
        var context = await Generate(calendar, instant);
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        var hasCalendar = calendar != "none";
        var hasInstant = instant != "none";
        files.ContainsKey("runtime/calendar-adapter.ts").Should().Be(hasCalendar);
        files.ContainsKey("runtime/date-time-adapter.ts").Should().Be(hasInstant);
        files.ContainsKey("runtime/date-time-codec.ts").Should().Be(hasInstant);
        files.ContainsKey("runtime/date-time.ts").Should().Be(hasInstant);
        files.ContainsKey("runtime/wire-codec.ts").Should().Be(hasInstant || hasCalendar);
        files.ContainsKey("models/schedule/schedule.time.ts").Should().Be(hasInstant || hasCalendar);
        files.ContainsKey("models/audit/audit.time.ts").Should().Be(hasInstant);
        foreach (var name in new[] { "day", "shift", "roster", "namedShift" })
            files.ContainsKey($"models/{name}/{name}.time.ts").Should().Be(hasCalendar, name);

        files["models/shift/shift.ts"].Should().Contain("starts: string").And.NotContain("ValioTime");
        files["models/audit/audit.ts"].Should().Contain("at: string").And.NotContain("ValioInstant");
        if (hasCalendar)
        {
            files["models/shift/shift.time.ts"].Should().Contain(".pipe(valioTimeCodec)")
                .And.Contain("RosterTimeCodec").And.Contain("from \"../../runtime/calendar-adapter\"");
            files["index.ts"].Should().Contain("./runtime/calendar-adapter");
            files["runtime/calendar-adapter.ts"].Should().Contain("ValioDate").And.Contain("ValioTime")
                .And.Contain("valioDateCodec").And.Contain("valioTimeCodec");
        }
    }

    /// <summary>Checks calendar DTO types, nested conversions, wire constraints and inverse encoding.</summary>
    /// <param name="instant">Whether the sibling instant graph also receives a companion.</param>
    /// <returns>The strict TypeScript and real Zod integration checks.</returns>
    [TestCase("none")]
    [TestCase("date")]
    [Category("NodeIntegration")]
    public async Task RoundTripsRecursiveCalendarFields(string instant)
    {
        var context = await Generate("temporal", instant);
        var consumer = new GeneratedFile("calendar-consumer.ts", $$"""
            import { z } from "zod/v4";
            import { ScheduleTimeCodec, type Schedule, type ScheduleWithTime, type ValioDate, type ValioTime,
                type ShiftWithTime, type NamedShiftWithTime } from "./index";
            type Equal<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : false;
            type Assert<T extends true> = T;
            type Input = Assert<Equal<z.input<typeof ScheduleTimeCodec>, Schedule>>;
            type Output = Assert<Equal<z.output<typeof ScheduleTimeCodec>, ScheduleWithTime>>;
            type Inherited = Assert<Equal<NamedShiftWithTime["day"], ValioDate>>;
            type Time = Assert<Equal<ShiftWithTime["ends"], ValioTime | null | undefined>>;
            type MapValue = Assert<Equal<ShiftWithTime["breaks"][string], ValioTime>>;
            type Recursive = Assert<Equal<NonNullable<ShiftWithTime["previous"]>["shifts"][number], ShiftWithTime>>;
            type Instant = Assert<Equal<ScheduleWithTime["audit"]["at"], {{(instant == "date" ? "Date" : "string")}}>>;
            declare const decoded: ScheduleWithTime;
            const wire: Schedule = z.encode(ScheduleTimeCodec, decoded);
            // @ts-expect-error The HTTP DTO requires string dates and times.
            const invalid: Schedule = decoded;
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            $"calendar and {instant} instants", noUncheckedIndexedAccess: true);

        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { z } = require("zod/v4");
            const { Temporal } = require("@js-temporal/polyfill");
            const { ScheduleSchema, ScheduleTimeCodec, NamedShiftTimeCodec, ShiftTimeCodec } = require(path.join(root, "index.js"));
            const { ReadClockQueryParamsSchema } = require(path.join(root, "api/readClock/readClock.params.schema.js"));
            const shift = { day: "2024-02-29", starts: "09:02:03.1234567", breaks: { lunch: "13:45:00.0100+02:30" } };
            const input = {
                roster: { shifts: [{ ...shift, ends: null, previous: { shifts: [shift] } }] },
                audit: { at: "2024-02-29T04:05:06.0100001Z" }
            };
            assert.deepEqual(ScheduleSchema.parse(input), input);
            const value = z.decode(ScheduleTimeCodec, input);
            const first = value.roster.shifts[0];
            assert.ok(first.day instanceof Temporal.PlainDate);
            assert.ok(first.starts instanceof Temporal.PlainTime);
            assert.ok(first.breaks.lunch instanceof Temporal.PlainTime);
            assert.ok(first.previous.shifts[0].day instanceof Temporal.PlainDate);
            assert.equal(first.ends, null);
            assert.equal(value.audit.at instanceof Date, {{(instant == "date" ? "true" : "false")}});
            assert.deepEqual(z.encode(ScheduleTimeCodec, value), input);
            const named = { ...shift, label: "morning" };
            assert.deepEqual(z.encode(NamedShiftTimeCodec, NamedShiftTimeCodec.parse(named)), named);
            assert.equal(ShiftTimeCodec.safeParse({ ...shift, day: "2023-02-29" }).success, false);
            assert.equal(ShiftTimeCodec.safeParse({ ...shift, starts: "10:00:00" }).success, false);
            assert.equal(z.safeEncode(ShiftTimeCodec, { ...first, starts: Temporal.PlainTime.from("10:00") }).success, false);
            assert.equal(ScheduleSchema.safeParse({ ...input, audit: { at: "2024-02-29T04:05:06" } }).success, false);
            for (const at of [shift.starts, shift.breaks.lunch, "10:00:01Z"])
                assert.deepEqual(ReadClockQueryParamsSchema.parse({ at }), { at });
            for (const at of ["24:00:00", "12:04:60", "12:04:00\n", "09:02"])
                assert.equal(ReadClockQueryParamsSchema.safeParse({ at }).success, false);
            console.log("calendar round trip passed");
            """, "@js-temporal/polyfill");
        output.Should().Contain("calendar round trip passed");
    }

    /// <summary>Preserves the default RFC 3339 offset requirement even when instant conversion is enabled.</summary>
    /// <returns>The wire validator assertions for the non-calendar profile.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task InstantAdapterAloneStillRequiresTimeOffsets()
    {
        var context = await Generate("none", "date");
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { ShiftSchema } = require(path.join(root, "index.js"));
            const shift = { day: "2024-02-29", starts: "09:02:03", breaks: {} };
            assert.equal(ShiftSchema.safeParse(shift).success, false);
            assert.equal(ShiftSchema.safeParse({ ...shift, starts: "09:02:03Z" }).success, true);
            console.log("strict wire time passed");
            """);
        output.Should().Contain("strict wire time passed");
    }

    /// <summary>Runs the normal OpenAPI and TypeScript pipeline with the two adapters configured independently.</summary>
    /// <param name="calendar">The date and time adapter identifier.</param>
    /// <param name="instant">The date-time adapter identifier.</param>
    /// <returns>The SDK files emitted for the selected options.</returns>
    private static async Task<GenerationContext> Generate(string calendar, string instant)
    {
        using var harness = new PipelineTestHarness();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"],
            ValidationLibrary = "zod4",
            CalendarAdapter = calendar,
            DateTimeAdapter = instant
        });
    }
}
