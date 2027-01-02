namespace ValIO.Generators.TypeScript.Options;

/// <summary>Controls the TypeScript contracts, runtime validators and client adapters.</summary>
public sealed class TypeScriptGenerationOptions
{
    /// <summary>Whether Axios operations expose safe, stage-specific diagnostics and preserve native causes.</summary>
    /// <value>False to retain the native exceptions and request options of existing clients.</value>
    public bool AxiosDiagnostics { get; set; }

    /// <summary>Enables stage-aware diagnostics on every selected HTTP transport.</summary>
    /// <value>False keeps the native transport flow unless the Axios-only option is enabled.</value>
    public bool TransportDiagnostics { get; set; }

    /// <summary>Includes OpenTelemetry instruments for diagnostic events from selected HTTP clients.</summary>
    /// <value>False for hosts that already instrument HTTP through the transport itself.</value>
    public bool TransportOpenTelemetry { get; set; }

    /// <summary>Emits lifecycle, typed errors and event subscriptions for declared SignalR hubs.</summary>
    /// <value>False unless the project explicitly requests the framework-independent API.</value>
    public bool SignalRDiagnostics { get; set; }

    /// <summary>Validates positional arguments, results and notifications at the SignalR boundary.</summary>
    /// <value>False for unchecked clients. True enables diagnostics and selects Zod 4 unless explicitly configured.</value>
    public bool SignalRValidation { get; set; }

    /// <summary>Includes the OpenTelemetry bridge and enables the underlying observation API.</summary>
    /// <value>False keeps the client independent of the OpenTelemetry packages.</value>
    public bool SignalROpenTelemetry { get; set; }

    /// <summary>Lists the state adapters to emit alongside the framework-independent SignalR API.</summary>
    /// <value>Distinct lowercase names of explicitly selected web frameworks.</value>
    public IReadOnlyList<string> SignalRFrameworks { get; set; } = [];

    /// <summary>Determines whether any selected feature needs a per-connection observation store.</summary>
    /// <value>True when a project requests callbacks, telemetry or reactive views.</value>
    internal bool UsesSignalRDiagnostics => SignalRDiagnostics || SignalRValidation || SignalROpenTelemetry || SignalRFrameworks.Count > 0;

    /// <summary>Tests the diagnostic policy for an individual generated HTTP operation.</summary>
    /// <param name="transport">A stable transport identifier from <see cref="TypeScriptOptionIds.Transport"/>.</param>
    /// <returns>True when all clients or this specific Axios profile opt into typed call errors.</returns>
    internal bool UsesTransportDiagnostics(string transport) =>
        TransportDiagnostics || TransportOpenTelemetry || (AxiosDiagnostics && transport == TypeScriptOptionIds.Transport.Axios);

    /// <summary>Whether to normalize request and response validation failures into safe structural diagnostics.</summary>
    /// <value>False by default. Enabling this without choosing a validator selects Zod 4.</value>
    public bool DetailedValidation { get; set; }

    /// <summary>Whether to export explicit OpenAPI defaults, including null, without inserting them into requests.</summary>
    /// <value>False unless default-value constants are requested.</value>
    public bool GenerateDefaultValues { get; set; }

    /// <summary>Whether to expose received HTTP headers on typed Axios, Fetch, and Next.js results.</summary>
    /// <value>False to retain the default result shape.</value>
    public bool IncludeResponseHeaders { get; set; }

    /// <summary>Whether to preserve decimal and 64-bit integer tokens in JSON requests and responses.</summary>
    /// <value>False unless the project selects the lossless JSON codec.</value>
    public bool ExactJsonNumbers { get; set; }

    /// <summary>Whether a malformed JSON or schema-bearing HTTP failure throws a response parse error.</summary>
    /// <value>False to retain an unconfirmed failure result by default. Invalid successful payloads throw by default.</value>
    public bool ThrowOnResponseParseError { get; set; }

