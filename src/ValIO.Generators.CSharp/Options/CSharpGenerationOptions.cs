using Microsoft.CodeAnalysis.CSharp;
using System.Text.RegularExpressions;
using ValIO.Core.Ast.Enums;
using ValIO.Generators.CSharp.Models;

namespace ValIO.Generators.CSharp.Options;

/// <summary>Contains the single set of options consumed by both plugin steps and C# AST builders.</summary>
public sealed class CSharpGenerationOptions
{
    /// <summary>Gets or sets the generated root namespace, falling back to shared configuration when null.</summary>
    /// <value>The optional C# namespace.</value>
    public string? Namespace { get; set; }

    /// <summary>Gets or sets whether generated reference types use nullable annotations.</summary>
    /// <value>True for the supported nullable-aware generation mode.</value>
    public bool NullableReferenceTypes { get; set; } = true;

    /// <summary>Maps OpenAPI date-time values to a type that preserves the source UTC offset.</summary>
    /// <value>True to generate DateTimeOffset for date-time values.</value>
    public bool UseDateTimeOffset { get; set; }

    /// <summary>Names optional HTTP headers supplied by the application's transport.</summary>
    /// <value>Case-insensitive wire names of headers omitted from generated operation parameters.</value>
    public IReadOnlyCollection<string> TransportManagedHeaders { get; set; } = [];

    /// <summary>Reuses contract types from assemblies already referenced by the generated client.</summary>
    /// <value>Generated schema identifiers mapped to fully qualified CLR type names.</value>
    public IReadOnlyDictionary<string, string> ExternalTypes { get; set; } = new Dictionary<string, string>();

    /// <summary>Enables typed ASP.NET Core hub bases for declared SignalR contracts.</summary>
    /// <value>False when only models or clients are required.</value>
    public bool GenerateSignalRHubs { get; set; }

    /// <summary>Enables safe lifecycle, invocation and subscription observations on generated SignalR clients.</summary>
    /// <value>True when explicitly enabled or implied by <see cref="SignalROpenTelemetry"/>. Defaults to false.</value>
    public bool SignalRDiagnostics
    {
        get => field || SignalROpenTelemetry;
        set;
    }

    /// <summary>Enables SignalR diagnostics with ActivitySource and Meter instruments owned by the generated SDK.</summary>
    /// <value>False by default. Applications configure their own listeners and exporters.</value>
    public bool SignalROpenTelemetry { get; set; }

    /// <summary>Gets or sets whether generated properties use setters or init accessors.</summary>
    /// <value>The emitted property accessor kind.</value>
    public PropertyAccessorType PropertyAccessor { get; set; } = PropertyAccessorType.Set;

    /// <summary>Gets or sets whether schema-required properties use the C# required modifier.</summary>
    /// <value>Whether to enforce required initialization at compile time.</value>
    public bool UseRequired { get; set; }

    /// <summary>Gets or sets whether terminal model classes are sealed.</summary>
    /// <value>Whether to prevent inheritance from models with no generated descendants.</value>
    public bool UseSealed { get; set; }

    /// <summary>Gets or sets whether string enum JSON is restricted to the declared OpenAPI wire strings.</summary>
    /// <value>True to require ordinal matching and reject undeclared values.</value>
    public bool StrictStringEnums { get; set; }

    /// <summary>Gets or sets whether C# enum member identifiers follow PascalCase.</summary>
    /// <value>True to format member declarations and references while retaining their wire values.</value>
    public bool PascalCaseEnumMembers { get; set; }

    /// <summary>Gets or sets whether string enum members expose their wire literals to XmlSerializer.</summary>
    /// <value>True to generate an XmlEnum attribute on each string enum member.</value>
    public bool GenerateXmlEnumAttributes { get; set; }

    /// <summary>Gets or sets whether string enums opt in to the DataContractSerializer contract.</summary>
    /// <value>True to mark the enum type with DataContract so its existing EnumMember values are used.</value>
    public bool GenerateDataContractAttributes { get; set; }

    /// <summary>Gets or sets the requested model declaration kind.</summary>
    /// <value>The model kind; unsupported kinds are rejected before generation.</value>
    public ModelType ModelType { get; set; } = ModelType.Class;

    /// <summary>Gets or sets whether classes include typed equality and hashing methods.</summary>
    /// <value>Whether to emit equality members.</value>
    public bool GenerateEqualityMembers { get; set; } = true;

    /// <summary>Gets or sets whether schema constraints are exposed as nested constants.</summary>
    /// <value>Whether to emit validation constants.</value>
    public bool GenerateValidationConstants { get; set; }

    /// <summary>Gets or sets whether schema constraints emit data annotation attributes.</summary>
    /// <value>Whether to emit validation attributes.</value>
    public bool GenerateValidationAttributes { get; set; }

    /// <summary>Enables structured validation of HTTP arguments and typed JSON responses.</summary>
    /// <value>False by default to preserve the existing client guards and exceptions.</value>
    public bool DetailedValidation { get; set; }

    /// <summary>Enables per-call HTTP diagnostics without exposing payloads or resolved URLs to the observer.</summary>
    /// <value>False by default to keep the original client surface and exception behavior.</value>
    public bool TransportDiagnostics { get; set; }

    /// <summary>Gets or sets the generated query-parameter calling convention.</summary>
    /// <value>The calling convention; unsupported styles are rejected before generation.</value>
    public QueryParametersStyle QueryParametersStyle { get; set; } = QueryParametersStyle.IndividualParameters;

