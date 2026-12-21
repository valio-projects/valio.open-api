using Microsoft.OpenApi;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Builders;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Plugins;

namespace ValIO.Generators.GDScript;

/// <summary>Allocates script identities for inline compositions shared by models and HTTP operations.</summary>
/// <remarks>All changes are confined to the GDScript request. Other plugins can reuse the original IR.</remarks>
/// <param name="source">The application-owned document and declaration indexes.</param>
/// <param name="naming">The identifier policy shared by all GDScript steps.</param>
internal sealed class GDScriptCompositionPlan(IrDocumentContext source, INamingConverter naming)
{
    /// <summary>Reserves both declaration names and their portable file stems before adding synthetic types.</summary>
    private readonly HashSet<string> _names = source.KnownTypeNames.Concat(source.Document.Models.Select(model => model.OriginalName))
        .Select(naming.ToSnakeCase).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Collects named models for inline alternatives.</summary>
    private readonly List<IrModel> _inline = [];

    /// <summary>Indexes inline literals as enum predicates without exposing an extra public enum file.</summary>
    private readonly List<IrEnum> _literals = [];

    /// <summary>Gets the indexed GDScript-specific declarations for this generation request.</summary>
    /// <param name="context">The request owning the cached declarations.</param>
    /// <param name="naming">The identifier policy shared by all GDScript steps.</param>
    /// <returns>The same dependency-ordered model index for each consumer in this request.</returns>
    /// <exception cref="InvalidOperationException">The document has duplicate names or a direct composition cycle.</exception>
    internal static IrDocumentContext For(GenerationContext context, INamingConverter naming)
    {
        if (!context.StepData.TryGetValue(nameof(GDScriptCompositionPlan), out var cached))
        {
            var input = context.DocumentContext;
            // Named collections keep their existing model contract. The scalar reader does not
            // import scripts for collection elements and would resolve them to its local instance.
            if (input.Document.Models.Any(IsCollectionAlias))
                input = new IrDocumentContext(new IrDocument(input.Document)
                {
                    Models = input.Document.Models.Select(model =>
                        IsCollectionAlias(model) ? new IrModel(model) { ScalarType = null } : model).ToArray()
                });
            cached = context.Configuration.GenerateModels ? new GDScriptCompositionPlan(input, naming).Build() : input;
            context.StepData.Add(nameof(GDScriptCompositionPlan), cached);
        }
        return (IrDocumentContext)cached;
    }

    /// <summary>Identifies named collections independently of their nullability and optionality.</summary>
    /// <param name="model">The shared IR declaration before Godot specialization.</param>
    /// <returns>Whether the value requires the existing model contract instead of scalar decoding.</returns>
    private static bool IsCollectionAlias(IrModel model) => model.ScalarType is { } type &&
        IrTypeQueries.UnwrapNullableOptional(type) is IrArrayType or IrDictionaryType;

