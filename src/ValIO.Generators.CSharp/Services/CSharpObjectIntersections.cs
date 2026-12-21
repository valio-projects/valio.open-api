using System.Globalization;
using Microsoft.OpenApi;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Builders;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Options;

namespace ValIO.Generators.CSharp.Services;

/// <summary>Projects object intersections and named value schemas into their actual C# wire types.</summary>
internal sealed class CSharpObjectIntersections
{
    /// <summary>Identifies the projected document in one generation request.</summary>
    private const string DocumentKey = nameof(CSharpObjectIntersections);

    /// <summary>Identifies the original models referenced by intersection arms.</summary>
    private readonly IrDocumentContext _source;

    /// <summary>Converts source paths and applies the configured model affixes.</summary>
    private readonly INamingConverter _naming;

    /// <summary>Provides the affixes used for generated model declarations.</summary>
    private readonly NamingConventions _conventions;

    /// <summary>Tracks occupied declaration names and model file names.</summary>
    private readonly HashSet<string> _occupied = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reuses the DTO wherever one source type is shared by multiple IR slots.</summary>
    private readonly Dictionary<IrIntersectionType, IrModelReference> _references = new(ReferenceEqualityComparer.Instance);

    /// <summary>Collects synthesized models for the ordinary model writer.</summary>
    private readonly List<IrModel> _models = [];

    /// <summary>Identifies scalar, array and dictionary components whose references should use their underlying CLR types.</summary>
    private readonly HashSet<string> _aliases;

    /// <summary>Reuses projected aliases so nested value declarations expand once per generation.</summary>
    private readonly Dictionary<string, IrType> _values = new(StringComparer.Ordinal);

    /// <summary>Tracks the current value-only path, without restricting recursion through named DTO properties.</summary>
    private readonly HashSet<string> _resolving = new(StringComparer.Ordinal);

    /// <summary>Initializes a single projection without mutating the source document.</summary>
    /// <param name="source">The document indexes supplied by the generation request.</param>
    /// <param name="naming">The identifier conversion policy.</param>
    /// <param name="conventions">The request's model naming conventions.</param>
    /// <param name="options">The profile whose external type mappings take precedence over aliases.</param>
    private CSharpObjectIntersections(IrDocumentContext source, INamingConverter naming, NamingConventions conventions,
        CSharpGenerationOptions? options)
    {
        _source = source;
        _naming = naming;
        _conventions = conventions;
        _aliases = source.Document.Models.Where(model => model.ScalarType is not null &&
                options?.ExternalTypes.ContainsKey(model.Name) != true)
            .Select(model => model.Name).ToHashSet(StringComparer.Ordinal);
        _occupied.UnionWith(source.KnownTypeNames);
        _occupied.UnionWith(source.Document.Models.Select(model => model.OriginalName));
        _occupied.UnionWith(source.Document.Clients.Select(client => client.Name + "Client"));
    }

    /// <summary>Provides the same projection to the model, HTTP, and SignalR writers.</summary>
    /// <param name="context">The request owning the source document and projection.</param>
    /// <param name="naming">The identifier conversion policy.</param>
    /// <returns>The C# document indexes, reusing the original indexes when no projection is required.</returns>
    /// <exception cref="NotSupportedException">A recursive value alias has no finite C# type.</exception>
    internal static IrDocumentContext GetDocument(GenerationContext context, INamingConverter naming)
    {
        if (context.StepData.TryGetValue(DocumentKey, out var cached))
            return (IrDocumentContext)cached;

        var projection = new CSharpObjectIntersections(context.DocumentContext, naming, context.Configuration.NamingConvention,
            context.PluginOptions as CSharpGenerationOptions).Build();
        context.StepData.Add(DocumentKey, projection);
        return projection;
    }

    /// <summary>Projects all value positions and registers the generated DTOs before indexing them.</summary>
    /// <returns>The document context used by the rest of the C# pipeline.</returns>
    /// <exception cref="NotSupportedException">An alias would expand indefinitely.</exception>
    private IrDocumentContext Build()
    {
        var document = _source.Document;
        foreach (var model in document.Models)
            if (_aliases.Contains(model.Name))
                ResolveAlias(model.Name);
        var models = document.Models.Where(model => !_aliases.Contains(model.Name)).Select(RewriteModel).ToArray();
        var clients = document.Clients.Select(client => new IrClient(client)
        {
            Operations = client.Operations.Select(operation => RewriteOperation(client, operation)).ToArray()
        }).ToArray();
        var hubs = document.SignalRHubs.Select(hub => hub with
        {
            Methods = hub.Methods.Select(call => RewriteCall(hub.Name, call)).ToArray(),
            Events = hub.Events.Select(call => RewriteCall(hub.Name, call)).ToArray()
        }).ToArray();
        if (_models.Count == 0 && _aliases.Count == 0)
            return _source;

        var allModels = models.Concat(_models).ToArray();
        return new IrDocumentContext(new IrDocument(document)
        {
            Models = allModels,
            Clients = clients,
            SignalRHubs = hubs,
            TypeDependencies = new IrTypeDependencyGraphBuilder().Build(allModels, document.Enums)
        });
    }