    /// <summary>Whether Axios, Fetch, and Next.js options can provide a per-call response parse error hook.</summary>
    /// <value>False to keep transport options unchanged.</value>
    public bool EmitResponseParseErrorHook { get; set; }

    public List<string> Transports { get; set; } = ["fetch"];

    /// <summary>Configures named enum access while keeping the same scalar wire values and validation schema.</summary>
    /// <value>One of the identifiers from <see cref="TypeScriptOptionIds.EnumFormat"/>. Defaults to a literal union.</value>
    public string EnumFormat
    {
        get;
        set => field = TypeScriptOptionIds.EnumFormat.Normalize(value);
    } = TypeScriptOptionIds.EnumFormat.Union;

    /// <summary>Selects optional schemas that adapt OpenAPI date-time values alongside the string-based HTTP contracts.</summary>
    /// <value>One of <c>none</c>, <c>dayjs</c>, <c>date</c>, <c>luxon</c> or <c>temporal</c>. Defaults to <c>none</c>.</value>
    public string DateTimeAdapter { get; set; } = TypeScriptOptionIds.DateTimeAdapter.None;

    /// <summary>Indicates whether the selected adapter generates date-time codecs.</summary>
    /// <value>True when a supported timestamp provider was explicitly selected.</value>
    internal bool UsesDateTimeAdapter => DateTimeAdapter is TypeScriptOptionIds.DateTimeAdapter.Dayjs
        or TypeScriptOptionIds.DateTimeAdapter.Date or TypeScriptOptionIds.DateTimeAdapter.Luxon
        or TypeScriptOptionIds.DateTimeAdapter.Temporal;

    /// <summary>Chooses a provider for calendar dates and local times independently of absolute instants.</summary>
    /// <value>Either <c>none</c> (default) or <c>temporal</c>.</value>
    public string CalendarAdapter { get; set; } = TypeScriptOptionIds.CalendarAdapter.None;

    /// <summary>Indicates whether calendar fields should gain typed counterparts.</summary>
    /// <value>True for the Temporal calendar provider.</value>
    internal bool UsesCalendarAdapter => CalendarAdapter == TypeScriptOptionIds.CalendarAdapter.Temporal;

    /// <summary>Chooses the projection for a string that carries an ISO 8601 duration.</summary>
    /// <value>Either <c>none</c> (default) or <c>temporal</c>.</value>
    public string DurationAdapter { get; set; } = TypeScriptOptionIds.DurationAdapter.None;

    /// <summary>Indicates whether duration fields should gain a bidirectional codec.</summary>
    /// <value>True for a configured Temporal duration provider.</value>
    internal bool UsesDurationAdapter => DurationAdapter == TypeScriptOptionIds.DurationAdapter.Temporal;

    /// <summary>Indicates whether the SDK needs bidirectional schema projections.</summary>
    /// <value>True for any selected provider, including calendar-only or duration-only SDKs.</value>
    internal bool UsesTimeProjection => UsesCalendarAdapter || UsesDateTimeAdapter || UsesDurationAdapter;

    /// <summary>Chooses the runtime schema library for models and operations.</summary>
    /// <value>The configured library, or Zod 4 when detailed validation or a date-time adapter is selected without a library.</value>
    public string? ValidationLibrary
    {
        get => field ?? (DetailedValidation || UsesTimeProjection || SignalRValidation ? TypeScriptOptionIds.Validation.Zod4 : null);
        set;
    }
    public string? QueryWrapper { get; set; }

    /// <summary>Gets or sets exact operation IDs whose POST hooks are explicitly read-only queries.</summary>
    /// <value>An ordinal list; no operation names or HTTP verbs are inferred as read-only.</value>
    public List<string> ReadOnlyOperations { get; set; } = [];

