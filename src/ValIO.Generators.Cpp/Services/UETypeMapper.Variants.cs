using System.Collections.Concurrent;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;

namespace ValIO.Generators.Cpp.Services;

/// <summary>Retains the nominal discriminator contract alongside the projected alternative schemas.</summary>
/// <remarks>This node exists only in Unreal builders. The shared document keeps its original references.</remarks>
/// <param name="model">The declaration with original branch identities and discriminator mappings.</param>
/// <param name="alternatives">The matching rule and resolved alternatives in declaration order.</param>
internal sealed class UEVariantType(IrModel model, IrType alternatives) : IrType
{
    /// <summary>Gets the definition used to select and validate discriminated branches.</summary>
    /// <value>The original named declaration, including any shared properties.</value>
    public IrModel Model { get; } = model;

    /// <summary>Gets the branches used to validate raw JSON, preserving exclusive match counts.</summary>
    /// <value>The resolved union or intersection, with exclusive branch multiplicity retained.</value>
    public IrType Alternatives { get; } = alternatives;

    /// <inheritdoc />
    public override IrType WithConstraints(IrPropertyConstraints? constraints) =>
        new UEVariantType(Model, Alternatives) { Constraints = constraints };

    /// <inheritdoc />
    protected override bool EqualsType(IrType other) => ReferenceEquals(Model, ((UEVariantType)other).Model);

    /// <inheritdoc />
    protected override int GetTypeHashCode() => StringComparer.Ordinal.GetHashCode(Model.Name);
}

/// <summary>Projects named non-object schemas onto the concrete types accepted by Unreal reflection.</summary>
public sealed partial class UETypeMapper
{
    /// <summary>Stores resolved aliases by generated identity. The constructor completes the index before use.</summary>
    private readonly Dictionary<string, IrType> _valueSchemas = new(StringComparer.Ordinal);