    /// <summary>Projects model members and nested composition arms while keeping the source wire names.</summary>
    /// <param name="model">The original object declaration.</param>
    /// <returns>The declaration with C# DTO references in its value positions.</returns>
    private IrModel RewriteModel(IrModel model) => new(model)
    {
        Properties = model.Properties.Select(property => new IrProperty(property)
        {
            Type = RewriteType(property.Type, model.OriginalName + _naming.ToPascalCase(property.OriginalName))
        }).ToArray(),
        Composition = model.Composition is { } composition ? new IrComposition(composition)
        {
            Types = composition.Types.Select(type => RewriteType(type, model.OriginalName + "Part")).ToArray()
        } : null,
    };

    /// <summary>Projects the C# types used in method parameters, bodies, and responses.</summary>
    /// <param name="client">The client's declaration, used to identify DTO names.</param>
    /// <param name="operation">The source wire operation.</param>
    /// <returns>The operation with its metadata and request and response types.</returns>
    private IrOperation RewriteOperation(IrClient client, IrOperation operation)
    {
        var name = _naming.ToPascalCase(client.Name) + _naming.ToPascalCase(operation.OriginalMethodName);
        return new IrOperation(operation)
        {
            PathParameters = RewriteParameters(operation.PathParameters, name),
            QueryParameters = RewriteParameters(operation.QueryParameters, name),
            HeaderParameters = RewriteParameters(operation.HeaderParameters, name),
            RequestBody = operation.RequestBody is { } body
                ? new IrRequestBody(body) { Type = RewriteType(body.Type, name + "Request") }
                : null,
            Responses = operation.Responses.Select(response => RewriteResponse(response, name)).ToArray()
        };
    }

    /// <summary>Translates operation parameters while preserving HTTP binding information.</summary>
    /// <param name="parameters">The parameters for a binding source.</param>
    /// <param name="name">The stem for generated DTOs associated with the operation.</param>
    /// <returns>The parameters with their projected value types.</returns>
    private IrParameter[] RewriteParameters(IReadOnlyList<IrParameter> parameters, string name) =>
        parameters.Select(parameter => new IrParameter(parameter)
        {
            Type = RewriteType(parameter.Type, name + _naming.ToPascalCase(parameter.Name))
        }).ToArray();

    /// <summary>Projects the same shape consistently across the default and alternate response representations.</summary>
    /// <param name="response">The source response for one status.</param>
    /// <param name="name">The stem for generated DTOs associated with the operation.</param>
    /// <returns>The response with every declared media shape available to C#.</returns>
    private IrResponse RewriteResponse(IrResponse response, string name)
    {
        var stem = name + "Response" + response.StatusCode;
        var type = response.Type is null ? null : RewriteType(response.Type, stem);
        return new IrResponse(response)
        {
            Type = type,
            Headers = response.Headers.Select(header => header.Type is null ? header : new IrResponseHeader(header)
            {
                Type = RewriteType(header.Type, stem + _naming.ToPascalCase(header.Name))
            }).ToArray(),
            MediaTypes = response.MediaTypes.Select(media => media.Type is null ? media : new IrResponseMediaType(media)
            {
                Type = type is not null && IrTypeComparer.AreSemanticallyEqual(media.Type, response.Type, ignorePresence: false)
                    ? type
                    : RewriteType(media.Type, stem + _naming.ToPascalCase(media.Name))
            }).ToArray()
        };
    }

    /// <summary>Reuses generated DTOs for SignalR arguments and results.</summary>
    /// <param name="hubName">The hub's declaration name.</param>
    /// <param name="call">The source method or event.</param>
    /// <returns>The call with projected arguments and result.</returns>
    private IrSignalRCall RewriteCall(string hubName, IrSignalRCall call)
    {
        var stem = hubName + _naming.ToPascalCase(call.Name);
        return call with
        {
            Result = call.Result is null ? null : RewriteType(call.Result, stem + "Result"),
            Parameters = call.Parameters.Select(parameter => parameter with
            {
                Type = RewriteType(parameter.Type, stem + _naming.ToPascalCase(parameter.Name))
            }).ToArray()
        };
    }

    /// <summary>Expands one named value schema while preserving its depth, nullability and local constraints.</summary>
    /// <param name="name">The canonical component identifier.</param>
    /// <returns>The resolved value type shared by all references to this component.</returns>
    /// <exception cref="NotSupportedException">A value-only reference cycle cannot be expressed as a CLR alias.</exception>
    private IrType ResolveAlias(string name)
    {
        if (_values.TryGetValue(name, out var value))
            return value;
        if (!_resolving.Add(name))
            throw new NotSupportedException($"Recursive value alias '{name}' cannot be represented as a C# scalar or collection.");
        var model = _source.ModelsByName[name];
        value = RewriteType(model.ScalarType!, model.OriginalName);
        if (value.Constraints is null && model.Constraints is not null)
            value = value.WithConstraints(model.Constraints);
        _resolving.Remove(name);
        _values.Add(name, value);
        return value;
    }

