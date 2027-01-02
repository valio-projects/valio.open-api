using System.Text.Json;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Steps;

namespace ValIO.Generators.TypeScript.Options;

/// <summary>Describes and parses TypeScript generator options independently from transport execution.</summary>
public sealed class TypeScriptOptionsDescriptor : IGeneratorOptionsDescriptor
{
    private static readonly OptionChoice[] TransportChoices =
    [
        new("fetch",            "Fetch API",            "ts.transports.fetch.desc"),
        new("axios",            "Axios",                "ts.transports.axios.desc"),
        new("ky",               "Ky",                   "ts.transports.ky.desc"),
        new("undici",           "Undici",               "ts.transports.undici.desc"),
        new("ofetch",           "ofetch",               "ts.transports.ofetch.desc"),
        new("got",              "got",                  "ts.transports.got.desc"),
        new("angular-rxjs",     "Angular HttpClient (RxJS)", "ts.transports.angularRxjs.desc"),
        new("angular-promise",  "Angular HttpClient (Promise)", "ts.transports.angularPromise.desc"),
        new("solid",            "SolidStart fetch",     "ts.transports.solid.desc"),
        new("nextjs",           "Next.js fetch",        "ts.transports.nextjs.desc"),
    ];

    /// <summary>Representations supported by the enum builder, shared by the editor and the profile validator.</summary>
    private static readonly OptionChoice[] EnumFormatChoices =
    [
        new(TypeScriptOptionIds.EnumFormat.Union, "Literal union",   "ts.enumFormat.union.desc"),
        new(TypeScriptOptionIds.EnumFormat.Native, "TS enum",        "ts.enumFormat.enum.desc"),
        new(TypeScriptOptionIds.EnumFormat.ConstantObject, "const object",   "ts.enumFormat.constObject.desc"),
    ];

    private static readonly OptionChoice[] ValidationChoices =
    [
        new("zod3",    "Zod 3",   "ts.validation.zod3.desc"),
        new("zod4",    "Zod 4",   "ts.validation.zod4.desc"),
        new("valibot", "Valibot", "ts.validation.valibot.desc"),
        new("typebox", "TypeBox", "ts.validation.typebox.desc"),
    ];

    /// <summary>The supported output types offered for date-time adapter schemas.</summary>
    private static readonly OptionChoice[] DateTimeAdapterChoices =
    [
        new(TypeScriptOptionIds.DateTimeAdapter.None, "String contracts only"),
        new(TypeScriptOptionIds.DateTimeAdapter.Dayjs, "Day.js"),
        new(TypeScriptOptionIds.DateTimeAdapter.Date, "JavaScript Date"),
        new(TypeScriptOptionIds.DateTimeAdapter.Luxon, "Luxon DateTime"),
        new(TypeScriptOptionIds.DateTimeAdapter.Temporal, "Temporal.Instant"),
    ];

    /// <summary>Calendar-only providers exposed to CLI and graphical configuration tools.</summary>
    private static readonly OptionChoice[] CalendarAdapterChoices =
    [
        new(TypeScriptOptionIds.CalendarAdapter.None, "String contracts only"),
        new(TypeScriptOptionIds.CalendarAdapter.Temporal, "Temporal.PlainDate and Temporal.PlainTime"),
    ];

    /// <summary>Duration providers selectable independently of timestamps and wall-clock readings.</summary>
    private static readonly OptionChoice[] DurationAdapterChoices =
    [
        new(TypeScriptOptionIds.DurationAdapter.None, "String contracts only"),
        new(TypeScriptOptionIds.DurationAdapter.Temporal, "Temporal.Duration"),
    ];

    private static readonly OptionChoice[] QueryWrapperChoices =
    [
        new("tanstack-react",   "TanStack Query — React",   "ts.queryWrapper.tanstackReact.desc"),
        new("tanstack-vue",     "TanStack Query — Vue",     "ts.queryWrapper.tanstackVue.desc"),
        new("tanstack-angular", "TanStack Query — Angular", "ts.queryWrapper.tanstackAngular.desc"),
        new("tanstack-solid",   "TanStack Query — Solid",   "ts.queryWrapper.tanstackSolid.desc"),
        new("tanstack-svelte",  "TanStack Query — Svelte",  "ts.queryWrapper.tanstackSvelte.desc"),
        new("swr",              "SWR",                      "ts.queryWrapper.swr.desc"),
    ];

