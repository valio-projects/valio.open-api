using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the optional provider packages in the generated TypeScript SDK.</summary>
[TestFixture]
public sealed class DateTimeProviderTests
{
    /// <summary>Checks that each instant adapter introduces only its own runtime dependency.</summary>
    /// <param name="provider">The requested instant adapter.</param>
    /// <param name="package">The npm dependency implementing that adapter.</param>
    /// <returns>The generation and dependency assertions.</returns>
    [TestCase("temporal", "@js-temporal/polyfill")]
    [TestCase("luxon", "luxon")]
    public async Task EmitsOnlyTheRequestedProvider(string provider, string package)
    {
        var context = await Generate(provider);
        var sources = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        sources["runtime/date-time-adapter.ts"].Should().Contain($"from \"{package}\"");
        sources.Should().NotContainKey("runtime/calendar-adapter.ts");
        foreach (var other in new[] { "dayjs", "luxon", "@js-temporal/polyfill" }.Except([package]))
            sources.Values.Should().NotContain(source => source.Contains($"\"{other}\"", StringComparison.Ordinal));
    }

    /// <summary>Verifies offset conversion, provider precision and lossless re-encoding of unchanged wire values.</summary>
    /// <param name="provider">The requested instant adapter.</param>
    /// <param name="instantType">The exact TypeScript representation of an instant.</param>
    /// <returns>The strict compiler check and live library assertions.</returns>
    [TestCase("temporal", "import('@js-temporal/polyfill').Temporal.Instant")]
    [TestCase("luxon", "import('luxon').DateTime")]
    [Category("NodeIntegration")]
    public async Task RoundTripsUtcInstantsWithOriginalOffsetsAndPrecision(string provider, string instantType)
    {
        var context = await Generate(provider);
        var consumer = new GeneratedFile("provider-consumer.ts", $$"""
            import { type ValioInstant, type AppointmentWithTime, valioDateTimeCodec } from "./index";
            import { z } from "zod/v4";
            type Equal<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : false;
            type Assert<T extends true> = T;
            type Instant = Assert<Equal<ValioInstant, {{instantType}}>>;
            type Projected = Assert<Equal<AppointmentWithTime["at"], ValioInstant>>;
            type Wire = Assert<Equal<z.input<typeof valioDateTimeCodec>, string>>;
            type Decoded = Assert<Equal<z.output<typeof valioDateTimeCodec>, ValioInstant>>;
            type Clock = Assert<Equal<AppointmentWithTime["clock"], string>>;
            """);
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles, consumer],
            $"{provider} instant types", noUncheckedIndexedAccess: true);

        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            const { z } = require("zod/v4");
            const { valioDateTimeCodec: codec, isValioInstant, parseValioDateTime } = require(path.join(root, "index.js"));
            const text = "2024-02-29T01:02:03.1234567+05:30";
            const instant = z.decode(codec, text);
            assert.ok(isValioInstant(instant));
            for (const value of [text, "1969-12-31T23:59:59.9999999Z", "0001-01-01t00:00:00z",
                "2024-02-28T19:32:03.1234568Z", "2024-03-01T22:15:54.12345678901-03:30"]) {
                assert.equal(z.encode(codec, codec.parse(value)), value);
            }
            if ("{{provider}}" === "temporal") {
                const { Temporal } = require("@js-temporal/polyfill");
                assert.ok(instant instanceof Temporal.Instant);
                for (const invalid of [Object.create(Temporal.Instant.prototype), new Proxy(instant, {})]) {
                    assert.equal(isValioInstant(invalid), false);
                    assert.equal(z.safeEncode(codec, invalid).success, false);
                }
                assert.equal(instant.toString(), "2024-02-28T19:32:03.1234567Z");
                assert.equal(z.encode(codec, instant.add({ nanoseconds: 100 })), "2024-02-28T19:32:03.1234568Z");
                assert.equal(codec.parse("1969-12-31T23:59:59.9999999Z").epochNanoseconds, -100n);
            } else {
                const { DateTime } = require("luxon");
                assert.ok(DateTime.isDateTime(instant));
                assert.equal(instant.zoneName, "UTC");
                assert.equal(instant.toISO(), "2024-02-28T19:32:03.123Z");
                const changed = instant.setZone("UTC-05:00").plus({ milliseconds: 1 });
                assert.equal(z.encode(codec, changed), "2024-02-28T19:32:03.124Z");
                assert.equal(z.safeEncode(codec, DateTime.invalid("invalid")).success, false);
                const tooLarge = Object.create(instant, { toMillis: { value: () => 8640000000000001 } });
                assert.ok(DateTime.isDateTime(tooLarge));
                assert.equal(isValioInstant(tooLarge), false);
                assert.equal(z.safeEncode(codec, tooLarge).success, false);
                let reads = 0;
                const changedAfterCheck = Object.create(instant, { toMillis: { value: () => {
                    if (++reads === 1) return instant.toMillis();
                    throw new Error("private provider detail");
                } } });
                const nested = z.object({ when: codec });
                const failed = z.safeEncode(nested, { when: changedAfterCheck });
                assert.equal(failed.success, false);
                assert.deepEqual(failed.error.issues[0].path, ["when"]);
                assert.equal(failed.error.issues[0].message, "Expected a valid RFC 3339 date-time.");
                const original = DateTime.fromMillis;
                try {
                    DateTime.fromMillis = () => { throw new RangeError("private provider detail"); };
                    const rejected = nested.safeParse({ when: text });
                    assert.equal(rejected.success, false);
                    assert.deepEqual(rejected.error.issues[0].path, ["when"]);
                    assert.equal(rejected.error.issues[0].message, "Expected a valid RFC 3339 date-time.");
                } finally {
                    DateTime.fromMillis = original;
                }
            }
            for (const invalid of ["2024-02-30T00:00:00Z", "2024-01-01T00:00:00", "2016-12-31T23:59:60Z",
                "2024-01-01T00:00:00+05:30:01", "2024-01-01T00:00:00+24:00", text + "[Asia/Kolkata]", null]) {
                assert.equal(parseValioDateTime(invalid), undefined);
                assert.equal(codec.safeParse(invalid).success, false);
            }
            assert.equal(z.safeEncode(codec, new Date()).success, false);
            console.log("instant provider passed");
            """, provider == "temporal" ? "@js-temporal/polyfill" : "luxon");
        output.Should().Contain("instant provider passed");
    }

    /// <summary>Ensures wall-clock values never shift across time zones or acquire an invented offset.</summary>
    /// <returns>The compilation and runtime assertions for mixed Luxon and Temporal types.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task KeepsCalendarFieldsIndependentOfTheInstantProvider()
    {
        var context = await Generate("luxon", "temporal");
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "Luxon with Temporal calendar fields",
            noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { z } = require("zod/v4");
            const { Temporal } = require("@js-temporal/polyfill");
            const { DateTime } = require("luxon");
            const { AppointmentTimeCodec, valioDateCodec, valioTimeCodec } = require(path.join(root, "index.js"));
            const wire = { at: "2024-02-29T00:00:00.0000001+14:00", day: "2024-02-29", clock: "00:00:00.0000001+14:00" };
            const view = AppointmentTimeCodec.parse(wire);
            assert.ok(DateTime.isDateTime(view.at));
            assert.equal(view.at.toISODate(), "2024-02-28");
            assert.ok(view.day instanceof Temporal.PlainDate);
            assert.equal(view.day.toString(), wire.day);
            assert.ok(view.clock instanceof Temporal.PlainTime);
            assert.equal(view.clock.toString(), "00:00:00.0000001");
            assert.deepEqual(z.encode(AppointmentTimeCodec, view), wire);
            const changed = { ...view, day: view.day.add({ days: 1 }), clock: view.clock.add({ nanoseconds: 100 }) };
            assert.deepEqual(z.encode(AppointmentTimeCodec, changed), { ...wire, day: "2024-03-01", clock: "00:00:00.0000002" });
            for (const value of ["00:00:00", "12:00:00.0000000", "12:00:00.0000001", "23:59:59.9999999",
                "12:00:00.000000100Z", "12:00:00.000000100z", "12:00:00.0000001000-05:30"]) {
                assert.equal(z.encode(valioTimeCodec, valioTimeCodec.parse(value)), value);
            }
            for (const value of ["12:00", "24:00:00", "23:59:60Z", "01:02:03+24:00", "01:02:03+01:02:03", wire.at])
                assert.equal(valioTimeCodec.safeParse(value).success, false);
            for (const value of ["2023-02-29", "2024-02-29Z", "2024-02-30", wire.at])
                assert.equal(valioDateCodec.safeParse(value).success, false);
            assert.equal(z.safeEncode(valioDateCodec, view.clock).success, false);
            assert.equal(z.safeEncode(valioTimeCodec, view.day).success, false);
            for (const field of ["day", "clock"]) {
                const good = view[field];
                for (const invalid of [Object.create(Object.getPrototypeOf(good)), new Proxy(good, {})]) {
                    const result = z.safeEncode(AppointmentTimeCodec, { ...view, [field]: invalid });
                    assert.equal(result.success, false);
                    assert.deepEqual(result.error.issues[0].path, [field]);
                }
            }
            console.log("independent calendar passed");
            """, "@js-temporal/polyfill", "luxon");
        output.Should().Contain("independent calendar passed");
    }

    /// <summary>Generates an appointment with all three formats to exercise independent provider selection.</summary>
    /// <param name="instant">The instant package selected for date-time values.</param>
    /// <param name="calendar">The optional adapter for dates and times of day.</param>
    /// <returns>The generated SDK with its runtime and barrel exports.</returns>
    private static async Task<GenerationContext> Generate(string instant, string calendar = "none")
    {
        const string contract = """
            {
              "openapi":"3.1.0", "info":{"title":"Calendar","version":"1"}, "paths":{},
              "components":{"schemas":{
                "Appointment":{"type":"object","required":["at","day","clock"],"properties":{
                  "at":{"type":"string","format":"date-time"},
                  "day":{"type":"string","format":"date"},
                  "clock":{"type":"string","format":"time"}
                }}
              }}
            }
            """;
        using var harness = new PipelineTestHarness();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch"],
            ValidationLibrary = "zod4",
            DateTimeAdapter = instant,
            CalendarAdapter = calendar,
        });
    }
}