    /// <summary>Projects allOf values and component aliases without removing collection or presence wrappers.</summary>
    /// <param name="type">The language-independent value type.</param>
    /// <param name="name">A source-derived stem for any generated DTO.</param>
    /// <returns>A C# model reference for representable intersections, or the recursively translated source type.</returns>
    /// <exception cref="NotSupportedException">A referenced value alias would expand indefinitely.</exception>
    private IrType RewriteType(IrType type, string name) => type switch
    {
        IrModelReference reference when _aliases.Contains(reference.ModelName) =>
            reference.Constraints is null ? ResolveAlias(reference.ModelName)
                : ResolveAlias(reference.ModelName).WithConstraints(reference.Constraints),
        IrIntersectionType intersection => RewriteIntersection(intersection, name),
        IrArrayType array => new IrArrayType(array) { ElementType = RewriteType(array.ElementType, name + "Item") },
        IrDictionaryType dictionary => new IrDictionaryType(dictionary)
        {
            KeyType = RewriteType(dictionary.KeyType, name + "Key"),
            ValueType = RewriteType(dictionary.ValueType, name + "Value")
        },
        IrNullableType nullable => new IrNullableType(nullable) { InnerType = RewriteType(nullable.InnerType, name) },
        IrOptionalType optional => new IrOptionalType(optional) { InnerType = RewriteType(optional.InnerType, name) },
        IrUnionType union => new IrUnionType(union) { Types = union.Types.Select(member => RewriteType(member, name)).ToArray() },
        _ => type
    };

    /// <summary>Registers a C# DTO backed by the same inheritance planner as a component-level allOf.</summary>
    /// <param name="intersection">The anonymous value composition.</param>
    /// <param name="name">The source-derived name stem.</param>
    /// <returns>The generated reference, or the original intersection when its arms do not describe objects.</returns>
    private IrType RewriteIntersection(IrIntersectionType intersection, string name)
    {
        if (_references.TryGetValue(intersection, out var reference))
            return reference;
        if (intersection.Types.Count < 2 || !IsObjectType(intersection, new HashSet<string>(StringComparer.Ordinal)))
            return intersection;

        var stem = _naming.SanitizeIdentifier(name + "AllOf");
        var originalName = stem;
        var generatedName = GetGeneratedName(originalName);
        for (var suffix = 2; _occupied.Contains(originalName) || _occupied.Contains(generatedName); suffix++)
        {
            originalName = stem + suffix.ToString(CultureInfo.InvariantCulture);
            generatedName = GetGeneratedName(originalName);
        }

        _occupied.Add(originalName);
        _occupied.Add(generatedName);
        reference = new IrModelReference { ModelName = generatedName, OriginalModelName = originalName, Constraints = intersection.Constraints };
        _references.Add(intersection, reference);
        _models.Add(new IrModel
        {
            Name = generatedName,
            OriginalName = originalName,
            Properties = [],
            Composition = new IrComposition
            {
                Kind = IrCompositionKind.AllOf,
                Types = intersection.Types.Select(member => RewriteType(member, name + "Part")).ToArray()
            }
        });
        return reference;
    }

    /// <summary>Applies the same model affixes used for declared DTOs.</summary>
    /// <param name="name">The unqualified generated file and model name.</param>
    /// <returns>The generated declaration identifier.</returns>
    private string GetGeneratedName(string name) =>
        _naming.SanitizeIdentifier(_conventions.ModelPrefix + name + _conventions.ModelSuffix);

    /// <summary>Checks that each arm can contribute typed object properties.</summary>
    /// <param name="type">The intersection or model reference under consideration.</param>
    /// <param name="path">Object declarations already visited when following allOf references.</param>
    /// <returns>Whether every arm is a fixed object model.</returns>
    private bool IsObjectType(IrType type, HashSet<string> path)
    {
        if (type is IrIntersectionType intersection)
            return intersection.Types.Count > 0 && intersection.Types.All(member => IsObjectType(member, path));

        if (type is not IrModelReference reference || !_source.ModelsByName.TryGetValue(reference.ModelName, out var model)
            || model.ScalarType is not null || model.OriginalSchema?.Type?.HasFlag(JsonSchemaType.Array) == true
            || model.OriginalSchema?.AdditionalProperties is not null)
            return false;

        if (!path.Add(model.Name))
            return true;

        var result = model.Composition is null || model.Composition.Kind == IrCompositionKind.AllOf &&
            model.Composition.Types.All(member => IsObjectType(member, path));
        path.Remove(model.Name);
        return result;
    }
}