    /// <summary>Gets or sets whether HTTP clients expose generated interfaces.</summary>
    /// <value>Whether to emit a client interface.</value>
    public bool GenerateInterfaces { get; set; }

    /// <summary>Gets or sets whether an empty body violates a declared typed HTTP success response.</summary>
    /// <value>True by default. False allows an empty typed success except for declared acceptance receipts.</value>
    public bool RequireSuccessResponseBody { get; set; } = true;

    /// <summary>Gets or sets whether clients also expose response metadata methods for each operation.</summary>
    /// <value>True to emit additional WithResponse methods beside the existing body-only methods.</value>
    public bool GenerateResponseMetadata { get; set; }

    /// <summary>Gets or sets the largest JSON response that a metadata method can confirm.</summary>
    /// <value>The response body limit in bytes, excluding HTTP headers.</value>
    public int ResponseMetadataMaxBodyBytes { get; set; } = 64 * 1024;

    /// <summary>Gets or sets the operation map for profiles that expose a subset of response metadata methods.</summary>
    /// <value>Exact operation names and per-operation byte limits, or null to use the profile-wide limit for all operations.</value>
    public IReadOnlyDictionary<string, int>? ResponseMetadataOperations { get; set; }

    /// <summary>Gets or sets whether typed HTTP client registrations are generated.</summary>
    /// <value>Whether to emit a shared IServiceCollection extension; disabled by default.</value>
    public bool GenerateDependencyInjection { get; set; }

    /// <summary>Gets or sets the identifier used to distinguish generated client registrations.</summary>
    /// <value>The suffix in AddName and NameServiceCollectionExtensions when DI generation is enabled.</value>
    public string? DependencyInjectionName { get; set; }

    /// <summary>Gets or sets where generated client interfaces are placed.</summary>
    /// <value>The interface file placement strategy.</value>
    public InterfaceFileStrategy InterfaceFileStrategy { get; set; } = InterfaceFileStrategy.SameFile;

    /// <summary>Gets or sets the access modifier of generated clients.</summary>
    /// <value>The client access modifier.</value>
    public AccessModifier ClientAccessModifier { get; set; } = AccessModifier.Public;

    /// <summary>Gets or sets whether HTTP clients receive OpenTelemetry tracing decorators.</summary>
    /// <value>Whether to emit tracing support.</value>
    public bool GenerateTraces { get; set; }

    /// <summary>Gets or sets whether HTTP clients receive OpenTelemetry metrics decorators.</summary>
    /// <value>Whether to emit metrics support.</value>
    public bool GenerateMetrics { get; set; }

    /// <summary>Gets or sets whether ActivitySource results are treated as nullable.</summary>
    /// <value>Whether generated activities require null guards.</value>
    public bool NullableActivity { get; set; } = true;

    /// <summary>Gets or sets the service name used by generated telemetry instruments.</summary>
    /// <value>The optional service name.</value>
    public string? ServiceName { get; set; }

    /// <summary>Reports requested generation modes that have no complete C# implementation.</summary>
    /// <returns>Actionable configuration errors; an empty list means the options are supported.</returns>
    public IReadOnlyList<string> ValidateSupportedFeatures()
    {
        var errors = new List<string>();
        if (ModelType != ModelType.Class)
            errors.Add("C# currently supports modelType=Class only; Record, Struct, and RecordStruct are not implemented.");
        if (QueryParametersStyle != QueryParametersStyle.IndividualParameters)
            errors.Add("C# currently supports queryParametersStyle=IndividualParameters only.");
        if (!NullableReferenceTypes)
            errors.Add("C# currently requires nullableReferenceTypes=true to preserve schema nullability.");
        if (!NullableActivity)
            errors.Add("C# requires nullableActivity=true because ActivitySource.StartActivity may return null when no listener is active.");
        if (ClientAccessModifier is not (AccessModifier.Public or AccessModifier.Internal))
            errors.Add("C# top-level clients support clientAccessModifier=Public or Internal only.");
        if (GenerateResponseMetadata && ResponseMetadataMaxBodyBytes is <= 0 or int.MaxValue)
            errors.Add("C# responseMetadataMaxBodyBytes must be positive and leave room for one overflow byte.");
        if (GenerateResponseMetadata && ResponseMetadataOperations?.Values.Any(limit => limit is <= 0 or int.MaxValue) == true)
            errors.Add("C# responseMetadataOperations values must be positive byte limits and leave room for one overflow byte.");
        if (ExternalTypes is null || ExternalTypes.Any(binding => string.IsNullOrWhiteSpace(binding.Key) ||
            string.IsNullOrWhiteSpace(binding.Value) || SyntaxFactory.ParseTypeName(binding.Value).ContainsDiagnostics))
            errors.Add("C# externalTypes values must be valid CLR type expressions keyed by schema identifiers.");

        if (GenerateDependencyInjection)
        {
            if (!GenerateInterfaces)
                errors.Add("C# generateDependencyInjection=true requires generateInterfaces=true.");
            if (string.IsNullOrWhiteSpace(DependencyInjectionName) ||
                !Regex.IsMatch(DependencyInjectionName, @"\A[_\p{L}\p{Nl}][_\p{L}\p{Nl}\p{Nd}\p{Pc}\p{Mn}\p{Mc}\p{Cf}]*\z", RegexOptions.CultureInvariant))
                errors.Add("C# generateDependencyInjection=true requires dependencyInjectionName to be a valid unescaped C# identifier.");
        }
        return errors;
    }
}