    /// <summary>Gets or sets explicit opaque cursor pagination contracts for generated React query hooks.</summary>
    /// <value>Operation IDs mapped to validated query and successful-response field paths.</value>
    public Dictionary<string, TypeScriptCursorPaginationOptions> CursorPagination { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets fixed safe error messages for explicitly identified generated query operations.</summary>
    /// <value>Exact operation IDs mapped to nonempty literals of at most 512 UTF-8 bytes.</value>
    public Dictionary<string, string> QueryErrorMessages { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Which client transport the generated query hooks (TanStack Query / SWR) wrap — one of
    /// <c>ky</c>/<c>axios</c>/<c>fetch</c>. When <see langword="null"/> the transport is resolved from
    /// <see cref="Transports"/> (the first client-capable transport, else <c>fetch</c>). Normalised by
    /// <see cref="TypeScriptOptionsDescriptor"/> from the <c>queryTransport</c> config key. If the chosen
    /// transport is not already in <see cref="Transports"/> it is added automatically so its client module is
    /// emitted (see <c>TypeScriptTransportResolutionStep</c>).
    /// </summary>
    /// <value>The selected client name, or null to use the first compatible configured transport.</value>
    /// <seealso cref="ValIO.Generators.TypeScript.Steps.TypeScriptClientTransport.ResolveHookClientSuffix"/>
    public string? QueryTransport { get; set; }

    /// <summary>
    /// Mock library to emit alongside the client. Currently supports <c>msw</c> —
    /// generates a single <c>mocks/handlers.ts</c> file containing an
    /// <c>http.{verb}(...)</c> handler per IR operation. Normalised by
    /// <see cref="TypeScriptOptionsDescriptor"/> from the <c>mocks</c> /
    /// <c>mockLibrary</c> config key.
    /// </summary>
    public string? MockLibrary { get; set; }

    /// <summary>
    /// Suffix for the per-operation discriminated-union result type name
    /// (<c>{Operation}{ResultTypeSuffix}</c>, e.g. <c>GetUserByIdResults</c>). Only the
    /// union alias is affected — the per-status variant interfaces keep their fixed
    /// <c>Result</c> base (<c>...Result200</c>, <c>...ResultOther</c>). Defaults to
    /// <see cref="TypeScriptOptionIds.ResultSuffix.Default"/> (<c>Results</c>). Normalised by
    /// <see cref="TypeScriptOptionsDescriptor"/> from the <c>resultTypeSuffix</c> /
    /// <c>resultSuffix</c> config key.
    /// </summary>
    public string ResultTypeSuffix { get; set; } = TypeScriptOptionIds.ResultSuffix.Default;

    /// <summary>
    /// Optional prefix for the per-operation result-union type name
    /// (<c>{ResultTypePrefix}{Operation}{ResultTypeSuffix}</c>). Empty by default. Normalised from the
    /// <c>resultTypePrefix</c> / <c>resultPrefix</c> config key, or the cross-language
    /// <c>namingConvention.resultTypePrefix</c>.
    /// </summary>
    public string ResultTypePrefix { get; set; } = string.Empty;

    /// <summary>
    /// Optional custom axios instance to use instead of the global <c>axios</c> import.
    /// Parsed by <see cref="TypeScriptOptionsDescriptor"/> from the nested <c>axios</c> config
    /// object. When both path and name are set, generated axios clients import the instance and
    /// assign it to the local <c>axiosInstance</c> variable.
    /// </summary>
    public TypeScriptAxiosOptions? Axios { get; set; }

    /// <summary>
    /// Options for the <c>nextjs</c> transport (Next.js App Router fetch client). Parsed by
    /// <see cref="TypeScriptOptionsDescriptor"/> from the nested <c>nextjs</c> config object. When the
    /// <c>nextjs</c> transport is not selected this is <see langword="null"/> and ignored.
    /// </summary>
    public TypeScriptNextJsOptions? NextJs { get; set; }

    /// <summary>
    /// Options for the TanStack Query (React) hook wrapper. Parsed by <see cref="TypeScriptOptionsDescriptor"/>
    /// from the nested <c>tanstack</c> config object. <see langword="null"/> when the object is absent — the hooks
    /// are then generated exactly as before the object existed.
    /// </summary>
    /// <seealso cref="TypeScriptTanStackOptions"/>
    public TypeScriptTanStackOptions? TanStack { get; set; }

    /// <summary>
    /// How <c>Guid</c>/<c>Uuid</c> fields are validated in generated schemas:
    /// <c>guid</c> (default — built-in uuid validator), <c>string</c> (no refinement), or
    /// <c>regex</c> (shared format-regex constant). Normalised by
    /// <see cref="TypeScriptOptionsDescriptor"/> from the <c>uuidFormat</c> config key.
    /// </summary>
    public string UuidFormat { get; set; } = TypeScriptOptionIds.UuidFormat.Default;
}

/// <summary>
/// Axios-transport options. Mirrors the <c>options.axios</c> config object.
/// </summary>
public sealed class TypeScriptAxiosOptions
{
    /// <summary>
    /// Module specifier (or file path) exporting the custom axios instance,
    /// e.g. <c>@shared/api/api-mutator</c>. A trailing <c>.ts</c>/<c>.tsx</c> extension is
    /// stripped when the import is emitted.
    /// </summary>
    public string? CustomInstancePath { get; set; }

    /// <summary>
    /// Name of the exported axios instance, e.g. <c>apiMutator</c>. Imported as a named export.
    /// </summary>
    public string? CustomInstanceName { get; set; }
}

/// <summary>
/// Options for the Next.js (App Router) fetch transport. Mirrors the <c>options.nextjs</c> config object.
/// </summary>
public sealed class TypeScriptNextJsOptions
{
    /// <summary>
    /// Default <c>next.revalidate</c> (seconds) applied to cacheable (GET) requests. When
    /// <see langword="null"/> no default is emitted and Next.js uses its own default caching. Callers can
    /// still override per call via <c>options.next.revalidate</c>.
    /// </summary>
    public int? DefaultRevalidate { get; set; }

    /// <summary>
    /// Whether to emit a per-operation <c>revalidate&lt;Op&gt;()</c> helper (calling
    /// <c>revalidateTag(tag, "max")</c> from <c>next/cache</c>) for cacheable GET operations. Defaults to
    /// <see langword="true"/>.
    /// </summary>
    public bool GenerateRevalidateHelpers { get; set; } = true;
}

/// <summary>
/// Options for the TanStack Query (React) hook wrapper. Mirrors the <c>options.tanstack</c> config object.
/// </summary>
/// <remarks>
/// The generated clients never throw on a non-2xx response: they resolve to the discriminated
/// <c>{Operation}Results</c> union (<c>{ status, body, isSuccessful, isFailed }</c>). By default the hooks pass that
/// union through, so TanStack Query sees an HTTP 4xx/5xx as successful data. A result-unwrap function lets the hooks
/// resolve to the success body instead and reject on failures, so <c>isError</c>, <c>retry</c> and <c>onError</c>
/// see real request errors.
/// </remarks>
public sealed class TypeScriptTanStackOptions
{
    /// <summary>
    /// Module specifier (or file path) exporting the result-unwrap function, e.g. <c>@shared/api/valio.ts</c>.
    /// A trailing <c>.ts</c>/<c>.tsx</c> extension is stripped when the import is emitted.
    /// </summary>
    /// <remarks>Must be set together with <see cref="ResultUnwrapName"/>.</remarks>
    public string? ResultUnwrapPath { get; set; }

    /// <summary>
    /// Name of the exported result-unwrap function, imported as a named export. The function receives the
    /// operation's result union and must return the body of a successful (2xx) variant or throw for a failure, e.g.
    /// <c>&lt;TResult extends { isSuccessful: boolean; body: unknown }&gt;(result: TResult) =&gt;
    /// Extract&lt;TResult, { isSuccessful: true }&gt;["body"]</c>.
    /// </summary>
    /// <remarks>Must be set together with <see cref="ResultUnwrapPath"/>.</remarks>
    public string? ResultUnwrapName { get; set; }
}
