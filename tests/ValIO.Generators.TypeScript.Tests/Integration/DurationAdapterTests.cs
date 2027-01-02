using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the duration adapter both independently and beside other time providers.</summary>
[TestFixture]
public sealed class DurationAdapterTests
{
    /// <summary>A scalar alias, its parent and a sibling that contains only ordinary strings.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Timing","version":"1"}, "paths":{},
          "components":{"schemas":{
            "Interval":{"type":"string","format":"duration"},
            "Labels":{"type":"object","properties":{
              "description":{"type":"string"}, "legacy":{"type":"string","format":"time-span"}
            }},
            "Timing":{"type":"object","required":["elapsed","steps","title","at","day","clock"],"properties":{
              "elapsed":{"type":"string","format":"duration","pattern":"^PT"},
              "steps":{"type":"array","items":{"$ref":"#/components/schemas/Interval"}},
              "title":{"type":"string"},
              "legacy":{"type":"string","format":"timespan"},
              "at":{"type":"string","format":"date-time"},
              "day":{"type":"string","format":"date"},
              "clock":{"type":"string","format":"time"}
            }}
          }}
        }
        """;

    /// <summary>Checks that only duration strings participate and the HTTP contracts retain their original types.</summary>
    /// <param name="provider">The requested duration provider.</param>
    /// <param name="others">Whether the calendar and instant providers are enabled independently.</param>
    /// <returns>The generation and module assertions.</returns>
    [TestCase("none", false)]
    [TestCase("none", true)]
    [TestCase("temporal", false)]
    [TestCase("temporal", true)]
    public async Task ProjectsOnlyDurationStrings(string provider, bool others)
    {
        var context = await Generate(provider, others);
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        var enabled = provider == "temporal";
        files.ContainsKey("runtime/duration-adapter.ts").Should().Be(enabled);
        files.ContainsKey("runtime/date-time-adapter.ts").Should().Be(others);
        files.ContainsKey("runtime/calendar-adapter.ts").Should().Be(others);
        files.ContainsKey("runtime/wire-codec.ts").Should().Be(enabled || others);
        files.ContainsKey("models/interval/interval.time.ts").Should().Be(enabled);
        files.ContainsKey("models/timing/timing.time.ts").Should().Be(enabled || others);
        files.Should().NotContainKey("models/labels/labels.time.ts");
        files["models/timing/timing.ts"].Should().Contain("elapsed: string").And.NotContain("ValioDuration");
        files["models/timing/timing.schema.ts"].Should().Contain("valioConstraints.duration").And.NotContain("valioDurationCodec");
        if (enabled)
        {
            files["index.ts"].Should().Contain("./runtime/duration-adapter");
            files["models/timing/timing.time.ts"].Should().Contain(".pipe(valioDurationCodec)")
                .And.Contain("IntervalTimeCodec").And.Contain("title: string");
        }
        else
            files.Values.Should().NotContain(source => source.Contains("valioDurationCodec", StringComparison.Ordinal));
    }

    /// <summary>Ensures the standalone adapter has its wire predicate even without generated schema imports.</summary>
    /// <returns>The assertions for the runtime dependency and absence of duplicate modules.</returns>
    [Test]
    public async Task IncludesSharedPredicatesWithoutModelValidators()
    {
        const string empty = """{"openapi":"3.1.0","info":{"title":"Empty","version":"1"},"paths":{}}""";
        var context = await Generate("temporal", others: false, contract: empty);
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        files["runtime/constraints.ts"].Should().Contain("export const duration");
        files["runtime/duration-adapter.ts"].Should().Contain("from \"./constraints\"");
    }

    /// <summary>Checks the declaration types and shared model encoding for all active providers.</summary>
    /// <returns>The strict compiler and Node runtime assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ComposesWithDayJsAndTemporalCalendarWithoutSharingWireValues()
    {
        var context = await Generate("temporal", others: true);
        var consumer = new GeneratedFile("duration-consumer.ts", """
            import { type ValioDuration, type Timing, type TimingWithTime, TimingTimeCodec, valioDurationCodec } from "./index";
            import type { Temporal } from "@js-temporal/polyfill";
            import type { Dayjs } from "dayjs";
            import { z } from "zod/v4";
            type Equal<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : false;
            type Assert<T extends true> = T;
            type Duration = Assert<Equal<ValioDuration, Temporal.Duration>>;
            type Wire = Assert<Equal<z.input<typeof valioDurationCodec>, string>>;
            type Decoded = Assert<Equal<z.output<typeof valioDurationCodec>, ValioDuration>>;
            type Original = Assert<Equal<Timing["elapsed"], string>>;
            type Field = Assert<Equal<TimingWithTime["elapsed"], ValioDuration>>;
            type Item = Assert<Equal<TimingWithTime["steps"][number], ValioDuration>>;
            type Legacy = Assert<Equal<TimingWithTime["legacy"], string | undefined>>;
            type Instant = Assert<Equal<TimingWithTime["at"], Dayjs>>;
            type Day = Assert<Equal<TimingWithTime["day"], Temporal.PlainDate>>;
            type Clock = Assert<Equal<TimingWithTime["clock"], Temporal.PlainTime>>;
            declare const decoded: TimingWithTime;
            const wire: Timing = z.encode(TimingTimeCodec, decoded);
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            "Temporal durations with Day.js and Temporal calendar", noUncheckedIndexedAccess: true);

        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { z } = require("zod/v4");
            const dayjs = require("dayjs");
            const { Temporal } = require("@js-temporal/polyfill");
            const { TimingSchema, TimingTimeCodec } = require(path.join(root, "index.js"));
            const wire = {
                elapsed: "PT0007S", steps: ["PT7S", "P001W", "P1Y2M03DT4H05M06S"],
                title: "PT7S", legacy: "00:00:07", at: "2024-02-29T00:00:00.0000001+14:00",
                day: "2024-02-29", clock: "00:00:00.0000001+14:00",
            };
            assert.deepEqual(TimingSchema.parse(wire), wire);
            const view = TimingTimeCodec.parse(wire);
            assert.ok(dayjs.isDayjs(view.at));
            assert.equal(view.at.toISOString(), "2024-02-28T10:00:00.000Z");
            assert.ok(view.day instanceof Temporal.PlainDate);
            assert.ok(view.clock instanceof Temporal.PlainTime);
            assert.ok(view.elapsed instanceof Temporal.Duration);
            assert.equal(view.elapsed.seconds, 7);
            assert.equal(view.steps[0].seconds, 7);
            assert.equal(view.steps[1].weeks, 1);
            assert.equal(view.steps[2].months, 2);
            assert.equal(view.steps[2].minutes, 5);
            assert.equal(view.title, wire.title);
            assert.equal(view.legacy, wire.legacy);
            assert.deepEqual(z.encode(TimingTimeCodec, view), wire);
            const updated = { ...view, elapsed: view.elapsed.with({ seconds: 8 }) };
            assert.deepEqual(z.encode(TimingTimeCodec, updated), { ...wire, elapsed: "PT8S" });
            assert.deepEqual(z.encode(TimingTimeCodec, view), wire);
            console.log("mixed duration providers passed");
            """, "@js-temporal/polyfill", "dayjs");
        output.Should().Contain("mixed duration providers passed");
    }

    /// <summary>Verifies lossless conversion and field-level errors for malformed or unrepresentable values.</summary>
    /// <returns>The runtime assertions for both directions of the generated codecs.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ReportsUnsupportedValuesAtTheAffectedField()
    {
        var context = await Generate("temporal", others: false);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { z } = require("zod/v4");
            const { Temporal } = require("@js-temporal/polyfill");
            const { TimingTimeCodec, IntervalSchema, valioDurationCodec } = require(path.join(root, "index.js"));
            const wire = {
                elapsed: "PT1S", steps: ["P0D"], title: "clock",
                at: "2024-02-29T00:00:00Z", day: "2024-02-29", clock: "12:00:00Z",
            };
            const view = TimingTimeCodec.parse(wire);
            assert.equal(view.at, wire.at);
            assert.equal(view.clock, wire.clock);
            assert.deepEqual(z.encode(TimingTimeCodec, view), wire);
            const checkPath = (result, expected) => {
                assert.equal(result.success, false);
                assert.deepEqual(result.error.issues[0].path, expected);
            };
            for (const text of ["P4294967295Y", "PT9007199254740991S", "PT000S", "P000W"]) {
                const decoded = valioDurationCodec.parse(text);
                assert.equal(z.encode(valioDurationCodec, decoded), text);
            }
            assert.equal(valioDurationCodec.parse("PT9007199254740991S").seconds, Number.MAX_SAFE_INTEGER);
            for (const text of ["P4294967296Y", "PT9007199254740993S", "P1DT9007199254740991S"]) {
                assert.equal(IntervalSchema.safeParse(text).success, true);
                checkPath(TimingTimeCodec.safeParse({ ...wire, steps: ["P0D", text] }), ["steps", 1]);
            }
            for (const text of ["P", "PT", "-P1D", "P1W2D", "PT1.0000000001S", "PT0.5S", "00:00:07"]) {
                assert.equal(IntervalSchema.safeParse(text).success, false);
                assert.equal(valioDurationCodec.safeParse(text).success, false);
            }
            checkPath(TimingTimeCodec.safeParse({ ...wire, elapsed: "P1D" }), ["elapsed"]);
            for (const invalid of [Temporal.Duration.from("P1D"), Temporal.Duration.from("-PT1S"),
                Temporal.Duration.from("PT0.000000001S"), Object.create(Temporal.Duration.prototype)]) {
                checkPath(z.safeEncode(TimingTimeCodec, { ...view, elapsed: invalid }), ["elapsed"]);
            }
            console.log("duration errors passed");
            """, "@js-temporal/polyfill");
        output.Should().Contain("duration errors passed");
    }

    /// <summary>Runs generation with an independently selected duration provider.</summary>
    /// <param name="provider">The requested duration provider.</param>
    /// <param name="others">Whether to include the Day.js and Temporal calendar providers.</param>
    /// <param name="contract">The source document, defaulting to the mixed timing fixture.</param>
    /// <returns>The generated SDK, including its barrel and validator modules.</returns>
    private static async Task<GenerationContext> Generate(string provider, bool others, string contract = Contract)
    {
        using var harness = new PipelineTestHarness();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"],
            ValidationLibrary = "zod4",
            DurationAdapter = provider,
            DateTimeAdapter = others ? "dayjs" : "none",
            CalendarAdapter = others ? "temporal" : "none"
        });
    }
}