    private static readonly OptionChoice[] QueryTransportChoices =
    [
        new("fetch", "Fetch API", "ts.queryTransport.fetch.desc"),
        new("axios", "Axios",     "ts.queryTransport.axios.desc"),
        new("ky",    "Ky",        "ts.queryTransport.ky.desc"),
    ];

    private static readonly OptionChoice[] MockChoices =
    [
        new("msw", "Mock Service Worker", "ts.mocks.msw.desc"),
    ];

    private static readonly OptionChoice[] UuidFormatChoices =
    [
        new("guid",   "Built-in uuid validator", "ts.uuidFormat.guid.desc"),
        new("string", "Plain string",            "ts.uuidFormat.string.desc"),
        new("regex",  "Shared format regex",     "ts.uuidFormat.regex.desc"),
    ];

    private static readonly OptionChoice[] ResultSuffixChoices =
    [
        new("Results",   "Results (default)", "ts.resultTypeSuffix.results.desc"),
        new("Result",    "Result",            "ts.resultTypeSuffix.result.desc"),
        new("Response",  "Response",          "ts.resultTypeSuffix.response.desc"),
        new("Responses", "Responses",         "ts.resultTypeSuffix.responses.desc"),
    ];

    /// <inheritdoc />
    public object? ParseOptions(Dictionary<string, JsonElement> rawOptions, out IReadOnlyList<string> errors)
    {
        var errorList = new List<string>();
        var opts = new TypeScriptGenerationOptions();
        TypeScriptQueryPolicyParser.Parse(rawOptions, opts, errorList);