    /// <summary>Rebuilds dependencies after naming inline types so acyclic script imports remain statically typed.</summary>
    /// <returns>The private view of the document shared by the client and model steps.</returns>
    /// <exception cref="InvalidOperationException">A composition references itself without descending into a child value.</exception>
    private IrDocumentContext Build()
    {
        var document = source.Document;
        var models = document.Models.Select(RewriteModel).ToList();
        var clients = document.Clients.Select(client => new IrClient(client)
        {
            Operations = client.Operations.Select(RewriteOperation).ToArray()
        }).ToArray();
        models.AddRange(_inline);
        var enums = document.Enums.Concat(_literals).ToArray();
        var graph = new IrTypeDependencyGraphBuilder();
        var index = models.ToDictionary(model => model.Name, StringComparer.Ordinal);
        var checkedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in graph.Build(models, enums).TopologicalOrder)
        {
            if (!index.TryGetValue(name, out var model) || model.Composition is null)
                continue;
            CheckComposition(model, index, checkedNames, new HashSet<string>(StringComparer.Ordinal));
            if (model.Composition.Kind == IrCompositionKind.AllOf)
                index[name] = Flatten(model, index);
        }
        var result = models.Select(model => index[model.Name]).ToArray();
        return new IrDocumentContext(new IrDocument(document)
        {
            Models = result, Clients = clients, Enums = enums, TypeDependencies = graph.Build(result, enums)
        });
    }

    /// <summary>Rejects recursive reads of the same value while allowing recursion through fields and collections.</summary>
    /// <param name="model">The current declaration in the composition chain.</param>
    /// <param name="index">The declarations available to the backend.</param>
    /// <param name="checkedNames">Previously verified declarations.</param>
    /// <param name="path">Names being visited for this JSON value.</param>
    /// <exception cref="InvalidOperationException">An alternative would revisit the same input without consuming a child.</exception>
    private static void CheckComposition(IrModel model, Dictionary<string, IrModel> index, HashSet<string> checkedNames, HashSet<string> path)
    {
        if (model.Composition is null || checkedNames.Contains(model.Name))
            return;
        if (!path.Add(model.Name))
            throw new InvalidOperationException($"GDScript cannot decode a direct composition cycle through '{model.Name}'.");
        foreach (var type in model.Composition.Types)
        {
            if (IrTypeQueries.UnwrapNullableOptional(type) is IrModelReference reference &&
                index.TryGetValue(reference.ModelName, out var next))
                CheckComposition(next, index, checkedNames, path);
        }
        path.Remove(model.Name);
        checkedNames.Add(model.Name);
    }

    /// <summary>Names nested alternatives and retains sibling properties common to every branch.</summary>
    /// <param name="model">A declared model with its metadata before specialization.</param>
    /// <returns>The declaration with references to all nested compositions.</returns>
    private IrModel RewriteModel(IrModel model)
    {
        var schema = model.OriginalSchema;
        var properties = model.Properties.Select(property => new IrProperty(property)
        {
            Type = RewriteType(property.Type, model.OriginalName + naming.ToPascalCase(property.Name),
                schema?.Properties?.TryGetValue(property.OriginalName, out var field) == true ? field : null)
        }).ToArray();
        var composition = model.Composition is null ? null : RewriteComposition(model.Composition, model.OriginalName, schema);
        return new IrModel(model) { Properties = properties, Composition = composition };
    }

    /// <summary>Shares the primary response declaration between the operation and its first media type.</summary>
    /// <param name="operation">The operation containing potentially anonymous request and response types.</param>
    /// <returns>The operation referencing the same scripts as generated model fields.</returns>
    private IrOperation RewriteOperation(IrOperation operation)
    {
        var stem = operation.OriginalMethodName;
        return new IrOperation(operation)
        {
            PathParameters = operation.PathParameters.Select(parameter => RewriteParameter(parameter, stem)).ToArray(),
            QueryParameters = operation.QueryParameters.Select(parameter => RewriteParameter(parameter, stem)).ToArray(),
            HeaderParameters = operation.HeaderParameters.Select(parameter => RewriteParameter(parameter, stem)).ToArray(),
            RequestBody = operation.RequestBody is not { } body ? null :
                new IrRequestBody(body) { Type = RewriteType(body.Type, stem + "Request") },
            Responses = operation.Responses.Select(response =>
            {
                var name = stem + "Response" + response.StatusCode;
                var type = response.Type is null ? null :
                    RewriteType(response.Type, name, response.MediaTypes.Count > 0 ? response.MediaTypes[0].InlineSchema : null);
                return new IrResponse(response)
                {
                    Type = type,
                    MediaTypes = response.MediaTypes.Select(media => new IrResponseMediaType(media)
                    {
                        Type = ReferenceEquals(media.Type, response.Type) ? type : media.Type is null ? null :
                            RewriteType(media.Type, name, media.InlineSchema)
                    }).ToArray()
                };
            }).ToArray()
        };
    }

    /// <summary>Allocates operation-scoped names for parameters with alternatives.</summary>
    /// <param name="parameter">The parameter whose wire identity is preserved.</param>
    /// <param name="stem">The stable operation name before affixes.</param>
    /// <returns>The typed parameter declaration.</returns>
    private IrParameter RewriteParameter(IrParameter parameter, string stem) =>
        new(parameter) { Type = RewriteType(parameter.Type, stem + naming.ToPascalCase(parameter.Name)) };

    /// <summary>Recursively replaces anonymous composition nodes with named script references.</summary>
    /// <param name="type">The input IR type, including wrappers carrying nullability and collection kinds.</param>
    /// <param name="stem">The declaring model and property or operation.</param>
    /// <param name="schema">Optional metadata for inline discriminators and literal constraints.</param>
    /// <returns>The specialized type without losing wrapper semantics.</returns>
    private IrType RewriteType(IrType type, string stem, IOpenApiSchema? schema = null) => type switch
    {
        IrOptionalType optional => new IrOptionalType(optional) { InnerType = RewriteType(optional.InnerType, stem, schema) },
        IrNullableType nullable => new IrNullableType(nullable) { InnerType = RewriteType(nullable.InnerType, stem, schema) },
        IrArrayType array => new IrArrayType(array) { ElementType = RewriteType(array.ElementType, stem + "Item", schema?.Items) },
        IrDictionaryType map => new IrDictionaryType(map) { ValueType = RewriteType(map.ValueType, stem + "Value", schema?.AdditionalProperties) },
        IrUnionType union => AddModel(stem, RewriteComposition(new IrComposition
        {
            Kind = union.Kind == IrUnionKind.OneOf ? IrCompositionKind.OneOf : IrCompositionKind.AnyOf, Types = union.Types
        }, stem, schema)),
        IrIntersectionType intersection => AddModel(stem, RewriteComposition(new IrComposition
        {
            Kind = IrCompositionKind.AllOf, Types = intersection.Types
        }, stem, schema)),
        IrPrimitiveType primitive when schema is { Const: not null } or { Enum.Count: > 0 } =>
            RewriteLiteral(primitive, stem, schema),
        _ => type
    };

    /// <summary>Restores inline string or integer tag predicates using the regular enum decoder.</summary>
    /// <param name="type">The primitive representation selected by the IR builder.</param>
    /// <param name="stem">The stable location of this literal predicate.</param>
    /// <param name="schema">The source annotation retaining the literal values.</param>
    /// <returns>An internal enum reference for a supported set of literals, otherwise the original type.</returns>
    private IrType RewriteLiteral(IrPrimitiveType type, string stem, IOpenApiSchema schema)
    {
        if (type.PrimitiveKind is not (IrPrimitiveKind.String or IrPrimitiveKind.Integer or IrPrimitiveKind.Long or IrPrimitiveKind.Any))
            return type;
        var integer = type.PrimitiveKind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long;
        var values = new List<IrEnumValue>();
        var literals = schema.Const is { } constant ? [constant] : schema.Enum!.Select(node => node?.ToString());
        foreach (var literal in literals)
        {
            if (literal is null)
                continue;
            object value = literal;
            if (integer)
            {
                if (!long.TryParse(literal, out var number))
                    return type;
                value = number;
            }
            values.Add(new IrEnumValue { Name = naming.SanitizeIdentifier(literal), Value = value });
        }
        if (values.Count == 0)
            return type;
        var name = Allocate(stem + "Literal");
        _literals.Add(new IrEnum { Name = name, BaseType = integer ? IrEnumBaseType.Integer : IrEnumBaseType.String, Values = values });
        return new IrModelReference { ModelName = name, Constraints = type.Constraints };
    }

    /// <summary>Specializes nested alternatives without deduplicating exclusive members.</summary>
    /// <param name="composition">The original matching rule and alternatives.</param>
    /// <param name="stem">The containing declaration's stable name.</param>
    /// <param name="schema">The schema retaining discriminator metadata for anonymous unions.</param>
    /// <returns>The matching rule with typed branches and affix-aware mappings.</returns>
    private IrComposition RewriteComposition(IrComposition composition, string stem, IOpenApiSchema? schema)
    {
        var alternatives = composition.Kind switch
        {
            IrCompositionKind.AllOf => schema?.AllOf,
            IrCompositionKind.OneOf => schema?.OneOf,
            _ => schema?.AnyOf
        };
        // The shared normalizer can move a disjoint null-only branch to the containing wrapper.
        if (alternatives is not null && alternatives.Count != composition.Types.Count)
            alternatives = alternatives.Where(member => member.Type != JsonSchemaType.Null).ToArray();
        var discriminator = composition.Kind == IrCompositionKind.AllOf ? null : schema?.Discriminator;
        return new IrComposition(composition)
        {
            Types = composition.Types.Select((type, i) => RewriteType(type, stem + "Branch" + (i + 1),
                alternatives?.Count == composition.Types.Count ? alternatives[i] : null)).ToArray(),
            DiscriminatorPropertyName = composition.DiscriminatorPropertyName ?? discriminator?.PropertyName,
            DiscriminatorMapping = composition.DiscriminatorMapping ?? discriminator?.Mapping?.ToDictionary(pair => pair.Key, pair =>
            {
                var name = naming.SanitizeIdentifier(pair.Value?.Reference?.Id ?? string.Empty);
                return source.Document.Models.FirstOrDefault(model => model.OriginalName == name)?.Name ?? name;
            })
        };
    }

    /// <summary>Registers a new script and returns its type for the containing declaration.</summary>
    /// <param name="stem">The preferred stable script name.</param>
    /// <param name="composition">The matching rule of the script.</param>
    /// <returns>The allocated type reference.</returns>
    private IrModelReference AddModel(string stem, IrComposition composition)
    {
        var name = Allocate(stem);
        _inline.Add(new IrModel { Name = name, Properties = [], Composition = composition });
        return new IrModelReference { ModelName = name };
    }

    /// <summary>Reserves the normalized script path, including any numeric disambiguator.</summary>
    /// <param name="stem">The preferred name based on the source location.</param>
    /// <returns>An identifier that does not shadow a declared component or another script.</returns>
    private string Allocate(string stem)
    {
        var name = naming.SanitizeIdentifier(naming.ToPascalCase(stem));
        var candidate = name;
        for (var suffix = 2; !_names.Add(naming.ToSnakeCase(candidate)); suffix++)
            candidate = name + suffix;
        return candidate;
    }

    /// <summary>Merges compatible object intersections, keeping required and non-null constraints from every base.</summary>
    /// <param name="model">The intersection to inspect in dependency order.</param>
    /// <param name="index">The declarations with already processed bases.</param>
    /// <returns>A flat object or the full composition when every branch must be checked separately.</returns>
    private static IrModel Flatten(IrModel model, Dictionary<string, IrModel> index)
    {
        var inherited = new List<IrProperty>();
        foreach (var type in model.Composition!.Types)
        {
            if (type is not IrModelReference reference || !index.TryGetValue(reference.ModelName, out var parent) ||
                parent.Composition is not null || parent.ScalarType is not null)
                return model;
            inherited.AddRange(parent.Properties);
        }
        var fields = new List<IrProperty>();
        foreach (var group in inherited.Concat(model.Properties).GroupBy(field => field.OriginalName, StringComparer.Ordinal))
        {
            var type = Unwrap(group.First().Type);
            if (group.Any(field => !IrTypeComparer.AreSemanticallyEqual(type, Unwrap(field.Type), false)))
                return model;
            var required = group.Any(field => field.IsRequired) || model.OriginalSchema?.Required?.Contains(group.Key) == true ||
                model.OriginalSchema?.AllOf?.Any(member => member.Required?.Contains(group.Key) == true) == true;
            if (group.All(field => field.Type is IrNullableType or IrOptionalType { InnerType: IrNullableType }))
                type = IrCompositionNormalizer.WrapNullable(type);
            fields.Add(new IrProperty(group.Last()) { Type = type, IsRequired = required });
        }
        return new IrModel(model) { Properties = fields, Composition = null };
    }

    /// <summary>Preserves type constraints carried by presence wrappers when comparing duplicate fields.</summary>
    /// <param name="type">A potentially wrapped field.</param>
    /// <returns>The underlying type with its own or inherited restrictions.</returns>
    private static IrType Unwrap(IrType type)
    {
        var core = IrTypeQueries.UnwrapNullableOptional(type);
        return core.Constraints is null && type.Constraints is not null ? core.WithConstraints(type.Constraints) : core;
    }
}
