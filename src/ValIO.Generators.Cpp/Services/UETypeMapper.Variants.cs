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
            var branches = composition.Types.Select(type => ResolveType(type, active)).ToArray();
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
        active.Remove(model.Name);
        _valueSchemas.Add(model.Name, value);
        return value;
    }

    /// <summary>Resolves aliases before deciding presence, reflection includes and JSON checks.</summary>
    /// <param name="type">The source schema at any nesting depth.</param>
    /// <returns>The Unreal schema without changing the original IR document.</returns>
    internal IrType ResolveType(IrType type) => _valueSchemas.Count == 0 ? type : ResolveType(type, null);

    /// <summary>Projects references through wrappers and containers while retaining local constraints.</summary>
    /// <param name="type">The current schema node.</param>
    /// <param name="active">The active alias expansion path, or null once the index has been populated.</param>
    /// <returns>The equivalent schema for Unreal reflection.</returns>
    /// <exception cref="NotSupportedException">Alias expansion encounters a cycle during initialization.</exception>
    private IrType ResolveType(IrType type, HashSet<string>? active)
    {
        if (type is IrModelReference reference)
        {
            if (!_valueSchemas.TryGetValue(reference.ModelName, out var value))
            {
                if (active is null || !DocumentContext.ModelsByName.TryGetValue(reference.ModelName, out var declaration)
                    || !IsValueDeclaration(declaration))
                    return type;
                value = ResolveDeclaration(declaration, active);
            }
            if (reference.Constraints is null || value.Constraints == reference.Constraints)
                return value;
            var constrained = value.WithConstraints(reference.Constraints);
            return value.Constraints is null ? constrained : new IrIntersectionType { Types = [value, constrained] };
        }
        return type switch
        {
            IrNullableType n => new IrNullableType(n) { InnerType = ResolveType(n.InnerType, active) },
            IrOptionalType o => new IrOptionalType(o) { InnerType = ResolveType(o.InnerType, active) },
            IrArrayType a => new IrArrayType(a) { ElementType = ResolveType(a.ElementType, active) },
            IrDictionaryType d => new IrDictionaryType(d)
            {
                KeyType = ResolveType(d.KeyType, active),
                ValueType = ResolveType(d.ValueType, active)
            },
            IrUnionType u => new IrUnionType(u) { Types = u.Types.Select(t => ResolveType(t, active)).ToArray() },
            IrIntersectionType i => new IrIntersectionType(i) { Types = i.Types.Select(t => ResolveType(t, active)).ToArray() },
            _ => type
        };
    }

    /// <summary>Projects model members after inheritance resolution, preserving their original wire names.</summary>
    /// <param name="properties">The model fields in declaration order.</param>
    /// <returns>Fields with the same concrete types used by generated validation and serialization.</returns>
    internal IReadOnlyList<IrProperty> ResolveProperties(IReadOnlyList<IrProperty> properties) =>
        _valueSchemas.Count == 0 ? properties : properties.Select(property =>
        {
            var type = ResolveType(property.Type);
            return new IrProperty(property) { Type = type, Constraints = property.Constraints ?? type.Constraints };
        }).ToArray();

    /// <summary>Resolves named scalar inputs before constructing URL, header and validation expressions.</summary>
    /// <param name="parameter">The declared HTTP parameter.</param>
    /// <returns>The parameter with its projected value schema and applicable constraints.</returns>
    private IrParameter ResolveParameter(IrParameter parameter)
    {
        var type = ResolveType(parameter.Type);
        return new IrParameter(parameter) { Type = type, Constraints = parameter.Constraints ?? type.Constraints };
    }

    /// <summary>Projects every operation representation consistently for the independent UE generation steps.</summary>
    /// <param name="operation">The unmodified operation from the document.</param>
    /// <returns>The operation used to emit its parameter header, result header and endpoint code.</returns>
    internal IrOperation ResolveOperation(IrOperation operation) => _valueSchemas.Count == 0 ? operation : new IrOperation(operation)
    {
        PathParameters = operation.PathParameters.Select(ResolveParameter).ToArray(),
        QueryParameters = operation.QueryParameters.Select(ResolveParameter).ToArray(),
        HeaderParameters = operation.HeaderParameters.Select(ResolveParameter).ToArray(),
        RequestBody = operation.RequestBody is { } body ? new IrRequestBody(body) { Type = ResolveType(body.Type) } : null,
        Responses = operation.Responses.Select(response => new IrResponse(response)
        {
            Type = response.Type is null ? null : ResolveType(response.Type),
            MediaTypes = response.MediaTypes.Select(media => media.Type is null
                ? media : new IrResponseMediaType(media) { Type = ResolveType(media.Type) }).ToArray()
        }).ToArray()
    };
}