        if (rawOptions.TryGetValue("generateDefaultValues", out var defaults))
        {
            if (defaults.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.GenerateDefaultValues = defaults.GetBoolean();
            else
                errorList.Add("Option 'generateDefaultValues' must be a boolean");
        }

        if (rawOptions.TryGetValue("includeResponseHeaders", out var responseHeaders))
        {
            if (responseHeaders.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.IncludeResponseHeaders = responseHeaders.GetBoolean();
            else
                errorList.Add("Option 'includeResponseHeaders' must be a boolean");
        }

        if (rawOptions.TryGetValue("exactJsonNumbers", out var exactJsonNumbers))
        {
            if (exactJsonNumbers.ValueKind is JsonValueKind.True or JsonValueKind.False)
                opts.ExactJsonNumbers = exactJsonNumbers.GetBoolean();
            else
                errorList.Add("Option 'exactJsonNumbers' must be a boolean");
        }

        opts.DetailedValidation = ReadBoolean(rawOptions, "detailedValidation", errorList);
        opts.AxiosDiagnostics = ReadBoolean(rawOptions, "axiosDiagnostics", errorList);
        opts.TransportDiagnostics = ReadBoolean(rawOptions, "transportDiagnostics", errorList);
        opts.TransportOpenTelemetry = ReadBoolean(rawOptions, "transportOpenTelemetry", errorList);
        opts.SignalRDiagnostics = ReadBoolean(rawOptions, "signalRDiagnostics", errorList);
        opts.SignalRValidation = ReadBoolean(rawOptions, "signalRValidation", errorList);
        opts.SignalROpenTelemetry = ReadBoolean(rawOptions, "signalROpenTelemetry", errorList);
        opts.SignalRFrameworks = TypeScriptSignalRFrameworks.Parse(rawOptions, errorList);
        opts.ThrowOnResponseParseError = ReadBoolean(rawOptions, "throwOnResponseParseError", errorList);
        opts.EmitResponseParseErrorHook = ReadBoolean(rawOptions, "emitResponseParseErrorHook", errorList);

        if (rawOptions.TryGetValue("transports", out var transports))
            opts.Transports = ReadTransports(transports, errorList);

        if (rawOptions.TryGetValue("enumFormat", out var enumFmt))
        {
            if (enumFmt.ValueKind == JsonValueKind.String)
                opts.EnumFormat = enumFmt.GetString()!;
            else
                errorList.Add("Option 'enumFormat' must be a string");
        }

        opts.DateTimeAdapter = ReadProvider(rawOptions, "dateTimeAdapter", opts.DateTimeAdapter, errorList);
        opts.CalendarAdapter = ReadProvider(rawOptions, "calendarAdapter", opts.CalendarAdapter, errorList);
        opts.DurationAdapter = ReadProvider(rawOptions, "durationAdapter", opts.DurationAdapter, errorList);

        if (rawOptions.TryGetValue("validation", out var validation))
        {
            var validationName = validation.ValueKind == JsonValueKind.String ? validation.GetString() : null;
            // Only an omitted validation option can select the adapter's default library.
            opts.ValidationLibrary = opts.UsesTimeProjection || opts.SignalRValidation
                ? validationName?.Trim().ToLowerInvariant() ?? string.Empty
                : NormalizeValidation(validationName, errorList);
        }

        if (rawOptions.TryGetValue("queryWrapper", out var qw))
        {
            if (qw.ValueKind == JsonValueKind.String)
                opts.QueryWrapper = NormalizeQueryWrapper(qw.GetString(), errorList);
            else if (qw.ValueKind != JsonValueKind.Null)
                errorList.Add("Option 'queryWrapper' must be a string or null");
        }

        // Which client transport the query hooks wrap (ky/axios/fetch). Accept "queryTransport" (primary) and
        // "hookTransport" (alias). Left null → resolved from the selected transports at generation time.
        if (rawOptions.TryGetValue("queryTransport", out var qt) && qt.ValueKind == JsonValueKind.String)
            opts.QueryTransport = NormalizeQueryTransport(qt.GetString(), errorList);
        else if (rawOptions.TryGetValue("hookTransport", out var ht) && ht.ValueKind == JsonValueKind.String)
            opts.QueryTransport = NormalizeQueryTransport(ht.GetString(), errorList);

        // Accept both "mocks" and "mockLibrary" config keys for symmetry with
        // "validation" / "validationLibrary"-style aliases the user may already use.
        if (rawOptions.TryGetValue("mocks", out var mocks) && mocks.ValueKind == JsonValueKind.String)
            opts.MockLibrary = NormalizeMockLibrary(mocks.GetString(), errorList);
        else if (rawOptions.TryGetValue("mockLibrary", out var mockLibrary) && mockLibrary.ValueKind == JsonValueKind.String)
            opts.MockLibrary = NormalizeMockLibrary(mockLibrary.GetString(), errorList);

        // Suffix for the result-union type name. Accept "resultTypeSuffix" (primary) and
        // "resultSuffix" (alias). Presets are recommended; custom strings pass through.
        if (rawOptions.TryGetValue("uuidFormat", out var uuidFormat) && uuidFormat.ValueKind == JsonValueKind.String)
            opts.UuidFormat = TypeScriptOptionIds.UuidFormat.Resolve(uuidFormat.GetString());

        if (rawOptions.TryGetValue("resultTypeSuffix", out var resultSuffix) && resultSuffix.ValueKind == JsonValueKind.String)
            opts.ResultTypeSuffix = NormalizeResultSuffix(resultSuffix.GetString());
        else if (rawOptions.TryGetValue("resultSuffix", out var resultSuffixAlias) && resultSuffixAlias.ValueKind == JsonValueKind.String)
            opts.ResultTypeSuffix = NormalizeResultSuffix(resultSuffixAlias.GetString());

        // Optional prefix for the result-union type name. Accept "resultTypePrefix" (primary) and
        // "resultPrefix" (alias). Passed through trimmed; empty means no prefix.
        if (rawOptions.TryGetValue("resultTypePrefix", out var resultPrefix) && resultPrefix.ValueKind == JsonValueKind.String)
            opts.ResultTypePrefix = resultPrefix.GetString()?.Trim() ?? string.Empty;
        else if (rawOptions.TryGetValue("resultPrefix", out var resultPrefixAlias) && resultPrefixAlias.ValueKind == JsonValueKind.String)
            opts.ResultTypePrefix = resultPrefixAlias.GetString()?.Trim() ?? string.Empty;

        // Custom axios instance: { "axios": { "customInstancePath": "...", "customInstanceName": "..." } }.
        if (rawOptions.TryGetValue("axios", out var axios) && axios.ValueKind == JsonValueKind.Object)
        {
            var axiosOpts = new TypeScriptAxiosOptions
            {
                CustomInstancePath = GetStringProperty(axios, "customInstancePath"),
                CustomInstanceName = GetStringProperty(axios, "customInstanceName"),
            };

            var hasPath = !string.IsNullOrWhiteSpace(axiosOpts.CustomInstancePath);
            var hasName = !string.IsNullOrWhiteSpace(axiosOpts.CustomInstanceName);
            if (hasPath ^ hasName)
                errorList.Add("Option 'axios' requires both 'customInstancePath' and 'customInstanceName' to use a custom instance");
            if (hasPath || hasName)
                opts.Axios = axiosOpts;
        }

        // Next.js transport: { "nextjs": { "defaultRevalidate": 60, "generateRevalidateHelpers": true } }.
        if (rawOptions.TryGetValue("nextjs", out var nextjs) && nextjs.ValueKind == JsonValueKind.Object)
        {
            var nextOpts = new TypeScriptNextJsOptions();
            if (nextjs.TryGetProperty("defaultRevalidate", out var dr) && dr.ValueKind == JsonValueKind.Number)
                nextOpts.DefaultRevalidate = dr.GetInt32();
            if (nextjs.TryGetProperty("generateRevalidateHelpers", out var grh)
                && (grh.ValueKind == JsonValueKind.True || grh.ValueKind == JsonValueKind.False))
                nextOpts.GenerateRevalidateHelpers = grh.GetBoolean();
            opts.NextJs = nextOpts;
        }

        // TanStack Query wrapper: { "tanstack": { "resultUnwrapPath": "...", "resultUnwrapName": "..." } }.
        if (rawOptions.TryGetValue("tanstack", out var tanstack) && tanstack.ValueKind == JsonValueKind.Object)
            opts.TanStack = ParseTanStackOptions(tanstack, opts.QueryWrapper, errorList);

        errorList.AddRange(ValidateExactJsonNumbers(opts));
        errorList.AddRange(ValidateDateTimeAdapter(opts));
        ValidateSignalRValidation(opts, errorList);
        ValidateEnumFormat(opts, errorList);
        errors = errorList.AsReadOnly();
        return opts;
    }

    /// <summary>Validates individual transport entries and collapses aliases before creating output modules.</summary>
    /// <param name="value">One name or an ordered list of names supplied by a project.</param>
    /// <param name="errors">Collects errors without losing other valid transports in the same profile.</param>
    /// <returns>Distinct canonical transports preserving the first selection used by query hooks.</returns>
    private static List<string> ReadTransports(JsonElement value, List<string> errors)
    {
        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Array))
        {
            errors.Add("Option 'transports' must be a string or array of strings");
            return [];
        }

