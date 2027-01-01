namespace ValIO.Generators.TypeScript.Options;

/// <summary>Controls the TypeScript contracts, runtime validators and client adapters.</summary>
public sealed class TypeScriptGenerationOptions
{
    /// <summary>Whether Axios operations expose safe, stage-specific diagnostics and preserve native causes.</summary>
    /// <value>False to retain the native exceptions and request options of existing clients.</value>
    public bool AxiosDiagnostics { get; set; }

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
    public string EnumFormat { get; set; } = "union";

    /// <summary>Selects optional schemas that adapt OpenAPI date-time values alongside the string-based HTTP contracts.</summary>
    /// <value>One of <c>none</c>, <c>dayjs</c> or <c>date</c>. Defaults to <c>none</c>.</value>
    public string DateTimeAdapter { get; set; } = TypeScriptOptionIds.DateTimeAdapter.None;

    /// <summary>Indicates whether the selected adapter generates date-time codecs.</summary>
    /// <value>True when the adapter is set to Day.js or JavaScript Date.</value>
    internal bool UsesDateTimeAdapter => DateTimeAdapter is TypeScriptOptionIds.DateTimeAdapter.Dayjs or TypeScriptOptionIds.DateTimeAdapter.Date;

    /// <summary>Chooses the runtime schema library for models and operations.</summary>
    /// <value>The configured library, or Zod 4 when detailed validation or a date-time adapter is selected without a library.</value>
    public string? ValidationLibrary
    {
        get => field ?? (DetailedValidation || UsesDateTimeAdapter ? TypeScriptOptionIds.Validation.Zod4 : null);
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
    /// <seealso cref="TypeScriptClientTransport.ResolveHookClientSuffix"/>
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
