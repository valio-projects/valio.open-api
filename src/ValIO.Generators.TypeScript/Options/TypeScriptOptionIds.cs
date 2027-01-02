namespace ValIO.Generators.TypeScript.Options;

/// <summary>Defines the canonical identifiers used by TypeScript generator options.</summary>
public static class TypeScriptOptionIds
{
    public static class Transport
    {
        public const string Fetch = "fetch";
        public const string Axios = "axios";
        public const string Ky = "ky";
        public const string Undici = "undici";
        public const string OFetch = "ofetch";
        public const string Got = "got";
        public const string AngularRxjs = "angular-rxjs";
        public const string AngularPromise = "angular-promise";
        public const string Solid = "solid";

        /// <summary>Next.js (App Router) server-safe fetch client with cache tags + revalidation.</summary>
        public const string Nextjs = "nextjs";
    }

    /// <summary>Identifies the representation used for the declared wire enum values.</summary>
    public static class EnumFormat
    {
        /// <summary>A union of the exact string or numeric literals.</summary>
        public const string Union = "union";

        /// <summary>A native TypeScript enum with explicit wire values.</summary>
        public const string Native = "enum";

        /// <summary>A constant object and a same-named type-only union.</summary>
        public const string ConstantObject = "constObject";

        /// <summary>Canonicalizes typed and JSON options without silently replacing unsupported alternatives.</summary>
        /// <param name="value">Input supplied by the consuming application or editor.</param>
        /// <returns>The canonical representation name or the supplied name for an actionable validation error.</returns>
        public static string Normalize(string value) => value.Trim().ToLowerInvariant() switch
        {
            "union" => Union,
            "enum" => Native,
            "constobject" => ConstantObject,
            _ => value
        };
    }

    public static class Validation
    {
        public const string Zod3 = "zod3";
        public const string Zod4 = "zod4";
        public const string Valibot = "valibot";
        public const string TypeBox = "typebox";
    }

    /// <summary>Identifies the output type of opt-in OpenAPI date-time adapter schemas.</summary>
    public static class DateTimeAdapter
    {
        /// <summary>Generates only the regular string-based date-time contracts.</summary>
        public const string None = "none";

        /// <summary>Generates adapter schemas that decode date-time strings to Day.js values.</summary>
        public const string Dayjs = "dayjs";

        /// <summary>Generates adapter schemas that decode date-time strings to JavaScript Date values.</summary>
        public const string Date = "date";

        /// <summary>Decodes RFC 3339 timestamps to UTC Luxon DateTime instances.</summary>
        public const string Luxon = "luxon";

        /// <summary>Decodes instants with nanosecond precision using the Temporal polyfill.</summary>
        public const string Temporal = "temporal";
    }

    /// <summary>Calendar adapters never infer a time zone for a local date or wall-clock time.</summary>
    public static class CalendarAdapter
    {
        /// <summary>Leaves OpenAPI date and time values as strings.</summary>
        public const string None = "none";

        /// <summary>Generates Temporal.PlainDate and Temporal.PlainTime codecs.</summary>
        public const string Temporal = "temporal";
    }

    /// <summary>Providers for durations, which have neither an epoch nor an implicit time zone.</summary>
    public static class DurationAdapter
    {
        /// <summary>Retains the ISO 8601 duration on the wire and in every generated model.</summary>
        public const string None = "none";

        /// <summary>Projects a duration into its calendar and time components without normalizing months to days.</summary>
        public const string Temporal = "temporal";
    }

    /// <summary>Supported generated query libraries for TypeScript.</summary>
    public static class QueryWrapper
    {
        public const string TanStackReact = "tanstack-react";
        public const string TanStackVue = "tanstack-vue";
        public const string TanStackAngular = "tanstack-angular";
        public const string TanStackSolid = "tanstack-solid";
        public const string TanStackSvelte = "tanstack-svelte";
        public const string Swr = "swr";
    }

    public static class MockLibrary
    {
        public const string Msw = "msw";
    }

    /// <summary>
    /// Suffix appended to the per-operation discriminated-union result type name
    /// (e.g. <c>{Operation}Results</c>). Configurable to avoid clashes with generated
    /// model names. Presets below are recommended; custom strings are also accepted.
    /// </summary>
    public static class ResultSuffix
    {
        public const string Result = "Result";
        public const string Results = "Results";
        public const string Response = "Response";
        public const string Responses = "Responses";

        /// <summary>Default suffix when none is configured.</summary>
        public const string Default = Results;
    }

    /// <summary>
    /// How fields typed as <c>Guid</c>/<c>Uuid</c> (IR <c>IrPrimitiveKind.Uuid</c>) are validated
    /// in generated schemas.
    /// </summary>
    public static class UuidFormat
    {
        /// <summary>Canonical hexadecimal UUID text validated consistently across libraries, including nil and max UUID values.</summary>
        public const string Guid = "guid";

        /// <summary>Plain string, no UUID refinement.</summary>
        public const string String = "string";

        /// <summary>String validated against a shared UUID format regex constant.</summary>
        public const string Regex = "regex";

        /// <summary>Default when none is configured (backward-compatible).</summary>
        public const string Default = Guid;

        /// <summary>Format-only UUID regex source with strict end-of-input matching and no version or variant enforcement.</summary>
        public const string Pattern = @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(?![\s\S])";

        /// <summary>Name of the generated constant file (under the schemas folder) and its exports.</summary>
        public const string ConstFileName = "formats";
        public const string RegexConstName = "UUID_REGEX";
        public const string PatternConstName = "UUID_PATTERN";

        /// <summary>Normalises a configured value to a canonical mode; null/unknown → <see cref="Default"/>.</summary>
        public static string Resolve(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return Default;
            return value.Trim().ToLowerInvariant() switch
            {
                "guid" or "uuid" => Guid,
                "string" or "none" or "plain" => String,
                "regex" or "pattern" => Regex,
                _ => Default,
            };
        }
    }
}