        var entries = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value];
        if (entries.Length == 0)
            errors.Add("At least one transport must be specified");
        var transports = new List<string>();
        for (var index = 0; index < entries.Length; index++)
        {
            var item = entries[index];
            if (item.ValueKind != JsonValueKind.String)
            {
                errors.Add($"Option 'transports' at index {index} must be a string");
                continue;
            }

            var canonical = NormalizeTransport(item.GetString(), errors);
            if (canonical is null)
                continue;
            if (!transports.Contains(canonical, StringComparer.Ordinal))
                transports.Add(canonical);
        }
        return transports;
    }

    /// <summary>Normalizes an explicit adapter name and reports a configuration error for other JSON kinds.</summary>
    /// <param name="options">Profile settings as supplied by the caller.</param>
    /// <param name="name">Name shown to the user on type mismatch.</param>
    /// <param name="fallback">The provider selected when the option is absent.</param>
    /// <param name="errors">Collects invalid settings before entering code generation.</param>
    /// <returns>The requested name or the profile default when no valid string was supplied.</returns>
    private static string ReadProvider(Dictionary<string, JsonElement> options, string name, string fallback, List<string> errors)
    {
        if (!options.TryGetValue(name, out var value))
            return fallback;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString()!.Trim().ToLowerInvariant();
        errors.Add($"Option '{name}' must be a string");
        return fallback;
    }

    /// <summary>Reads an opt-in Boolean and records invalid configuration values.</summary>
    /// <param name="options">The supplied generator settings.</param>
    /// <param name="name">The name of the Boolean option.</param>
    /// <param name="errors">The configuration diagnostic collection.</param>
    /// <returns>The configured value or false if it was omitted or invalid.</returns>
    private static bool ReadBoolean(Dictionary<string, JsonElement> options, string name, List<string> errors)
    {
        if (!options.TryGetValue(name, out var value))
            return false;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return value.GetBoolean();
        errors.Add($"Option '{name}' must be a boolean");
        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ValidateOptions(object options)
    {
        if (options is not TypeScriptGenerationOptions opts) return ["Invalid options type"];
        var errors = new List<string>();
        if (opts.Transports.Count == 0) errors.Add("At least one transport must be specified");
        foreach (var name in opts.SignalRFrameworks)
        {
            if (!TypeScriptSignalRFrameworks.Bindings.ContainsKey(name))
                errors.Add($"Unsupported 'signalRFrameworks' entry '{name}'.");
        }
        errors.AddRange(ValidateExactJsonNumbers(opts));
        errors.AddRange(ValidateDateTimeAdapter(opts));
        ValidateSignalRValidation(opts, errors);
        ValidateEnumFormat(opts, errors);
        errors.AddRange(TypeScriptQueryPolicy.ShapeErrors(opts));
        return errors.AsReadOnly();
    }

    /// <summary>Rejects an unsupported enum representation before writing any generated model.</summary>
    /// <param name="options">The canonical enum profile.</param>
    /// <param name="errors">The profile validation issues in discovery order.</param>
    private static void ValidateEnumFormat(TypeScriptGenerationOptions options, List<string> errors)
    {
        if (!EnumFormatChoices.Any(choice => choice.Id == options.EnumFormat))
            errors.Add($"Unknown enumFormat: '{options.EnumFormat}'. Must be one of: {string.Join(", ", EnumFormatChoices.Select(choice => choice.Id))}.");
    }

    /// <summary>Rejects profiles that would emit SignalR checks without a compatible schema library.</summary>
    /// <param name="options">The resolved typed options, including the default validator when omitted.</param>
    /// <param name="errors">The shared collection for independent configuration issues.</param>
    private static void ValidateSignalRValidation(TypeScriptGenerationOptions options, List<string> errors)
    {
        if (options.SignalRValidation &&
            options.ValidationLibrary is not (TypeScriptOptionIds.Validation.Zod3 or TypeScriptOptionIds.Validation.Zod4))
            errors.Add("Option 'signalRValidation' requires Zod 3 or Zod 4.");
    }

    /// <summary>Checks that the configured adapter and schema library support date-time codecs.</summary>
    /// <param name="options">The TypeScript generation options.</param>
    /// <returns>Diagnostics for unknown adapters or an incompatible schema library.</returns>
    private static IEnumerable<string> ValidateDateTimeAdapter(TypeScriptGenerationOptions options)
    {
        var providers = new (string Name, string Value, OptionChoice[] Choices)[]
        {
            ("dateTimeAdapter", options.DateTimeAdapter, DateTimeAdapterChoices),
            ("calendarAdapter", options.CalendarAdapter, CalendarAdapterChoices),
            ("durationAdapter", options.DurationAdapter, DurationAdapterChoices),
        };
        foreach (var (name, value, choices) in providers)
        {
            if (value == TypeScriptOptionIds.DateTimeAdapter.None)
                continue;
            if (!choices.Any(choice => choice.Id == value))
            {
                var valid = string.Join(", ", choices.Select(choice => choice.Id));
                yield return $"Unknown {name}: '{value}'. Must be one of: {valid}.";
                continue;
            }
            if (options.ValidationLibrary != TypeScriptOptionIds.Validation.Zod4)
                yield return $"Option '{name}' requires 'validation' to be 'zod4' (Zod 4.1 or later)";
        }
    }

    /// <summary>Checks that every selected consumer can use lossless JSON.</summary>
    /// <param name="options">Normalized TypeScript generation options.</param>
    /// <returns>Errors for incompatible options.</returns>
    private static IEnumerable<string> ValidateExactJsonNumbers(TypeScriptGenerationOptions options)
    {
        if (!options.ExactJsonNumbers)
            yield break;

        if (options.ValidationLibrary != TypeScriptOptionIds.Validation.Zod4)
            yield return "Option 'exactJsonNumbers' requires Zod 4";

        if (options.Transports.Any(transport => transport is not ("axios" or "nextjs" or "fetch"))
            || TypeScriptClientTransport.ResolveHookClientSuffix(options) == TypeScriptOptionIds.Transport.Ky)
            yield return "Option 'exactJsonNumbers' supports only Axios, Next.js, and Fetch transports";

        if (options.MockLibrary != null)
            yield return "Option 'exactJsonNumbers' does not support generated mock handlers";
    }

    /// <inheritdoc />
    public IReadOnlyList<OptionDescription> GetOptionDescriptions() =>
    [
        new(Name: "generateDefaultValues", Description: "Export explicit OpenAPI defaults including null. Requests keep omitted values absent.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Models"),
        new(Name: "exactJsonNumbers", Description: "Preserve decimal and int64 JSON numbers with lossless-json. Requires Zod 4.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "includeResponseHeaders", Description: "Expose received headers on typed Axios, Fetch, and Next.js results using lowercase names.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "detailedValidation", Description: "Report safe request and response validation issues. Defaults to Zod 4 when validation is unspecified.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "signalRDiagnostics", Description: "Generate typed connection lifecycle events, protocol hooks and snapshots for declared hubs.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "signalRValidation", Description: "Check hub method parameters, results and events with Zod 3 or 4. Defaults to Zod 4 and enables signalRDiagnostics.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "signalROpenTelemetry", Description: "Include OpenTelemetry traces and metrics for SignalR. Implies signalRDiagnostics.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "signalRFrameworks", Description: "Generate React, Vue, Angular, Solid and Svelte bindings for SignalR state. Implies signalRDiagnostics.",
            DefaultValue: null, IsRequired: false, Kind: OptionKind.EnumMulti, Choices: TypeScriptSignalRFrameworks.Choices, Group: "Clients"),
        new(Name: "transportOpenTelemetry", Description: "Generate an optional OpenTelemetry bridge for all selected HTTP clients. Enables HTTP diagnostics.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "transportDiagnostics", Description: "Generate stage-specific diagnostics and safe correlation identifiers for all selected HTTP clients.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "axiosDiagnostics", Description: "Expose typed Axios call stages, safe correlation metadata and exceptions with original causes.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "throwOnResponseParseError", Description: "Throw a diagnostic error when Axios, Fetch, or Next.js cannot decode a typed HTTP failure.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(Name: "emitResponseParseErrorHook", Description: "Expose a per-request hook that receives the parse error and native request and response, and can override the default outcome.",
            DefaultValue: "false", IsRequired: false, Kind: OptionKind.Bool, Group: "Clients"),
        new(
            Name:           "transports",
            Description:    "HTTP transport library to generate clients for. At least one is required.",
            DefaultValue:   "fetch",
            IsRequired:     true,
            Kind:           OptionKind.EnumMulti,
            Choices:        TransportChoices,
            DescriptionKey: "ts.transports.desc",
            Group:          "Clients"),

        new(
            Name:           "enumFormat",
            Description:    "How OpenAPI enums are represented in TypeScript.",
            DefaultValue:   "union",
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        EnumFormatChoices,
            DescriptionKey: "ts.enumFormat.desc",
            Group:          "Models"),

        new(
            Name:           "validation",
            Description:    "Validation library to emit runtime schemas for. Leave empty to skip.",
            DefaultValue:   null,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        ValidationChoices,
            DescriptionKey: "ts.validationLibrary.desc",
            Group:          "Validation"),

        new(
            Name:           "dateTimeAdapter",
            Description:    "Generate date-time adapter schemas for Day.js, JavaScript Date, Luxon or Temporal.Instant alongside string-based HTTP contracts. Requires Zod 4.1 or later. Select zod4 or omit validation.",
            DefaultValue:   TypeScriptOptionIds.DateTimeAdapter.None,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        DateTimeAdapterChoices,
            Group:          "Validation"),

        new(
            Name:           "calendarAdapter",
            Description:    "Decode date and time fields as Temporal.PlainDate and Temporal.PlainTime. Requires Zod 4.1 or later and @js-temporal/polyfill.",
            DefaultValue:   TypeScriptOptionIds.CalendarAdapter.None,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        CalendarAdapterChoices,
            Group:          "Validation"),

        new(
            Name:           "durationAdapter",
            Description:    "Decode ISO 8601 durations as Temporal.Duration. Requires Zod 4.1 or later and @js-temporal/polyfill.",
            DefaultValue:   TypeScriptOptionIds.DurationAdapter.None,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        DurationAdapterChoices,
            Group:          "Validation"),

        new(
            Name:           "queryWrapper",
            Description:    "Optional client wrapper integration (TanStack Query, SWR, ...).",
            DefaultValue:   null,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        QueryWrapperChoices,
            DescriptionKey: "ts.queryWrapper.desc",
            Group:          "Query wrappers",
            DependsOn:      "transports"),

        new(
            Name:           "queryTransport",
            Description:    "Which client transport the generated query hooks wrap (ky/axios/fetch). Defaults to the first client-capable transport in 'transports'; added automatically if not already selected.",
            DefaultValue:   null,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        QueryTransportChoices,
            DescriptionKey: "ts.queryTransport.desc",
            Group:          "Query wrappers",
            DependsOn:      "queryWrapper"),

        new(
            Name:           "mocks",
            Description:    "Generate mock handlers alongside clients.",
            DefaultValue:   null,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        MockChoices,
            DescriptionKey: "ts.mockLibrary.desc",
            Group:          "Testing"),

        new(
            Name:           "uuidFormat",
            Description:    "How Guid/Uuid fields are validated: 'guid' (built-in uuid validator, default), 'string' (no refinement), or 'regex' (shared format-regex constant).",
            DefaultValue:   TypeScriptOptionIds.UuidFormat.Default,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        UuidFormatChoices,
            DescriptionKey: "ts.uuidFormat.desc",
            Group:          "Validation"),

        new(
            Name:           "resultTypeSuffix",
            Description:    "Suffix for the per-operation result-union type name (e.g. {Operation}Results). Presets listed; any custom string is also accepted. Aliased as 'resultSuffix'.",
            DefaultValue:   TypeScriptOptionIds.ResultSuffix.Default,
            IsRequired:     false,
            Kind:           OptionKind.EnumSingle,
            Choices:        ResultSuffixChoices,
            DescriptionKey: "ts.resultTypeSuffix.desc",
            Group:          "Clients"),

        new(
            Name:           "resultTypePrefix",
            Description:    "Optional prefix for the per-operation result-union type name (e.g. {Prefix}{Operation}{ResultTypeSuffix}). Empty by default. Aliased as 'resultPrefix'.",
            DefaultValue:   null,
            IsRequired:     false,
            Kind:           OptionKind.String,
            Choices:        null,
            DescriptionKey: "ts.resultTypePrefix.desc",
            Group:          "Clients"),
    ];

    /// <summary>Resolves published transport aliases to a stable per-client identifier.</summary>
    /// <param name="value">Transport name from the selected profile.</param>
    /// <param name="errors">Receives a diagnostic for an empty or unsupported value.</param>
    /// <returns>The canonical transport name or null on invalid input.</returns>
    private static string? NormalizeTransport(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add("Transport cannot be empty");
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "fetch" => TypeScriptOptionIds.Transport.Fetch,
            "axios" => TypeScriptOptionIds.Transport.Axios,
            "ky" => TypeScriptOptionIds.Transport.Ky,
            "undici" => TypeScriptOptionIds.Transport.Undici,
            "ofetch" => TypeScriptOptionIds.Transport.OFetch,
            "got" => TypeScriptOptionIds.Transport.Got,
            "angular" or "angular-rxjs" => TypeScriptOptionIds.Transport.AngularRxjs,
            "angular-promise" or "angular-async" => TypeScriptOptionIds.Transport.AngularPromise,
            "solid" or "solidstart" or "solid-start" => TypeScriptOptionIds.Transport.Solid,
            "nextjs" or "next" or "next.js" => TypeScriptOptionIds.Transport.Nextjs,
            var unknown => AddError(errors, $"Unknown transport: '{unknown}'")
        };
    }

    /// <summary>Resolves the configured validation library to its canonical identifier.</summary>
    /// <param name="value">The raw library name.</param>
    /// <param name="errors">The collection that receives unknown library diagnostics.</param>
    /// <returns>The canonical library identifier or null if omitted or invalid.</returns>
    private static string? NormalizeValidation(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Trim().ToLowerInvariant() switch
        {
            "zod" or "zod3" => TypeScriptOptionIds.Validation.Zod3,
            "zod4" => TypeScriptOptionIds.Validation.Zod4,
            "valibot" => TypeScriptOptionIds.Validation.Valibot,
            "typebox" or "@sinclair/typebox" => TypeScriptOptionIds.Validation.TypeBox,
            var unknown => AddError(errors, $"Unknown validation library: '{unknown}'")
        };
    }

    private static string? NormalizeQueryWrapper(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Trim().ToLowerInvariant() switch
        {
            "tanstack" or "tanstack-react" or "react-query" => TypeScriptOptionIds.QueryWrapper.TanStackReact,
            "tanstack-vue" => TypeScriptOptionIds.QueryWrapper.TanStackVue,
            "tanstack-angular" => TypeScriptOptionIds.QueryWrapper.TanStackAngular,
            "tanstack-solid" => TypeScriptOptionIds.QueryWrapper.TanStackSolid,
            "tanstack-svelte" => TypeScriptOptionIds.QueryWrapper.TanStackSvelte,
            "swr" => TypeScriptOptionIds.QueryWrapper.Swr,
            var unknown => AddError(errors, $"Unknown queryWrapper: '{unknown}'")
        };
    }

    /// <summary>
    /// Normalizes the <c>queryTransport</c>/<c>hookTransport</c> value. Only client-capable transports
    /// (ky/axios/fetch) can back a query hook; anything else (including server-only or framework transports) is
    /// rejected as an error.
    /// </summary>
    /// <param name="value">The raw option value.</param>
    /// <param name="errors">The accumulating error list.</param>
    /// <returns>The canonical transport id, or <see langword="null"/> when empty/invalid.</returns>
    private static string? NormalizeQueryTransport(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Trim().ToLowerInvariant() switch
        {
            "fetch" => TypeScriptOptionIds.Transport.Fetch,
            "axios" => TypeScriptOptionIds.Transport.Axios,
            "ky" => TypeScriptOptionIds.Transport.Ky,
            var unknown => AddError(errors, $"Unknown queryTransport: '{unknown}'. Must be one of: fetch, axios, ky.")
        };
    }

    private static string? NormalizeMockLibrary(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Trim().ToLowerInvariant() switch
        {
            "msw" => TypeScriptOptionIds.MockLibrary.Msw,
            var unknown => AddError(errors, $"Unknown mock library: '{unknown}'")
        };
    }

    /// <summary>
    /// Normalises the result-type suffix. The four presets (case-insensitive) map to
    /// canonical PascalCase; any other non-empty value is treated as a custom suffix with
    /// its first character capitalised. Empty/whitespace falls back to the default.
    /// </summary>
    private static string NormalizeResultSuffix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return TypeScriptOptionIds.ResultSuffix.Default;

        var trimmed = value.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "result"    => TypeScriptOptionIds.ResultSuffix.Result,
            "results"   => TypeScriptOptionIds.ResultSuffix.Results,
            "response"  => TypeScriptOptionIds.ResultSuffix.Response,
            "responses" => TypeScriptOptionIds.ResultSuffix.Responses,
            _ => char.ToUpperInvariant(trimmed[0]) + trimmed[1..],
        };
    }

    /// <summary>
    /// Parses the nested <c>tanstack</c> config object onto <see cref="TypeScriptTanStackOptions"/>.
    /// </summary>
    /// <remarks>
    /// The result-unwrap function is honoured only by the React wrapper (<c>tanstack-react</c>); the Vue, Solid,
    /// Svelte and Angular wrappers do not implement it. Configuring it for another (or no) wrapper is reported as an
    /// error instead of being silently ignored, because the hooks would then keep resolving HTTP failures as data.
    /// </remarks>
    /// <param name="tanstack">The raw <c>tanstack</c> object.</param>
    /// <param name="queryWrapper">The already-normalised <see cref="TypeScriptGenerationOptions.QueryWrapper"/>.</param>
    /// <param name="errors">The accumulating error list.</param>
    /// <returns>
    /// The parsed options, or <see langword="null"/> when neither <c>resultUnwrapPath</c> nor
    /// <c>resultUnwrapName</c> is set.
    /// </returns>
    private static TypeScriptTanStackOptions? ParseTanStackOptions(JsonElement tanstack, string? queryWrapper, List<string> errors)
    {
        var tanStackOpts = new TypeScriptTanStackOptions
        {
            ResultUnwrapPath = GetStringProperty(tanstack, "resultUnwrapPath"),
            ResultUnwrapName = GetStringProperty(tanstack, "resultUnwrapName"),
        };

        var hasPath = !string.IsNullOrWhiteSpace(tanStackOpts.ResultUnwrapPath);
        var hasName = !string.IsNullOrWhiteSpace(tanStackOpts.ResultUnwrapName);
        if (!hasPath && !hasName)
            return null;

        if (hasPath ^ hasName)
            errors.Add("Option 'tanstack' requires both 'resultUnwrapPath' and 'resultUnwrapName' to unwrap hook results");
        if (queryWrapper != TypeScriptOptionIds.QueryWrapper.TanStackReact)
            errors.Add($"Option 'tanstack.resultUnwrapPath' is supported only with queryWrapper '{TypeScriptOptionIds.QueryWrapper.TanStackReact}'");

        return tanStackOpts;
    }

    private static string? AddError(List<string> errors, string message)
    {
        errors.Add(message);
        return null;
    }

    private static string? GetStringProperty(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