    /// <summary>Keeps a use-site default's merged rule identity stable across header and validator projection.</summary>
    private readonly ConcurrentDictionary<IrModelReference, IrPropertyConstraints> _overrides =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>Keeps each original field's identity when inheritance plans return new property lists.</summary>
    private readonly ConcurrentDictionary<IrProperty, IrProperty> _projectedProperties =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>Shares the exact argument instances indexed by the module's rule registry with endpoint builders.</summary>
    private readonly ConcurrentDictionary<IrOperation, IrOperation> _projectedOperations =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>Distinguishes named values from models that can own a reflected struct.</summary>
    /// <param name="model">The declaration to classify.</param>
    /// <returns>Whether its header must expose a native alias instead of a reflected object.</returns>
    internal bool IsValueDeclaration(IrModel model)
    {
        if (model.Composition?.Kind != IrCompositionKind.AllOf)
            return model.ScalarType is not null || model.Composition is not null;

        // A native struct can flatten disjoint object bases. Project overlapping predicates
        // onto a single JSON value instead of allowing the last base to replace an earlier rule.
        var pending = new Stack<IrModel>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var fields = new Dictionary<string, IrProperty>(StringComparer.Ordinal);
        pending.Push(model);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current.Name))
                continue;
            foreach (var field in current.Properties)
            {
                if (!fields.TryAdd(field.OriginalName, field))
                {
                    var previous = fields[field.OriginalName];
                    if (field.IsRequired != previous.IsRequired || field.Constraints != previous.Constraints ||
                        !IrTypeComparer.AreSemanticallyEqual(field.Type, previous.Type, ignorePresence: false))
                        return true;
                }
            }
            if (current.Composition is not { Kind: IrCompositionKind.AllOf } composition)
                continue;
            foreach (var member in composition.Types)
            {
                if (member is not IrModelReference reference || IsEnumReference(reference.ModelName))
                    return true;
                if (!DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var parent))
                    continue;
                if (parent.ScalarType is not null)
                    return true;
                if (parent.Composition is { Kind: IrCompositionKind.OneOf or IrCompositionKind.AnyOf } variants)
                {
                    if (!variants.Types.OfType<IrModelReference>().Any(branch => branch.ModelName == current.Name))
                        return true;
                    continue;
                }
                pending.Push(parent);
            }
        }
        return false;
    }

    /// <summary>Resolves each named value once, terminating at ordinary object and enum references.</summary>
    /// <param name="model">A named scalar or alternative declaration.</param>
    /// <param name="active">The expansion stack of aliases on this path.</param>
    /// <returns>The concrete schema used for the native field.</returns>
    /// <exception cref="NotSupportedException">Aliases refer back to themselves without an intervening object.</exception>
    private IrType ResolveDeclaration(IrModel model, HashSet<string> active)
    {
        if (_valueSchemas.TryGetValue(model.Name, out var existing))
            return existing;
        if (!active.Add(model.Name))
            throw new NotSupportedException($"Unreal cannot expand the recursive value alias '{model.OriginalName}'.");

        IrType value;
        if (model.Composition is { } composition)
        {
            var branches = composition.Types.Select(type => ResolveType(type, active, json: true)).ToArray();
            value = new UEVariantType(model, composition.Kind == IrCompositionKind.AllOf
                ? new IrIntersectionType { Types = branches }
                : new IrUnionType
                {
                    Kind = composition.Kind == IrCompositionKind.OneOf ? IrUnionKind.OneOf : IrUnionKind.AnyOf,
                    Types = branches
                });
        }
        else
            value = ResolveType(model.ScalarType!, active);
        // The declaration retains defaults alongside the local constraints omitted by branch translation.
        if (model.Constraints is not null)
            value = value.WithConstraints(model.Constraints);
        active.Remove(model.Name);
        _valueSchemas.Add(model.Name, value);
        return value;
    }

    /// <summary>Resolves model values and aliases before deciding presence, reflection includes and JSON checks.</summary>
    /// <param name="type">The source schema at any nesting depth.</param>
    /// <returns>The JSON representation without changing the original IR document.</returns>
    internal IrType ResolveType(IrType type) => ResolveType(type, null, json: true);

    /// <summary>Chooses the first advertised representation, including documents with media declarations only.</summary>
    /// <param name="response">The original or projected status declaration.</param>
    /// <returns>The primary media name or null for a response without a declared representation.</returns>
    internal static string? PrimaryMediaType(IrResponse response) =>
        response.ContentTypes.Count > 0 ? response.ContentTypes[0] :
        response.MediaTypes.Count > 0 ? response.MediaTypes[0].Name : null;

    /// <summary>Recognizes JSON body representations before choosing between text and raw byte storage.</summary>
    /// <param name="contentType">The declared media type, including any optional parameters.</param>
    /// <returns>True for JSON, structured JSON suffixes and the historical unspecified representation.</returns>
    internal static bool IsJsonMedia(string? contentType)
    {
        var media = contentType?.Split(';', 2)[0].Trim();
        return string.IsNullOrEmpty(media) || media.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("text/json", StringComparison.OrdinalIgnoreCase) || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Recognizes non-JSON text representations supported by FValIOResponse::IsTextBody.</summary>
    /// <param name="contentType">The declared media type, including any parameters.</param>
    /// <returns>True when the selected representation uses the native text reader.</returns>
    internal static bool IsTextMedia(string contentType)
    {
        var media = contentType.Split(';', 2)[0].Trim();
        return !IsJsonMedia(media) && (media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
            media.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/javascript", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Recognizes the Base64 wire formats accepted by the IR reader without renaming the original annotation.</summary>
    /// <param name="type">The projected value, including any presence wrappers.</param>
    /// <returns>True when the reflected string must pass canonical Base64 validation.</returns>
    internal static bool IsByteString(IrType type) => ValueType(type) is IrPrimitiveType
        { PrimitiveKind: IrPrimitiveKind.String, Format: "byte" or "byte-array" or "byte[]" };

    /// <summary>Projects references through wrappers and containers while retaining local constraints.</summary>
    /// <param name="type">The current schema node.</param>
    /// <param name="active">The active alias expansion path, or null once the index has been populated.</param>
    /// <param name="allowNativeEnums">Whether the caller writes an explicit enum-to-text mapping for HTTP parameters.</param>
    /// <param name="json">Whether byte strings must retain their Base64 representation in the reflected value.</param>
    /// <returns>The equivalent schema for Unreal reflection.</returns>
    /// <exception cref="NotSupportedException">Alias expansion encounters a cycle during initialization.</exception>
    private IrType ResolveType(IrType type, HashSet<string>? active, bool allowNativeEnums = false, bool json = false)
    {
        // The plugin reflects TArray<uint8> as a JSON array. A byte string must remain a string
        // through reflection, including when it occupies a collection slot or a variant branch.
        if (json && type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.ByteArray } bytes)
            return new IrPrimitiveType(bytes) { PrimitiveKind = IrPrimitiveKind.String, Format = bytes.Format ?? "byte" };
        if (type is IrModelReference reference)
        {
            if (_wireEnums.TryGetValue(reference.ModelName, out var enumeration))
                return allowNativeEnums && enumeration.Native ? type : enumeration.WithConstraints(type.Constraints);
            if (!_valueSchemas.TryGetValue(reference.ModelName, out var value))
            {
                if (active is null || !DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var declaration)
                    || !IsValueDeclaration(declaration))
                    return type;
                value = ResolveDeclaration(declaration, active);
            }
            // The same alias can serve a JSON DTO and a raw download in one module.
            if (json)
                value = ResolveType(value, active, json: true);
            if (reference.Constraints is null || value.Constraints == reference.Constraints)
                return value;
            var constrained = value.WithConstraints(reference.Constraints);
            if (value.Constraints is null)
                return constrained;
            // A use-site default changes initialization without adding a second validation predicate.
            var inherited = new IrPropertyConstraints(value.Constraints)
            {
                DefaultValue = reference.Constraints.DefaultValue,
                IsExplicitNullDefault = reference.Constraints.IsExplicitNullDefault
            };
            if (inherited == reference.Constraints ||
                reference.Constraints == new IrPropertyConstraints
                {
                    DefaultValue = reference.Constraints.DefaultValue,
                    IsExplicitNullDefault = reference.Constraints.IsExplicitNullDefault
                })
                return reference.Constraints.HasDefault
                    ? value.WithConstraints(_overrides.GetOrAdd(reference, inherited)) : value;
            return new IrIntersectionType { Types = [value, constrained], Constraints = reference.Constraints };
        }
        return type switch
        {
            IrNullableType n => new IrNullableType(n) { InnerType = ResolveType(n.InnerType, active, allowNativeEnums, json) },
            IrOptionalType o => new IrOptionalType(o) { InnerType = ResolveType(o.InnerType, active, allowNativeEnums, json) },
            IrArrayType a => new IrArrayType(a) { ElementType = ResolveType(a.ElementType, active, allowNativeEnums, json) },
            IrDictionaryType d => new IrDictionaryType(d)
            {
                KeyType = ResolveType(d.KeyType, active, json: json),
                ValueType = ResolveType(d.ValueType, active, json: json)
            },
            IrUnionType u => new IrUnionType(u) { Types = u.Types.Select(t => ResolveType(t, active, json: json)).ToArray() },
            IrIntersectionType i => new IrIntersectionType(i) { Types = i.Types.Select(t => ResolveType(t, active, json: json)).ToArray() },
            _ => type
        };
    }

    /// <summary>Projects model members after inheritance resolution, preserving their original wire names.</summary>
    /// <param name="properties">The model fields in declaration order.</param>
    /// <returns>Fields with the same concrete types used by generated validation and serialization.</returns>
    internal IReadOnlyList<IrProperty> ResolveProperties(IReadOnlyList<IrProperty> properties) =>
        properties.Select(property => _projectedProperties.GetOrAdd(property, ProjectProperty)).ToArray();

    /// <summary>Resolves each original property independently, including inherited alias constraints.</summary>
    /// <param name="property">The member from the source document.</param>
    /// <returns>The field whose type and constraints are used by headers, validation and rule declarations.</returns>
    private IrProperty ProjectProperty(IrProperty property)
    {
        var type = ResolveType(property.Type);
        return new IrProperty(property) { Type = type, Constraints = property.Constraints ?? type.Constraints ?? ValueType(type).Constraints };
    }

    /// <summary>Resolves named scalar inputs before constructing URL, header and validation expressions.</summary>
    /// <param name="parameter">The declared HTTP parameter.</param>
    /// <returns>The parameter with its projected value schema and applicable constraints.</returns>
    private IrParameter ResolveParameter(IrParameter parameter)
    {
        var type = ResolveType(parameter.Type, null, allowNativeEnums: true);
        return new IrParameter(parameter) { Type = type, Constraints = parameter.Constraints ?? type.Constraints ?? ValueType(type).Constraints };
    }

    /// <summary>Projects every operation representation consistently for the independent UE generation steps.</summary>
    /// <param name="operation">The unmodified operation from the document.</param>
    /// <returns>The operation used to emit its parameter header, result header and endpoint code.</returns>
    internal IrOperation ResolveOperation(IrOperation operation) =>
        _projectedOperations.GetOrAdd(operation, ProjectOperation);

    /// <summary>Projects request and response schemas once for the owning operation.</summary>
    /// <param name="operation">The operation registered in the current document.</param>
    /// <returns>An Unreal view retaining all original wire keys and source metadata.</returns>
    /// <exception cref="NotSupportedException">The operation declares an invalid or duplicate response selector.</exception>
    private IrOperation ProjectOperation(IrOperation operation)
    {
        UEResponseStatus.Validate(operation.Responses);
        return new IrOperation(operation)
        {
            PathParameters = operation.PathParameters.Select(ResolveParameter).ToArray(),
            QueryParameters = operation.QueryParameters.Select(ResolveParameter).ToArray(),
            HeaderParameters = operation.HeaderParameters.Select(ResolveParameter).ToArray(),
            RequestBody = operation.RequestBody is { } body
                ? new IrRequestBody(body) { Type = ResolveType(body.Type, null, json: IsJsonMedia(body.ContentType)) } : null,
            Responses = operation.Responses.Select(response => ProjectResponse(operation, response)).ToArray()
        };
    }

    /// <summary>Projects only reachable payloads for reflected fields, validation rules and shared decoders.</summary>
    /// <param name="operation">The operation whose HTTP method governs the response.</param>
    /// <param name="response">The original representation schemas and response metadata.</param>
    /// <returns>A response retaining the selector and headers even when HTTP forbids a body.</returns>
    private IrResponse ProjectResponse(IrOperation operation, IrResponse response)
    {
        if (!UEResponseStatus.CanHaveBody(operation, response))
            return new IrResponse(response) { Type = null, ContentTypes = [], MediaTypes = [] };

        return new IrResponse(response)
        {
            Type = response.Type is null ? null : ResolveType(response.Type, null,
                json: IsJsonMedia(PrimaryMediaType(response))),
            MediaTypes = response.MediaTypes.Select(media => media.Type is null
                ? media : new IrResponseMediaType(media) { Type = ResolveType(media.Type, null, json: IsJsonMedia(media.Name)) }).ToArray()
        };
    }
}
