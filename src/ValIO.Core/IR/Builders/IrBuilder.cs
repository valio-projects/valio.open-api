using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using ValIO.Core.Interfaces;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Utilities;

namespace ValIO.Core.IR.Builders;

/// <summary>
/// Построитель Language-agnostic IR из OpenAPI документа
/// </summary>
public class IrBuilder
{
    private readonly ISchemaResolver _schemaResolver;
    private readonly INamingConverter _namingConverter;
    
    /// <summary>Stores inline declarations allocated for the current source document.</summary>
    private readonly Dictionary<string, IrModel> _inlineModels = new();

    /// <summary>Reserves declared and inline type names before recursive inline model construction.</summary>
    private readonly HashSet<string> _allocatedTypeNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Supplies deterministic fallback names for inline schemas without a property context.</summary>
    private int _inlineModelCounter = 0;

    // Диагностический контекст текущей точки построения типа (endpoint / роль / путь свойства).
    // Используется только для информативных сообщений об ошибках в BuildType.
    private SchemaBuildContext _ctx = new();
    
    public IrBuilder(ISchemaResolver schemaResolver, INamingConverter namingConverter)
    {
        _schemaResolver = schemaResolver ?? throw new ArgumentNullException(nameof(schemaResolver));
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
    }
    
    /// <summary>Checks the semantic contract of an optional SignalR extension using normal IR lowering.</summary>
    /// <param name="document">The parsed OpenAPI source.</param>
    /// <exception cref="InvalidOperationException">The SignalR contract cannot be resolved.</exception>
    public void ValidateSignalR(OpenApiDocument document)
    {
        if (document.Extensions?.ContainsKey(SignalRContractReader.ExtensionName) == true)
            BuildFromOpenApi(document);
    }

    /// <summary>
    /// Builds a language-independent IR and its dependency graph from an OpenAPI document.
    /// </summary>
    /// <param name="document">The source OpenAPI document.</param>
    /// <param name="warnings">An optional diagnostic sink; omitting it does not change the IR.</param>
    /// <param name="affixOptions">Optional name affixes applied before dependency extraction.</param>
    /// <returns>The complete IR, including inline models and type dependencies.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Names collide, a schema cannot be translated, or value aliases form a cycle.</exception>
    public IrDocument BuildFromOpenApi(
        OpenApiDocument document,
        ICollection<string>? warnings = null,
        NameAffixOptions? affixOptions = null)
    {
        if (document == null)
            throw new ArgumentNullException(nameof(document));

        // Reset per-document inline models before reusing the builder.
        _inlineModels.Clear();
        _allocatedTypeNames.Clear();
        _inlineModelCounter = 0;
        ReserveDeclaredTypeNames(document);

        var models = ExtractModels(document);
        var enums = ExtractEnums(document);
        var completeMediaTypes = new List<Action>();
        var clients = ExtractClients(document, completeMediaTypes, warnings);
        // Allocate additional inline models after the existing declarations to preserve their generated names.
        foreach (var complete in completeMediaTypes)
            complete();

        var signalRHubs = SignalRContractReader.Read(document, (schema, member) =>
            WithContext(new SchemaBuildContext { ExtensionMember = $"{SignalRContractReader.ExtensionName}.{member}" },
                () => BuildType(schema, document)));

        // Inline models are declarations and participate in dependency ordering.
        IReadOnlyList<IrModel> allModels = CompleteInheritedRequirements(models.Concat(_inlineModels.Values).ToList());
        IReadOnlyList<IrEnum> allEnums = enums;
        IReadOnlyList<IrClient> allClients = clients;

        // Rename declarations and references before building their dependency graph.
        if (affixOptions is { IsNoOp: false })
        {
            (allModels, allEnums, allClients) =
                IrNameAffixer.Apply(allModels, allEnums, allClients, affixOptions, _namingConverter);
            signalRHubs = IrNameAffixer.ApplyToSignalRHubs(signalRHubs, allModels, allEnums);
        }

        var dependencyBuilder = new IrTypeDependencyGraphBuilder();
        SignalRContractReader.ValidateReferences(signalRHubs, allModels, allEnums, dependencyBuilder);
        var typeDependencies = dependencyBuilder.Build(allModels, allEnums);
        ValidateValueAliases(allModels, typeDependencies);

        return new IrDocument
        {
            Metadata = ExtractMetadata(document),
            Models = allModels,
            Enums = allEnums,
            Clients = allClients,
            SignalRHubs = signalRHubs,
            TypeDependencies = typeDependencies
        };
    }

    /// <summary>Guards language backends that expand aliases recursively to obtain their wire representations.</summary>
    /// <remarks>References through object properties are allowed because an object creates a nominal type boundary.</remarks>
    /// <param name="models">All declarations after applying name affixes.</param>
    /// <param name="graph">The resolved dependencies of those declarations.</param>
    /// <exception cref="InvalidOperationException">A cycle consists entirely of value aliases.</exception>
    private static void ValidateValueAliases(IReadOnlyList<IrModel> models, IrTypeDependencyGraph graph)
    {
        var pending = models.Where(model => model.ScalarType is not null).Select(model => model.Name)
            .ToHashSet(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in models)
            VisitValueAlias(model.Name, graph, pending, active);
    }

    /// <summary>Checks an expansion path once and stops at ordinary object and enum references.</summary>
    /// <param name="name">The next referenced declaration.</param>
    /// <param name="graph">The declarations and their dependencies.</param>
    /// <param name="pending">The aliases that have not completed verification.</param>
    /// <param name="active">The aliases currently being expanded.</param>
    /// <exception cref="InvalidOperationException">The expansion reaches an alias already on this path.</exception>
    private static void VisitValueAlias(string name, IrTypeDependencyGraph graph, HashSet<string> pending, HashSet<string> active)
    {
        if (!pending.Contains(name))
            return;
        if (!active.Add(name))
            throw new InvalidOperationException($"Recursive value alias '{name}' cannot be expanded without an object boundary.");
        foreach (var dependency in graph.Dependencies[name])
            VisitValueAlias(dependency, graph, pending, active);
        active.Remove(name);
        pending.Remove(name);
    }

    /// <summary>Reserves component names and rejects ambiguous sanitized declarations before constructing any IR.</summary>
    /// <param name="document">The document containing component schema declarations.</param>
    /// <exception cref="InvalidOperationException">Two component names sanitize to the same IR identifier.</exception>
    private void ReserveDeclaredTypeNames(OpenApiDocument document)
    {
        if (document.Components?.Schemas == null)
            return;

        var originalNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in document.Components.Schemas.Keys)
        {
            var sanitizedName = _namingConverter.SanitizeIdentifier(name);
            if (originalNames.TryGetValue(sanitizedName, out var existingName))
                throw new InvalidOperationException(
                    $"Component schemas '{existingName}' and '{name}' produce the same sanitized IR type name '{sanitizedName}'. Rename one component to preserve distinct type identities.");

            originalNames.Add(sanitizedName, name);
            _allocatedTypeNames.Add(_namingConverter.ToPascalCase(sanitizedName));
        }
    }
    
    /// <summary>
    /// Извлекает метаданные из документа
    /// </summary>
    private IrDocumentMetadata ExtractMetadata(OpenApiDocument document)
    {
        return new IrDocumentMetadata
        {
            Title = document.Info?.Title,
            Version = document.Info?.Version,
            Description = document.Info?.Description,
            ServerUrl = document.Servers?.FirstOrDefault()?.Url
        };
    }
    
    /// <summary>
    /// Извлекает модели из компонентов
    /// </summary>
    private IReadOnlyList<IrModel> ExtractModels(OpenApiDocument document)
    {
        var models = new List<IrModel>();
        
        if (document.Components?.Schemas == null)
            return models;
        
        foreach (var (schemaName, schema) in document.Components.Schemas)
        {
            // Пропускаем enum схемы (они будут обработаны в ExtractEnums)
            // Enum должен иметь непустой список значений и тип string или integer, без Properties
            if (schema.Enum != null && schema.Enum.Count > 0)
            {
                if (schema.Type.HasValue)
                {
                    var type = schema.Type.Value;
                    var isStringEnum = type.HasFlag(JsonSchemaType.String) && !type.HasFlag(JsonSchemaType.Integer) && !type.HasFlag(JsonSchemaType.Number);
                    var isIntegerEnum = type.HasFlag(JsonSchemaType.Integer) && !type.HasFlag(JsonSchemaType.String) && !type.HasFlag(JsonSchemaType.Number);
                    
                    // Если это enum (string или integer) и нет Properties - пропускаем
                    if ((isStringEnum || isIntegerEnum) && (schema.Properties == null || schema.Properties.Count == 0))
                        continue;
                }
            }
            
            var sanitizedName = _namingConverter.SanitizeIdentifier(schemaName);
            var model = WithContext(
                new SchemaBuildContext { Role = SchemaRole.Model, RootModelName = sanitizedName },
                () => BuildModel(sanitizedName, schema, document));
            models.Add(model);
        }
        
        return models;
    }
    
    /// <summary>Builds the owned properties, value alias, or composition of a named model.</summary>
    /// <param name="name">The allocated IR identifier.</param>
    /// <param name="schema">The source definition or component reference.</param>
    /// <param name="document">The document used to resolve referenced schemas.</param>
    /// <param name="parentModelName">The optional containing model for inline declarations.</param>
    /// <param name="propertyContext">The optional inline naming context.</param>
    /// <returns>The named model and its declared value shape.</returns>
    /// <exception cref="InvalidOperationException">The schema or a nested value cannot be translated.</exception>
    private IrModel BuildModel(string name, IOpenApiSchema schema, OpenApiDocument document, string? parentModelName = null, PropertyContext? propertyContext = null)
    {
        var resolvedSchema = _schemaResolver.ResolveSchema(schema);
        
        // Referenced bases own their fields. Inline allOf arms contribute fields to this declaration.
        var properties = new List<IrProperty>();
        if (resolvedSchema.AllOf != null && resolvedSchema.AllOf.Count > 0)
        {
            foreach (var subSchema in resolvedSchema.AllOf)
            {
                var referencedSchemaName = GetSchemaNameRaw(subSchema);
                bool isBaseClass = !string.IsNullOrEmpty(referencedSchemaName);

                if (!isBaseClass)
                {
                    var resolvedSubSchema = _schemaResolver.ResolveSchema(subSchema);
                    var subProperties = ExtractProperties(resolvedSubSchema, document, parentModelName);
                    properties.AddRange(subProperties);
                }
            }

            if (resolvedSchema.Properties != null && resolvedSchema.Properties.Count > 0)
            {
                var ownProperties = ExtractProperties(resolvedSchema, document, parentModelName);
                properties.AddRange(ownProperties);
            }
            ApplyRequiredNames(properties, resolvedSchema.AllOf.Append(resolvedSchema));
        }
        else
        {
            properties = ExtractProperties(resolvedSchema, document, parentModelName).ToList();
        }
        
        // The parser wraps a reference with sibling assertions in allOf. A reference to a
        // scalar or collection still denotes a value, never an object base class.
        var wrapped = resolvedSchema.AllOf is [var member] && properties.Count == 0 &&
            resolvedSchema.OneOf is not { Count: > 0 } && resolvedSchema.AnyOf is not { Count: > 0 } &&
            IsValueSchema(ResolveValueShape(member));
        var composition = wrapped ? null : ExtractComposition(name, schema, document, propertyContext);
        var valueType = properties.Count == 0 && composition is null && resolvedSchema.Enum is not { Count: > 0 }
            && (wrapped || IsValueSchema(resolvedSchema))
            ? BuildType(resolvedSchema, document, propertyContext ?? new PropertyContext
            {
                ParentModelName = name,
                PropertyName = name + (resolvedSchema.Items is not null ? "Item" : "Value")
            })
            : null;
        
        return new IrModel
        {
            Name = name,
            Description = schema.Description,
            Properties = properties,
            Composition = composition,
            ScalarType = valueType,
            Constraints = ExtractConstraints(schema),
            OriginalSchema = schema
        };
    }

    /// <summary>Follows single-value allOf wrappers for shape decisions while retaining nominal references in the IR.</summary>
    /// <param name="schema">The reference or wrapper to inspect.</param>
    /// <returns>The underlying declaration, stopping at object fields, branching compositions and cycles.</returns>
    /// <exception cref="InvalidOperationException">A referenced schema cannot be resolved.</exception>
    private IOpenApiSchema ResolveValueShape(IOpenApiSchema schema)
    {
        var current = _schemaResolver.ResolveSchema(schema);
        HashSet<IOpenApiSchema>? visited = null;
        while (current.AllOf is [var member] && current.Properties is not { Count: > 0 } &&
               current.OneOf is not { Count: > 0 } && current.AnyOf is not { Count: > 0 })
        {
            visited ??= new(ReferenceEqualityComparer.Instance);
            if (!visited.Add(current))
                break;
            current = _schemaResolver.ResolveSchema(member);
        }
        return current;
    }

    /// <summary>Recognizes values whose shape is represented by an IR type instead of named object fields.</summary>
    /// <param name="schema">The resolved component or the target of an allOf wrapper.</param>
    /// <returns>True for primitive, array and pure dictionary declarations.</returns>
    private static bool IsValueSchema(IOpenApiSchema schema)
    {
        // A remaining allOf after ResolveValueShape is a cycle or an object/union boundary.
        // In OpenAPI 3.0 a nullable wrapper alone can leave just the null bit in Type.
        if (schema.Properties is { Count: > 0 } || schema.AllOf is { Count: > 0 })
            return false;
        var underlying = schema.Type & ~JsonSchemaType.Null;
        return underlying switch
        {
            JsonSchemaType.Array => schema.Items is not null,
            null or JsonSchemaType.Object => schema.AdditionalProperties is not null,
            _ => (underlying & (JsonSchemaType.Object | JsonSchemaType.Array)) == 0
        };
    }

    /// <summary>Combines required lists across the declarations that describe one flattened object.</summary>
    /// <param name="fields">The fields owned by this model or multipart declaration.</param>
    /// <param name="declarations">The allOf members and their enclosing schema.</param>
    private static void ApplyRequiredNames(IList<IrProperty> fields, IEnumerable<IOpenApiSchema> declarations)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
            if (declaration.Required is { } names)
                required.UnionWith(names);
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if (!field.IsRequired && required.Contains(field.OriginalName))
                fields[index] = new IrProperty(field) { IsRequired = true };
        }
    }

    /// <summary>Retains a derived required assertion when only a referenced base declares the field.</summary>
    /// <remarks>Wait for forward declarations so the override reuses the original field type and inline model identity.</remarks>
    /// <param name="models">All declarations before name affixing and dependency extraction.</param>
    /// <returns>The declarations with only the strengthened fields copied onto their derived model.</returns>
    private static IReadOnlyList<IrModel> CompleteInheritedRequirements(List<IrModel> models)
    {
        Dictionary<string, IrModel>? lookup = null;
        for (var index = 0; index < models.Count; index++)
        {
            var model = models[index];
            if (model.Composition is not { Kind: IrCompositionKind.AllOf } ||
                model.OriginalSchema is not { AllOf: { Count: > 0 } members } schema)
                continue;

            var required = new HashSet<string>(StringComparer.Ordinal);
            foreach (var declaration in members.Append(schema))
                if (declaration is not OpenApiSchemaReference && declaration.Required is { } names)
                    required.UnionWith(names);
            required.ExceptWith(model.Properties.Select(field => field.OriginalName));
            if (required.Count == 0)
                continue;

            lookup ??= models.ToDictionary(item => item.Name, StringComparer.Ordinal);
            var overrides = IrInheritancePlan.FlattenProperties(model, lookup)
                .Where(field => !field.IsRequired && required.Contains(field.OriginalName))
                .Select(field => new IrProperty(field) { IsRequired = true }).ToArray();
            if (overrides.Length == 0)
                continue;
            models[index] = new IrModel(model) { Properties = [.. model.Properties, .. overrides] };
        }
        return models;
    }
    
    /// <summary>Builds properties in schema order using the representation appropriate to their enclosing body.</summary>
    /// <param name="schema">The schema declaring the properties.</param>
    /// <param name="document">The source document used when resolving member types.</param>
    /// <param name="parentModelName">The optional declaring model used in inline type names.</param>
    /// <param name="multipart">Whether these properties are named multipart parts.</param>
    /// <returns>Member declarations preserving their original wire names and validation metadata.</returns>
    private IReadOnlyList<IrProperty> ExtractProperties(IOpenApiSchema schema, OpenApiDocument document, string? parentModelName = null,
        bool multipart = false)
    {
        var properties = new List<IrProperty>();
        
        if (schema.Properties == null)
            return properties;
        
        foreach (var (propertyName, propertySchema) in schema.Properties)
        {
            var sanitizedName = _namingConverter.SanitizeIdentifier(propertyName);
            var safeName = _namingConverter.SanitizeReservedKeyword(sanitizedName);
            var isFilePart = multipart && ContainsMultipartFile(propertySchema);
            var typeSchema = isFilePart ? _schemaResolver.ResolveSchema(propertySchema) : propertySchema;
            var propertyType = WithContext(
                new SchemaBuildContext(_ctx) { PropertyPath = AppendPath(_ctx.PropertyPath, propertyName) },
                () => BuildType(typeSchema, document, propertyContext: new PropertyContext
                {
                    PropertyName = propertyName,
                    ParentModelName = parentModelName
                }));
            if (isFilePart)
                propertyType = LowerMultipartFile(propertyType, typeSchema, document);
            var isRequired = schema.Required?.Contains(propertyName) ?? false;
            var constraints = ExtractConstraints(propertySchema);
            
            properties.Add(new IrProperty
            {
                OriginalName = propertyName,
                Name = safeName,
                Type = propertyType,
                IsRequired = isRequired,
                Description = propertySchema.Description,
                Constraints = constraints
            });
        }
        
        return properties;
    }
    
    /// <summary>
    /// Контекст для генерации имен inline моделей
    /// </summary>
    private sealed class PropertyContext
    {
        public string? PropertyName { get; init; }
        public string? ParentModelName { get; init; }
        public bool IsForm { get; init; }
        public string? OperationId { get; init; }
    }

    /// <summary>Роль схемы в документе — для диагностических сообщений об ошибках построения IR.</summary>
    private enum SchemaRole { None, Model, PathParameter, QueryParameter, HeaderParameter, RequestBody, Response }

    /// <summary>
    /// Иммутабельный диагностический контекст: endpoint (метод + путь), операция, роль
    /// (path/query/header-параметр · тело запроса · ответ[код]), модель и путь свойства.
    /// Используется только для информативных сообщений об ошибках построения типа
    /// (см. <see cref="BuildType"/>). Сохраняется/восстанавливается через <see cref="WithContext{T}"/>.
    /// </summary>
    private sealed class SchemaBuildContext
    {
        /// <summary>Creates a diagnostic location before assigning its source coordinates.</summary>
        public SchemaBuildContext()
        {
        }

        /// <summary>Copies the current diagnostic location before applying narrower coordinates.</summary>
        /// <param name="source">The existing location to copy.</param>
        public SchemaBuildContext(SchemaBuildContext source)
        {
            HttpMethod = source.HttpMethod;
            Path = source.Path;
            OperationId = source.OperationId;
            Role = source.Role;
            StatusCode = source.StatusCode;
            ContentType = source.ContentType;
            ParameterName = source.ParameterName;
            RootModelName = source.RootModelName;
            ExtensionMember = source.ExtensionMember;
            PropertyPath = source.PropertyPath;
        }

        /// <summary>Gets the verb of the enclosing OpenAPI operation.</summary>
        /// <value>The HTTP verb, when building an operation.</value>
        public string? HttpMethod { get; init; }
        /// <summary>Gets the route of the enclosing operation.</summary>
        /// <value>The OpenAPI path template, when applicable.</value>
        public string? Path { get; init; }
        /// <summary>Gets the identifier of the enclosing operation.</summary>
        /// <value>The OpenAPI operation identifier, when specified.</value>
        public string? OperationId { get; init; }
        /// <summary>Gets how the current schema participates in the operation.</summary>
        /// <value>The role governing diagnostic labels.</value>
        public SchemaRole Role { get; init; }
        /// <summary>Gets the enclosing response status.</summary>
        /// <value>The declared HTTP status or range, when applicable.</value>
        public string? StatusCode { get; init; }
        /// <summary>Gets the current representation's media type.</summary>
        /// <value>The declared OpenAPI content key, when applicable.</value>
        public string? ContentType { get; init; }
        /// <summary>Gets the current request parameter's wire name.</summary>
        /// <value>The parameter name, when building a parameter.</value>
        public string? ParameterName { get; init; }
        /// <summary>Gets the name of the enclosing top-level schema model.</summary>
        /// <value>The model name, when building a component.</value>
        public string? RootModelName { get; init; }
        /// <summary>Gets the member of an extension whose schema is being lowered.</summary>
        /// <value>The extension and member path for diagnostics.</value>
        public string? ExtensionMember { get; init; }
        /// <summary>Gets the nested coordinates relative to the enclosing schema.</summary>
        /// <value>The property path segments in traversal order.</value>
        public IReadOnlyList<string> PropertyPath { get; init; } = Array.Empty<string>();

        /// <summary>Человекочитаемое описание места, где строится тип — например
        /// «response 200 (application/json) of operation 'getApartments' [GET /api/apartments], property 'result.data[].error'».</summary>
        /// <returns>The source location with the schema role and property path.</returns>
        public string Describe()
        {
            var parts = new List<string>(2);
            if (ExtensionMember is not null)
                parts.Add(ExtensionMember);

            switch (Role)
            {
                case SchemaRole.Response:
                    var resp = "response";
                    if (!string.IsNullOrEmpty(StatusCode)) resp += $" {StatusCode}";
                    if (!string.IsNullOrEmpty(ContentType)) resp += $" ({ContentType})";
                    parts.Add(resp);
                    break;
                case SchemaRole.RequestBody:
                    parts.Add(string.IsNullOrEmpty(ContentType) ? "request body" : $"request body ({ContentType})");
                    break;
                case SchemaRole.PathParameter:
                    parts.Add($"path parameter '{ParameterName}'");
                    break;
                case SchemaRole.QueryParameter:
                    parts.Add($"query parameter '{ParameterName}'");
                    break;
                case SchemaRole.HeaderParameter:
                    parts.Add($"header parameter '{ParameterName}'");
                    break;
                case SchemaRole.Model:
                    if (!string.IsNullOrEmpty(RootModelName)) parts.Add($"model '{RootModelName}'");
                    break;
            }

            if (!string.IsNullOrEmpty(OperationId))
            {
                var op = $"operation '{OperationId}'";
                if (!string.IsNullOrEmpty(HttpMethod) && !string.IsNullOrEmpty(Path))
                    op += $" [{HttpMethod} {Path}]";
                parts.Add(op);
            }
            else if (!string.IsNullOrEmpty(HttpMethod) && !string.IsNullOrEmpty(Path))
            {
                parts.Add($"[{HttpMethod} {Path}]");
            }

            var location = string.Join(" of ", parts);

            if (PropertyPath.Count > 0)
            {
                var prop = $"property '{string.Join(".", PropertyPath)}'";
                location = string.IsNullOrEmpty(location) ? prop : $"{location}, {prop}";
            }

            return string.IsNullOrEmpty(location) ? "<unknown location>" : location;
        }
    }

    /// <summary>Выполняет <paramref name="body"/> с временно установленным диагностическим контекстом.</summary>
    private T WithContext<T>(SchemaBuildContext ctx, Func<T> body)
    {
        var previous = _ctx;
        _ctx = ctx;
        try { return body(); }
        finally { _ctx = previous; }
    }

    private static IReadOnlyList<string> AppendPath(IReadOnlyList<string> path, string segment)
    {
        var list = new List<string>(path.Count + 1);
        list.AddRange(path);
        list.Add(segment);
        return list;
    }

    private static IReadOnlyList<string> SuffixLastSegment(IReadOnlyList<string> path, string suffix)
    {
        if (path.Count == 0)
            return path;
        var list = new List<string>(path);
        list[^1] += suffix;
        return list;
    }
    
    /// <summary>
    /// Extracts validation and initialization metadata independently of the process culture.
    /// </summary>
    /// <param name="schema">The schema declaring constraints.</param>
    /// <param name="includeDefault">Whether this use site owns initialization metadata.</param>
    /// <param name="followWrappers">Whether to inherit annotations from an unambiguous wrapped value.</param>
    /// <param name="visiting">The current wrapper path, used to stop recursive component references.</param>
    /// <returns>The declared constraints, or null when none are present.</returns>
    /// <exception cref="InvalidOperationException">A decimal bound is not exact or the divisor is nonpositive.</exception>
    private static IrPropertyConstraints? ExtractConstraints(IOpenApiSchema schema, bool includeDefault = true,
        bool followWrappers = true, HashSet<IOpenApiSchema>? visiting = null)
    {
        IrPropertyConstraints? inherited = null;
        if (followWrappers && WrappedValue(schema) is { } member)
        {
            visiting ??= new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance);
            if (visiting.Add(schema))
                inherited = ExtractConstraints(member, includeDefault, visiting: visiting);
        }

        var hasConstraints = !string.IsNullOrEmpty(schema.Minimum) ||
                            !string.IsNullOrEmpty(schema.Maximum) ||
                            !string.IsNullOrEmpty(schema.ExclusiveMinimum) ||
                            !string.IsNullOrEmpty(schema.ExclusiveMaximum) ||
                            schema.MultipleOf.HasValue ||
                            schema.MinLength.HasValue ||
                            schema.MaxLength.HasValue ||
                            schema.Pattern != null ||
                            schema.MinItems.HasValue ||
                            schema.MaxItems.HasValue ||
                            schema.UniqueItems.HasValue ||
                            schema.MinProperties.HasValue ||
                            schema.MaxProperties.HasValue ||
                            (includeDefault && schema.Default != null);

        if (!hasConstraints)
            return inherited;
        if (schema.MultipleOf is <= 0m)
            throw new InvalidOperationException("OpenAPI multipleOf must be a positive decimal.");

        // The use site supplies its own annotations first. Conjunctive predicates are also
        // retained separately on the individual IR arms by BuildType.
        return new IrPropertyConstraints
        {
            Min = TighterBound(ReadNumericBound(schema.Minimum, schema.Format), inherited?.Min, lower: true),
            Max = TighterBound(ReadNumericBound(schema.Maximum, schema.Format), inherited?.Max, lower: false),
            ExclusiveMin = TighterBound(ReadNumericBound(schema.ExclusiveMinimum, schema.Format), inherited?.ExclusiveMin, lower: true),
            ExclusiveMax = TighterBound(ReadNumericBound(schema.ExclusiveMaximum, schema.Format), inherited?.ExclusiveMax, lower: false),
            MultipleOf = schema.MultipleOf ?? inherited?.MultipleOf,
            MinLength = TighterBound(schema.MinLength, inherited?.MinLength, lower: true),
            MaxLength = TighterBound(schema.MaxLength, inherited?.MaxLength, lower: false),
            Pattern = schema.Pattern ?? inherited?.Pattern,
            MinItems = TighterBound(schema.MinItems, inherited?.MinItems, lower: true),
            MaxItems = TighterBound(schema.MaxItems, inherited?.MaxItems, lower: false),
            UniqueItems = inherited?.UniqueItems == true ? true : schema.UniqueItems ?? inherited?.UniqueItems,
            MinProperties = TighterBound(schema.MinProperties, inherited?.MinProperties, lower: true),
            MaxProperties = TighterBound(schema.MaxProperties, inherited?.MaxProperties, lower: false),
            DefaultValue = includeDefault && schema.Default != null
                ? ExtractDefaultValue(schema.Default)
                : inherited?.DefaultValue,
            IsExplicitNullDefault = includeDefault && (schema.Default != null
                ? JsonNullSentinel.IsJsonNullSentinel(schema.Default)
                : inherited?.IsExplicitNullDefault == true)
        };
    }

    /// <summary>Combines bounds from a value and its wrapper without weakening either declaration.</summary>
    /// <typeparam name="T">The domain of the two bounds.</typeparam>
    /// <param name="local">The bound on the enclosing schema.</param>
    /// <param name="inherited">The bound on the wrapped value.</param>
    /// <param name="lower">Whether the larger value is more restrictive.</param>
    /// <returns>The stricter declared bound, or null if both were omitted.</returns>
    private static T? TighterBound<T>(T? local, T? inherited, bool lower) where T : struct, IComparable<T>
    {
        if (local is not { } a || inherited is not { } b)
            return local ?? inherited;
        return (a.CompareTo(b) > 0) == lower ? a : b;
    }

    /// <summary>Finds the single value behind a reference wrapper or a nullable alternative.</summary>
    /// <param name="schema">The enclosing schema.</param>
    /// <returns>The sole non-null arm, or null when an arm cannot describe the entire value.</returns>
    private static IOpenApiSchema? WrappedValue(IOpenApiSchema schema)
    {
        if (schema.AllOf is { Count: > 0 } allOf)
            return allOf.Count == 1 && schema.Properties is not { Count: > 0 } ? allOf[0] : null;
        var alternatives = schema.OneOf is { Count: > 0 } ? schema.OneOf : schema.AnyOf;
        return alternatives switch
        {
            [var value] => value,
            [var left, var right] when OpenApiNullability.IsNullOnly(left) => right,
            [var left, var right] when OpenApiNullability.IsNullOnly(right) => left,
            _ => null
        };
    }

    /// <summary>Preserves numeric bounds without rounding, overflow or underflow in the shared decimal IR.</summary>
    /// <param name="text">The original OpenAPI numeric bound, if declared.</param>
    /// <param name="format">The format of the schema containing the bound.</param>
    /// <returns>The exact bound, or null if none was declared.</returns>
    /// <exception cref="InvalidOperationException">A declared numeric bound cannot be represented exactly.</exception>
    private static decimal? ReadNumericBound(string? text, string? format)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        return ExactDecimal.TryParse(text, out var exact)
            ? exact
            : throw new InvalidOperationException($"OpenAPI {format?.Trim() ?? "numeric"} bound '{text}' is not exactly representable.");
    }
    
    /// <summary>
    /// Extracts an OpenAPI default while treating the reader's JSON-null sentinel as null.
    /// </summary>
    /// <param name="defaultValue">The source default node.</param>
    /// <returns>The extracted value, or null for absent or explicit JSON null.</returns>
    private static object? ExtractDefaultValue(JsonNode? defaultValue)
    {
        if (defaultValue == null || JsonNullSentinel.IsJsonNullSentinel(defaultValue))
            return null;

        // Preserve primitive and composite JSON values for language-specific rendering.
        return defaultValue switch
        {
            JsonValue jsonValue => jsonValue.GetValue<object>(),
            JsonObject jsonObject => jsonObject,
            JsonArray jsonArray => jsonArray,
            _ => defaultValue.ToString()
        };
    }
    
    /// <summary>
    /// Extracts model composition without duplicating inline-owned properties or discarding nested alternatives.
    /// </summary>
    /// <param name="modelName">The declaring IR name used to remove only redundant direct self intersections.</param>
    /// <param name="schema">The schema declaring the model composition.</param>
    /// <param name="document">The document containing referenced declarations.</param>
    /// <param name="propertyContext">Optional inline model naming information.</param>
    /// <returns>The model composition, or null when all members are represented by owned properties.</returns>
    private IrComposition? ExtractComposition(string modelName, IOpenApiSchema schema, OpenApiDocument document, PropertyContext? propertyContext = null)
    {
        if (schema.AllOf?.Count > 0)
        {
            // Plain inline object members already contribute owned properties in BuildModel.
            // Explicit nested compositions remain type members because their alternatives are semantic boundaries.
            var compositionTypes = new List<IrType>();
            foreach (var member in schema.AllOf)
            {
                if (string.IsNullOrEmpty(GetSchemaNameRaw(member)) &&
                    member.AllOf?.Count is not > 0 && member.OneOf?.Count is not > 0 && member.AnyOf?.Count is not > 0)
                    continue;

                var type = BuildType(member, document, propertyContext);
                // A direct allOf self-reference cannot be an inheritance edge. Do not remove
                // recursive properties or array items, which describe actual nested values.
                if (type is IrModelReference reference && reference.ModelName == modelName)
                    continue;
                if (!compositionTypes.Any(existing => IrTypeComparer.AreSemanticallyEqual(existing, type, ignorePresence: false)))
                    compositionTypes.Add(type);
            }

            if (compositionTypes.Count == 0)
                return null;

            return new IrComposition
            {
                Kind = IrCompositionKind.AllOf,
                Types = compositionTypes
            };
        }
        
        if (schema.OneOf?.Count > 0)
        {
            var types = schema.OneOf.Select(member => BuildAlternativeType(member, document, propertyContext, schema.Format)).ToList();
            return new IrComposition
            {
                Kind = IrCompositionKind.OneOf,
                Types = types,
                DiscriminatorPropertyName = schema.Discriminator?.PropertyName,
                // Mapping values refer to component IDs, which must follow IR declaration sanitization.
                DiscriminatorMapping = schema.Discriminator?.Mapping?.ToDictionary(
                    kvp => kvp.Key,
                    kvp => _namingConverter.SanitizeIdentifier(kvp.Value?.Reference?.Id ?? string.Empty)
                )
            };
        }
        
        if (schema.AnyOf?.Count > 0)
        {
            var types = schema.AnyOf.Select(member => BuildAlternativeType(member, document, propertyContext, schema.Format)).ToList();
            return new IrComposition
            {
                Kind = IrCompositionKind.AnyOf,
                Types = types
            };
        }
        
        return null;
    }

    /// <summary>Applies a parent numeric format to an inline numeric alternative that has no format of its own.</summary>
    /// <param name="schema">The alternative's source schema.</param>
    /// <param name="document">The document containing referenced schemas.</param>
    /// <param name="propertyContext">The optional inline naming context.</param>
    /// <param name="parentFormat">The format on the enclosing anyOf or oneOf schema.</param>
    /// <returns>The formatted numeric alternative or the original translated alternative.</returns>
    private IrType BuildAlternativeType(IOpenApiSchema schema, OpenApiDocument document, PropertyContext? propertyContext,
        string? parentFormat)
    {
        var type = BuildType(schema, document, propertyContext);
        var nullable = type as IrNullableType;
        if ((nullable?.InnerType ?? type) is not IrPrimitiveType
                { Format: null, PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Number } primitive
            || !IsNumericOrIntegerWidthFormat(parentFormat))
            return type;

        var jsonType = primitive.PrimitiveKind == IrPrimitiveKind.Integer ? JsonSchemaType.Integer : JsonSchemaType.Number;
        var formatted = BuildPrimitiveType(jsonType, parentFormat).WithConstraints(primitive.Constraints);
        return nullable is null ? formatted : new IrNullableType(nullable) { InnerType = formatted };
    }
    
    /// <summary>
    /// Recursively translates a schema into an IR type, allocating inline declarations when needed.
    /// </summary>
    /// <param name="schema">The schema to translate.</param>
    /// <param name="document">The document containing referenced definitions.</param>
    /// <param name="propertyContext">Optional contextual information for inline names.</param>
    /// <returns>The translated type.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="document"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The schema cannot be translated into a supported IR type.</exception>
    private IrType BuildType(IOpenApiSchema schema, OpenApiDocument document, PropertyContext? propertyContext = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(document);

        var type = BuildTypeCore(schema, document, propertyContext);
        if (schema is IOpenApiReferenceHolder<OpenApiSchema, IOpenApiSchema, JsonSchemaReference> referenceHolder &&
            !string.IsNullOrEmpty(referenceHolder.Reference?.Id))
        {
            // Enum declarations only represent their non-null literals. The reference owns nullability.
            if (SchemaAllowsJsonNull(schema) && (schema.Type & ~JsonSchemaType.Null) is JsonSchemaType.String or JsonSchemaType.Integer &&
                EnumSourceWithNull(schema) is not null)
                type = IrCompositionNormalizer.WrapNullable(type);
            return type.WithConstraints(ExtractConstraints(schema, includeDefault: false));
        }

        var resolvedSchema = _schemaResolver.ResolveSchema(schema);
        if ((type is IrArrayType or IrDictionaryType or IrModelReference) && SchemaAllowsJsonNull(resolvedSchema))
            type = IrCompositionNormalizer.WrapNullable(type);

        // Defaults belong to property and parameter initialization, never to alternative match predicates.
        var constraints = ExtractConstraints(resolvedSchema, includeDefault: false, followWrappers: type is IrNullableType);
        if (constraints == null)
            return type;

        var constrained = type.WithConstraints(constraints);
        if (type.Constraints == null || type.Constraints == constraints)
            return constrained;

        // Keep a wrapped component reference nominal when a single set of keywords can
        // represent both declarations. Independent patterns and steps still need two arms.
        if (type is IrModelReference &&
            (type.Constraints.Pattern is null || constraints.Pattern is null || type.Constraints.Pattern == constraints.Pattern) &&
            (type.Constraints.MultipleOf is null || constraints.MultipleOf is null || type.Constraints.MultipleOf == constraints.MultipleOf))
            return type.WithConstraints(ExtractConstraints(resolvedSchema, includeDefault: false));

        // A collapsed child and its enclosing schema contribute independent conjunctive predicates.
        return new IrIntersectionType { Types = [type, constrained] };
    }

    /// <summary>Preserves initialization metadata on values without a separate property or parameter descriptor.</summary>
    /// <param name="schema">The schema for a body, response header, array element, or dictionary value.</param>
    /// <param name="document">The document containing referenced declarations.</param>
    /// <param name="propertyContext">The optional inline naming context.</param>
    /// <returns>The structural type with annotations for this use site and all underlying validation predicates.</returns>
    /// <exception cref="InvalidOperationException">The schema cannot be translated into a supported IR type.</exception>
    private IrType BuildValueType(IOpenApiSchema schema, OpenApiDocument document, PropertyContext? propertyContext = null)
    {
        var type = BuildType(schema, document, propertyContext);
        var constraints = ExtractConstraints(schema);
        return constraints is null || constraints == type.Constraints ? type : type.WithConstraints(constraints);
    }

    /// <summary>Builds the structural type while recursive child translations retain their own validation metadata.</summary>
    /// <param name="schema">The schema whose structure is being translated.</param>
    /// <param name="document">The document containing referenced declarations.</param>
    /// <param name="propertyContext">Optional inline model naming information.</param>
    /// <returns>The structural type before attaching this schema's validation metadata.</returns>
    /// <exception cref="InvalidOperationException">The schema has no supported structural translation.</exception>
    private IrType BuildTypeCore(IOpenApiSchema schema, OpenApiDocument document, PropertyContext? propertyContext)
    {
        // СНАЧАЛА проверяем ссылки ДО разрешения (после разрешения информация о ссылке теряется)
        if (schema is IOpenApiReferenceHolder<OpenApiSchema, IOpenApiSchema, JsonSchemaReference> referenceHolder)
        {
            var reference = referenceHolder.Reference;
            if (reference != null && !string.IsNullOrEmpty(reference.Id))
            {
                var modelName = _namingConverter.SanitizeIdentifier(reference.Id);
                return new IrModelReference { ModelName = modelName };
            }
        }
        
        // Разрешаем ссылки
        var resolvedSchema = _schemaResolver.ResolveSchema(schema);
        
        if (resolvedSchema == null)
            throw new InvalidOperationException($"Schema resolver returned null schema — at {_ctx.Describe()}");

        
        // Lift null only when doing so preserves the exclusive alternative match count.
        if (resolvedSchema.OneOf?.Count > 0 || resolvedSchema.AnyOf?.Count > 0)
        {
            var kind = resolvedSchema.OneOf?.Count > 0 ? IrUnionKind.OneOf : IrUnionKind.AnyOf;
            var variants = kind == IrUnionKind.OneOf ? resolvedSchema.OneOf! : resolvedSchema.AnyOf!;
            var nullable = SchemaAllowsJsonNull(resolvedSchema);
            var nullCount = variants.Count(OpenApiNullability.IsNullOnly);
            var liftNull = kind == IrUnionKind.AnyOf ||
                nullCount == 1 && variants.Where(variant => !OpenApiNullability.IsNullOnly(variant))
                    .All(variant => OpenApiNullability.RejectsNull(variant, document));
            var members = new List<IrType>(variants.Count);
            foreach (var variant in variants)
            {
                if (liftNull && OpenApiNullability.IsNullOnly(variant))
                {
                    nullable = true;
                    continue;
                }

                members.Add(BuildAlternativeType(variant, document, propertyContext, resolvedSchema.Format));
            }

            // An all-null inclusive union (or a single exclusive null branch) accepts only null.
            if (members.Count == 0 && nullable)
                return new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null };
            return IrCompositionNormalizer.NormalizeUnion(members, nullable, kind);
        }

        // A single-reference allOf collapses when it has no sibling object fields.
        if (resolvedSchema.AllOf?.Count > 0)
        {
            var members = resolvedSchema.AllOf.Select(s => BuildType(s, document, propertyContext)).ToList();
            if (resolvedSchema.Properties is { Count: > 0 })
                members.Add(BuildAllOfSiblingProperties(resolvedSchema, document, propertyContext));
            var nullable = SchemaAllowsJsonNull(resolvedSchema);
            return IrCompositionNormalizer.NormalizeIntersection(members, nullable);
        }
        
        // A declared field still needs its own type, defaults and required flag when the
        // object also permits other keys. Only pure additional-property schemas are maps.
        if (resolvedSchema.Type is null ||
            (resolvedSchema.Type & (JsonSchemaType.Object | JsonSchemaType.Array)) == JsonSchemaType.Object)
        {
            if (resolvedSchema.Properties is { Count: > 0 })
            {
                var inlineModelName = GenerateInlineModelNameFromContext(propertyContext);
                var inlineModel = BuildModel(inlineModelName, resolvedSchema, document, propertyContext?.ParentModelName, propertyContext);
                _inlineModels.Add(inlineModelName, inlineModel);
                return new IrModelReference { ModelName = inlineModelName };
            }

            if (resolvedSchema.Type is null && resolvedSchema.AdditionalProperties is null)
                return new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Any };

            return new IrDictionaryType
            {
                KeyType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
                ValueType = resolvedSchema.AdditionalProperties is { } value
                    ? BuildValueType(value, document, propertyContext)
                    : new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Any }
            };
        }
        
        // Составной JSON Schema type: null + несколько примитивов / null + один примитив
        var compositePrimitive = TryBuildCompositePrimitiveType(resolvedSchema);
        if (compositePrimitive != null)
            return compositePrimitive;
        
        // Один примитив без null в type (nullable обрабатывается в TryBuildCompositePrimitiveType)
        if (IsSingleNonNullPrimitive(resolvedSchema))
        {
            var core = resolvedSchema.Type!.Value & ~JsonSchemaType.Null;
            return BuildPrimitiveType(core, resolvedSchema.Format);
        }

        // OpenAPI 3.1 «только null» ({"type":"null"}) как самостоятельный тип — например конверт
        // success/error, где свойство `error` всегда null. Внутри oneOf/anyOf такая схема уже
        // схлопывается в nullable выше (IsNullOnlySchema); здесь обрабатывается standalone-случай.
        if (resolvedSchema.Type.Value == JsonSchemaType.Null)
            return new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null };

        // Массив
        if (resolvedSchema.Type.Value.HasFlag(JsonSchemaType.Array))
        {
            if (resolvedSchema.Items == null)
                throw new InvalidOperationException(
                    $"Array schema must have Items property — at {_ctx.Describe()}");

            var items = resolvedSchema.Items!;
            var elementType = WithContext(
                new SchemaBuildContext(_ctx) { PropertyPath = SuffixLastSegment(_ctx.PropertyPath, "[]") },
                () => BuildValueType(items, document, propertyContext));
            return new IrArrayType { ElementType = elementType };
        }
        
        var typeStr = resolvedSchema.Type?.ToString() ?? "null";
        throw new InvalidOperationException($"Unknown schema type: {typeStr} — at {_ctx.Describe()}");
    }

    /// <summary>Retains the object properties declared alongside the allOf keyword in a value schema.</summary>
    /// <param name="schema">The schema with sibling properties and required names.</param>
    /// <param name="document">The containing document used to resolve property types.</param>
    /// <param name="propertyContext">The source property or body context for naming the declaration.</param>
    /// <returns>A reference to the sibling properties as a separate intersection arm.</returns>
    private IrModelReference BuildAllOfSiblingProperties(IOpenApiSchema schema, OpenApiDocument document, PropertyContext? propertyContext)
    {
        var name = GenerateInlineModelNameFromContext(propertyContext);
        _inlineModels.Add(name, new IrModel
        {
            Name = name,
            Properties = ExtractProperties(schema, document, name),
            Constraints = ExtractConstraints(schema)
        });
        return new IrModelReference { ModelName = name };
    }
    
    /// <summary>Reads explicit type and legacy OpenAPI nullable annotations.</summary>
    /// <param name="schema">The schema whose annotations are inspected.</param>
    /// <returns>Whether an explicit annotation allows JSON null.</returns>
    private static bool SchemaAllowsJsonNull(IOpenApiSchema schema)
        => OpenApiNullability.HasExplicitNullAllowance(schema);
    
    /// <summary>
    /// Ровно один примитивный вид (без Null в флаге), без Object/Array.
    /// </summary>
    private static bool IsSingleNonNullPrimitive(IOpenApiSchema schema)
    {
        if (!schema.Type.HasValue)
            return false;
        
        var core = schema.Type.Value & ~JsonSchemaType.Null;
        if (core == default)
            return false;
        if (core.HasFlag(JsonSchemaType.Array) || core.HasFlag(JsonSchemaType.Object))
            return false;
        
        var primitiveMask = JsonSchemaType.String | JsonSchemaType.Number | JsonSchemaType.Integer | JsonSchemaType.Boolean;
        var prim = core & primitiveMask;
        if (prim == default)
            return false;
        
        return prim == JsonSchemaType.String ||
               prim == JsonSchemaType.Number ||
               prim == JsonSchemaType.Integer ||
               prim == JsonSchemaType.Boolean;
    }
    
    /// <summary>Builds primitive type arrays while retaining nullability and member-specific format metadata.</summary>
    /// <param name="schema">The scalar schema with one or more JSON Schema type flags.</param>
    /// <returns>The scalar or composed type, or null when a different structural branch should handle the schema.</returns>
    private IrType? TryBuildCompositePrimitiveType(IOpenApiSchema schema)
    {
        if (!schema.Type.HasValue)
            return null;
        
        var full = schema.Type.Value;
        var core = full & ~JsonSchemaType.Null;
        
        if (core.HasFlag(JsonSchemaType.Array) || core.HasFlag(JsonSchemaType.Object))
            return null;
        
        var primitiveMask = JsonSchemaType.String | JsonSchemaType.Number | JsonSchemaType.Integer | JsonSchemaType.Boolean;
        var prim = core & primitiveMask;
        if (prim == default)
            return null;
        
        var hasNull = SchemaAllowsJsonNull(schema);
        
        var flags = new List<JsonSchemaType>(4);
        if (prim.HasFlag(JsonSchemaType.Integer))
            flags.Add(JsonSchemaType.Integer);
        if (prim.HasFlag(JsonSchemaType.Number))
            flags.Add(JsonSchemaType.Number);
        if (prim.HasFlag(JsonSchemaType.String))
            flags.Add(JsonSchemaType.String);
        if (prim.HasFlag(JsonSchemaType.Boolean))
            flags.Add(JsonSchemaType.Boolean);
        
        if (flags.Count == 0)
            return null;
        
        if (flags.Count == 1)
        {
            if (!hasNull)
                return null;
            
            return new IrNullableType { InnerType = BuildPrimitiveType(flags[0], ResolveFormatForUnionMember(schema, flags[0])) };
        }
        
        // Numeric formats explicitly identify a quoted-number representation. Without that
        // signal a JSON string can contain arbitrary text and must remain a separate union arm.
        if (flags.Count == 2 && flags.Contains(JsonSchemaType.String) &&
            TryMapSchemaFormatToPrimitiveKind(schema.Format, out var kind) &&
            (kind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long && flags.Contains(JsonSchemaType.Integer) ||
             kind == IrPrimitiveKind.Number && flags.Contains(JsonSchemaType.Number)))
        {
            IrType inner = new IrPrimitiveType
            {
                PrimitiveKind = kind,
                Format = NormalizePrimitiveFormat(schema.Format),
                AcceptsNumericString = true
            };
            return hasNull ? new IrNullableType { InnerType = inner } : inner;
        }

        var unionMembers = new List<IrType>(flags.Count);
        foreach (var flag in flags)
        {
            unionMembers.Add(BuildPrimitiveType(flag, ResolveFormatForUnionMember(schema, flag)));
        }
        
        IrType result = new IrUnionType { Types = unionMembers };
        if (hasNull)
            result = new IrNullableType { InnerType = result };
        
        return result;
    }
    
    /// <summary>
    /// Маппинг format в примитив IR (без учёта union — совместимость проверяется отдельно).
    /// </summary>
    private static bool TryMapSchemaFormatToPrimitiveKind(string? format, out IrPrimitiveKind kind)
    {
        kind = IrPrimitiveKind.String;
        if (string.IsNullOrWhiteSpace(format))
            return false;
        
        switch (format.Trim().ToLowerInvariant())
        {
            case "date":
                kind = IrPrimitiveKind.Date;
                return true;
            case "date-time":
                kind = IrPrimitiveKind.DateTime;
                return true;
            case "time":
                kind = IrPrimitiveKind.Time;
                return true;
            case "uuid":
            case "guid":
                kind = IrPrimitiveKind.Uuid;
                return true;
            case "int64":
            case "uint64":
                kind = IrPrimitiveKind.Long;
                return true;
            case "int32":
            case "uint32":
            case "int16":
            case "uint16":
            case "short":
            case "ushort":
            case "int8":
            case "uint8":
            case "sbyte":
                kind = IrPrimitiveKind.Integer;
                return true;
            case "byte":
                kind = IrPrimitiveKind.ByteArray;
                return true;
            case "float":
            case "double":
            case "decimal":
                kind = IrPrimitiveKind.Number;
                return true;
            case "binary":
                kind = IrPrimitiveKind.Binary;
                return true;
            case "byte-array":
            case "byte[]":
                kind = IrPrimitiveKind.ByteArray;
                return true;
            default:
                return false;
        }
    }
    
    /// <summary>Recognizes formats that annotate a numeric branch of a mixed type.</summary>
    /// <param name="format">The optional format from the enclosing schema.</param>
    /// <returns>Whether the format describes numeric width or representation.</returns>
    private static bool IsNumericOrIntegerWidthFormat(string? format)
    {
        return TryMapSchemaFormatToPrimitiveKind(format, out var k) &&
               k is IrPrimitiveKind.Long or IrPrimitiveKind.Integer or IrPrimitiveKind.Number;
    }
    
    /// <summary>
    /// format int64 на свойстве с type [integer, string] относится к числовой ветке, не к строке.
    /// </summary>
    private static string? ResolveFormatForUnionMember(IOpenApiSchema parent, JsonSchemaType memberFlag)
    {
        if (memberFlag != JsonSchemaType.String)
            return parent.Format;
        
        if (!parent.Type.HasValue)
            return parent.Format;
        
        var core = parent.Type.Value & ~JsonSchemaType.Null;
        var hasNumeric = core.HasFlag(JsonSchemaType.Integer) || core.HasFlag(JsonSchemaType.Number);
        if (hasNumeric && parent.Format != null && IsNumericOrIntegerWidthFormat(parent.Format))
            return null;
        
        return parent.Format;
    }
    
    /// <summary>Builds a scalar type without losing its format annotation during kind selection.</summary>
    /// <param name="type">The scalar JSON Schema type.</param>
    /// <param name="format">The optional scalar format annotation.</param>
    /// <returns>The primitive kind together with its retained normalized format.</returns>
    private IrPrimitiveType BuildPrimitiveType(JsonSchemaType type, string? format) => new()
    {
        PrimitiveKind = MapPrimitive(type, format),
        Format = NormalizePrimitiveFormat(format),
    };

    /// <summary>Normalizes recognized formats while preserving case-sensitive custom identifiers.</summary>
    /// <param name="format">The original schema format annotation.</param>
    /// <returns>The normalized known format, verbatim custom format, or null for an empty annotation.</returns>
    private static string? NormalizePrimitiveFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return null;
        var normalized = format.Trim().ToLowerInvariant();
        return TryMapSchemaFormatToPrimitiveKind(normalized, out _) || normalized is "duration" or "time-span" or "timespan"
            ? normalized
            : format;
    }

    /// <summary>Maps a scalar schema representation and compatible format to its language-independent kind.</summary>
    /// <param name="type">The scalar JSON Schema type, or an unspecified type.</param>
    /// <param name="format">The optional source format used for scalar representation selection.</param>
    /// <returns>The primitive IR representation without applying a language backend.</returns>
    private IrPrimitiveKind MapPrimitive(JsonSchemaType? type, string? format)
    {
        if (!type.HasValue)
            return IrPrimitiveKind.String;
        
        var typeValue = type.Value;
        
        if (typeValue.HasFlag(JsonSchemaType.String))
        {
            if (TryMapSchemaFormatToPrimitiveKind(format, out var fromFmt) &&
                fromFmt is IrPrimitiveKind.Date or IrPrimitiveKind.DateTime or IrPrimitiveKind.Time
                    or IrPrimitiveKind.Uuid or IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray)
                return fromFmt;
            
            return format switch
            {
                "date" => IrPrimitiveKind.Date,
                "date-time" => IrPrimitiveKind.DateTime,
                "time" => IrPrimitiveKind.Time,
                "uuid" or "guid" => IrPrimitiveKind.Uuid,
                "binary" => IrPrimitiveKind.Binary,
                "byte" => IrPrimitiveKind.ByteArray,
                _ => IrPrimitiveKind.String
            };
        }
        
        if (typeValue.HasFlag(JsonSchemaType.Number))
            return IrPrimitiveKind.Number;
        
        if (typeValue.HasFlag(JsonSchemaType.Integer))
        {
            if (TryMapSchemaFormatToPrimitiveKind(format, out var intFmt) &&
                intFmt is IrPrimitiveKind.Long or IrPrimitiveKind.Integer)
                return intFmt;
            return string.Equals(format, "int64", StringComparison.OrdinalIgnoreCase)
                ? IrPrimitiveKind.Long
                : IrPrimitiveKind.Integer;
        }
        
        if (typeValue.HasFlag(JsonSchemaType.Boolean))
            return IrPrimitiveKind.Boolean;
        
        return IrPrimitiveKind.String;
    }
    
    /// <summary>
    /// Извлекает enum'ы из компонентов
    /// </summary>
    private IReadOnlyList<IrEnum> ExtractEnums(OpenApiDocument document)
    {
        var enums = new List<IrEnum>();
        
        if (document.Components?.Schemas == null)
            return enums;
        
        foreach (var (schemaName, schema) in document.Components.Schemas)
        {
            // Enum должен иметь непустой список значений и тип string или integer
            if (schema.Enum == null || schema.Enum.Count == 0)
                continue;
            
            // Enum должен быть либо string, либо integer (без других типов)
            if (!schema.Type.HasValue)
                continue;
            
            var type = schema.Type.Value;
            var isStringEnum = type.HasFlag(JsonSchemaType.String) && !type.HasFlag(JsonSchemaType.Integer) && !type.HasFlag(JsonSchemaType.Number);
            var isIntegerEnum = type.HasFlag(JsonSchemaType.Integer) && !type.HasFlag(JsonSchemaType.String) && !type.HasFlag(JsonSchemaType.Number);
            
            if (!isStringEnum && !isIntegerEnum)
                continue;
            
            // Если есть Properties, это не enum, а модель с enum полем
            if (schema.Properties != null && schema.Properties.Count > 0)
                continue;
            
            var sanitizedName = _namingConverter.SanitizeIdentifier(schemaName);
            var enumModel = BuildEnum(sanitizedName, schema);
            enums.Add(enumModel);
        }
        
        return enums;
    }
    
    /// <summary>Recovers the literal positions when the OpenAPI reader omits JSON null from its enum list.</summary>
    /// <param name="schema">The enum declaration or a reference to it.</param>
    /// <returns>The original array only when it contains a dropped null, otherwise null.</returns>
    private static JsonArray? EnumSourceWithNull(IOpenApiSchema schema) =>
        schema.Enum is [{ Parent: JsonArray source }, ..] values && source.Count > values.Count &&
        source.Any(item => item is null) ? source : null;

    /// <summary>Disambiguates literal names without claiming an identifier belonging to a later member.</summary>
    /// <param name="literals">The non-null wire values in declaration order.</param>
    /// <returns>One unique identifier per literal, preserving every first occurrence.</returns>
    private string[] EnumMemberNames(IEnumerable<JsonNode> literals)
    {
        var names = literals.Select(value => _namingConverter.SanitizeIdentifier(value.ToString())).ToArray();
        var reserved = names.ToHashSet(StringComparer.Ordinal);
        if (reserved.Count == names.Length)
            return names;

        var suffixes = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < names.Length; index++)
        {
            var name = names[index];
            if (suffixes.TryAdd(name, 1))
                continue;
            var suffix = suffixes[name];
            do
                names[index] = name + "_" + (++suffix).ToString(CultureInfo.InvariantCulture);
            while (!reserved.Add(names[index]));
            suffixes[name] = suffix;
        }
        return names;
    }

    /// <summary>Builds the enum and associates optional member descriptions with their declared wire values.</summary>
    /// <param name="name">The normalized enum type name.</param>
    /// <param name="schema">The source enum schema and its optional x-enum-descriptions extension.</param>
    /// <returns>The language-independent enum declaration.</returns>
    /// <exception cref="InvalidOperationException">A declared numeric assertion cannot be represented exactly.</exception>
    private IrEnum BuildEnum(string name, IOpenApiSchema schema)
    {
        var values = new List<IrEnumValue>();
        var baseType = schema.Type.HasValue && schema.Type.Value.HasFlag(JsonSchemaType.Integer) 
            ? IrEnumBaseType.Integer 
            : IrEnumBaseType.String;
        
        if (schema.Enum != null)
        {
            var descriptions = schema.Extensions?.TryGetValue("x-enum-descriptions", out var extension) == true
                && extension is JsonNodeExtension json ? json.Node : null;
            var source = EnumSourceWithNull(schema);
            var memberNames = EnumMemberNames(schema.Enum);
            foreach (var enumValue in schema.Enum)
            {
                var wireName = enumValue.ToString() ?? "Unknown";
                var description = descriptions switch
                {
                    JsonObject byValue => byValue[wireName],
                    JsonArray ordered when ordered.Count == schema.Enum.Count => ordered[values.Count],
                    JsonArray ordered when ordered.Count == source?.Count => ordered[enumValue.GetElementIndex()],
                    _ => null
                };
                values.Add(new IrEnumValue
                {
                    Name = memberNames[values.Count],
                    Value = enumValue,
                    Description = description is JsonValue text && text.TryGetValue<string>(out var summary) ? summary : null
                });
            }
        }
        
        return new IrEnum
        {
            Name = name,
            Description = schema.Description,
            Values = values,
            BaseType = baseType,
            Constraints = ExtractConstraints(schema),
            OriginalSchema = schema
        };
    }
    
    /// <summary>Builds clients from the documented paths.</summary>
    /// <param name="document">The OpenAPI document being translated.</param>
    /// <param name="completeMediaTypes">Deferred translations of additional response schemas.</param>
    /// <param name="warnings">An optional diagnostic sink.</param>
    /// <returns>The operations grouped into clients.</returns>
    private IReadOnlyList<IrClient> ExtractClients(OpenApiDocument document, List<Action> completeMediaTypes, ICollection<string>? warnings = null)
    {
        var operations = new List<IrOperation>();
        
        if (document.Paths == null)
            return Array.Empty<IrClient>();
        
        foreach (var pathEntry in document.Paths)
        {
            var path = pathEntry.Key;
            var pathItem = pathEntry.Value;
            
            if (pathItem.Operations == null)
                continue;
            
            foreach (var operationEntry in pathItem.Operations)
            {
                var httpMethod = operationEntry.Key;
                var openApiOperation = operationEntry.Value;
                
                if (openApiOperation == null)
                    continue;
                
                var operation = BuildOperation(path, httpMethod, pathItem, openApiOperation, document, completeMediaTypes, warnings);
                operations.Add(operation);
            }
        }
        
        // Группируем операции по тегам (если есть) или создаем один клиент
        if (operations.Count == 0)
            return Array.Empty<IrClient>();
        
        var clients = new List<IrClient>();
        var operationsByTag = operations
            .Where(op => op.Tags != null && op.Tags.Count > 0)
            .GroupBy(op => op.Tags!.First())
            .ToList();
        
        // Клиенты по тегам
        foreach (var tagGroup in operationsByTag)
        {
            var clientName = _namingConverter.SanitizeIdentifier(tagGroup.Key);
            clients.Add(new IrClient
            {
                Name = clientName,
                Operations = tagGroup.ToList()
            });
        }
        
        // Операции без тегов или с пустыми тегами
        var operationsWithoutTags = operations
            .Where(op => op.Tags == null || op.Tags.Count == 0)
            .ToList();
        
        if (operationsWithoutTags.Count > 0)
        {
            clients.Add(new IrClient
            {
                Name = "ApiClient",
                Operations = operationsWithoutTags
            });
        }
        
        // Если все операции были сгруппированы по тегам, возвращаем клиенты по тегам
        // Иначе возвращаем один клиент со всеми операциями
        if (clients.Count == 0 && operations.Count > 0)
        {
            clients.Add(new IrClient
            {
                Name = "ApiClient",
                Operations = operations
            });
        }
        
        return clients;
    }
    
    /// <summary>
    /// Builds an HTTP operation with wire identities preserved across parameter locations.
    /// </summary>
    /// <param name="path">The original path template.</param>
    /// <param name="httpMethod">The operation's HTTP method.</param>
    /// <param name="pathItem">The path item declaring shared parameters.</param>
    /// <param name="openApiOperation">The operation-specific declarations.</param>
    /// <param name="document">The document used to resolve referenced schemas.</param>
    /// <param name="completeMediaTypes">Deferred translations of additional response schemas.</param>
    /// <param name="warnings">An optional diagnostic sink.</param>
    /// <returns>The operation and its generated parameter identifiers.</returns>
    private IrOperation BuildOperation(
        string path,
        HttpMethod httpMethod,
        IOpenApiPathItem pathItem,
        OpenApiOperation openApiOperation,
        OpenApiDocument document,
        List<Action> completeMediaTypes,
        ICollection<string>? warnings = null)
    {
        var operationId = openApiOperation.OperationId ?? 
            $"{httpMethod.Method.ToLowerInvariant()}{path.Replace("/", "").Replace("{", "").Replace("}", "")}";
        var methodName = _namingConverter.SanitizeIdentifier(operationId);

        // Parameter, body, and response diagnostics refine the operation context through WithContext.
        _ctx = new SchemaBuildContext
        {
            HttpMethod = httpMethod.Method.ToUpperInvariant(),
            Path = path,
            OperationId = operationId
        };

        // Operation-level parameters override path-level declarations with the same wire identity.
        var effectiveParameters = GetEffectiveParameters(pathItem, openApiOperation, methodName, warnings);
        var pathParameters = new List<IrParameter>();
        var queryParameters = new List<IrParameter>();
        var headerParameters = new List<IrParameter>();

        foreach (var parameter in effectiveParameters)
            {
                var role = parameter.In switch
                {
                    ParameterLocation.Path => SchemaRole.PathParameter,
                    ParameterLocation.Header => SchemaRole.HeaderParameter,
                    _ => SchemaRole.QueryParameter
                };
                var irParameter = WithContext(
                    new SchemaBuildContext(_ctx) { Role = role, ParameterName = parameter.Name },
                    () => BuildParameter(parameter, document));

                switch (parameter.In)
                {
                    case ParameterLocation.Path:
                        pathParameters.Add(irParameter);
                        break;
                    case ParameterLocation.Query:
                        queryParameters.Add(irParameter);
                        break;
                    case ParameterLocation.Header:
                        headerParameters.Add(irParameter);
                        break;
                }
        }

        EnsureUniqueParameterNames(methodName, [pathParameters, queryParameters, headerParameters], warnings);

        // Positional path formatters require parameters in the template's placeholder order.
        ReorderPathParametersToMatchPath(pathParameters, path);
        
        // Pass the operation ID to preserve contextual form model names.
        IrRequestBody? requestBody = null;
        if (openApiOperation.RequestBody != null)
        {
            requestBody = BuildRequestBody(openApiOperation.RequestBody, document, operationId);
        }
        
        // Preserve every response status and its payload type.
        var responses = new List<IrResponse>();
        if (openApiOperation.Responses != null)
        {
            foreach (var responseEntry in openApiOperation.Responses)
            {
                var statusCode = responseEntry.Key;
                var response = responseEntry.Value;
                
                var responseType = ExtractResponseType(response, statusCode, document);
                
                responses.Add(new IrResponse
                {
                    StatusCode = statusCode,
                    Type = responseType,
                    ContentTypes = response.Content?.Keys.ToArray() ?? [],
                    MediaTypes = ExtractResponseMediaTypes(response, statusCode, responseType, document, completeMediaTypes),
                    Headers = ExtractResponseHeaders(response, statusCode, document, completeMediaTypes),
                    Description = response.Description
                });
            }
        }
        
        return new IrOperation
        {
            MethodName = methodName,
            HttpMethod = httpMethod.Method.ToUpperInvariant(),
            Path = path,
            Summary = openApiOperation.Summary,
            Description = openApiOperation.Description,
            PathParameters = pathParameters,
            QueryParameters = queryParameters,
            HeaderParameters = headerParameters,
            RequestBody = requestBody,
            Responses = responses,
            Tags = openApiOperation.Tags?.Select(t => t.Name).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).ToList() ?? new List<string>()
        };
    }
    
    /// <summary>
    /// Merges path-level and operation-level parameters by wire location and name.
    /// </summary>
    /// <remarks>Only HTTP header names are case-insensitive. Operation parameters override path-level entries.</remarks>
    /// <param name="pathItem">The source path item.</param>
    /// <param name="openApiOperation">The operation providing overrides.</param>
    /// <param name="methodName">The generated method name used in diagnostics.</param>
    /// <param name="warnings">An optional sink for duplicate declaration diagnostics.</param>
    /// <returns>One effective parameter per wire identity, in declaration order.</returns>
    private static IReadOnlyList<IOpenApiParameter> GetEffectiveParameters(
        IOpenApiPathItem pathItem,
        OpenApiOperation openApiOperation,
        string methodName,
        ICollection<string>? warnings)
    {
        var byKey = new Dictionary<(ParameterLocation Location, string Name), IOpenApiParameter>();
        MergeParameterScope(pathItem.Parameters, byKey, methodName, warnings);
        MergeParameterScope(openApiOperation.Parameters, byKey, methodName, warnings);
        return byKey.Values.ToList();
    }

    /// <summary>
    /// Adds one declaration scope while diagnosing repeated wire identities within that scope.
    /// </summary>
    /// <param name="parameters">The parameter declarations in one scope.</param>
    /// <param name="destination">The merged parameters, updated with later declarations.</param>
    /// <param name="methodName">The generated method name used in diagnostics.</param>
    /// <param name="warnings">An optional diagnostic sink.</param>
    private static void MergeParameterScope(
        IEnumerable<IOpenApiParameter>? parameters,
        Dictionary<(ParameterLocation Location, string Name), IOpenApiParameter> destination,
        string methodName,
        ICollection<string>? warnings)
    {
        if (parameters == null)
            return;

        var seen = new HashSet<(ParameterLocation Location, string Name)>();
        foreach (var parameter in parameters)
        {
            if (parameter.Name == null || !parameter.In.HasValue)
                continue;

            var location = parameter.In.Value;
            var name = location == ParameterLocation.Header ? parameter.Name.ToUpperInvariant() : parameter.Name;
            var key = (location, name);
            if (!seen.Add(key))
                warnings?.Add($"Operation {methodName}: duplicate {location.ToString().ToLowerInvariant()} parameter '{parameter.Name}' (keeping last declaration).");

            destination[key] = parameter;
        }
    }

    /// <summary>
    /// Extracts wire names from a path template in placeholder order.
    /// </summary>
    /// <param name="path">The path template containing brace-delimited placeholders.</param>
    /// <returns>The placeholder names in their original case.</returns>
    private static IReadOnlyList<string> ExtractPathParameterNamesInOrder(string path)
    {
        var matches = PathParamRegex.Matches(path);
        var result = new List<string>(matches.Count);
        foreach (Match match in matches)
        {
            if (match.Success && match.Groups.Count > 1)
                result.Add(match.Groups[1].Value);
        }
        return result;
    }

    /// <summary>Matches brace-delimited OpenAPI path parameter names.</summary>
    private static readonly Regex PathParamRegex = new(@"\{([^}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// Orders parameters by their original wire names so positional path formatting stays correct.
    /// </summary>
    /// <param name="pathParameters">The parameters to reorder in place.</param>
    /// <param name="path">The source path template.</param>
    private static void ReorderPathParametersToMatchPath(List<IrParameter> pathParameters, string path)
    {
        if (pathParameters.Count == 0)
            return;

        var pathOrder = ExtractPathParameterNamesInOrder(path);
        if (pathOrder.Count == 0)
            return;

        var byName = pathParameters.ToDictionary(parameter => parameter.OriginalName, StringComparer.Ordinal);
        var reordered = new List<IrParameter>(pathParameters.Count);
        foreach (var name in pathOrder)
        {
            if (byName.Remove(name, out var parameter))
                reordered.Add(parameter);
        }

        // Invalid declarations absent from the template remain visible to downstream diagnostics.
        reordered.AddRange(byName.Values);
        pathParameters.Clear();
        pathParameters.AddRange(reordered);
    }

    /// <summary>
    /// Allocates distinct source identifiers without discarding distinct wire parameters.
    /// </summary>
    /// <remarks>
    /// Casing and separator conversion can merge otherwise distinct identifiers in generators.
    /// Reserve their camel-case equivalents across locations and append a deterministic suffix on collision.
    /// The original wire names always remain unchanged.
    /// </remarks>
    /// <param name="methodName">The generated method name used in diagnostics.</param>
    /// <param name="parameterGroups">The path, query, and header groups in allocation order.</param>
    /// <param name="warnings">An optional diagnostic sink; allocation is independent of its presence.</param>
    private void EnsureUniqueParameterNames(
        string methodName,
        IReadOnlyList<List<IrParameter>> parameterGroups,
        ICollection<string>? warnings)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameters in parameterGroups)
        {
            for (var index = 0; index < parameters.Count; index++)
            {
                var parameter = parameters[index];
                var name = parameter.Name;
                var suffix = 2;
                while (!names.Add(_namingConverter.ToCamelCase(name)))
                    name = parameter.Name + (suffix++).ToString(CultureInfo.InvariantCulture);

                if (name != parameter.Name)
                {
                    parameters[index] = new IrParameter(parameter) { Name = name };
                    warnings?.Add($"Operation {methodName}: parameter '{parameter.OriginalName}' uses identifier '{name}' to avoid a generated name collision.");
                }
            }
        }
    }

    /// <summary>Looks up a reusable parameter whose schema was not resolved by the reader.</summary>
    /// <param name="parameter">The parameter reference to resolve.</param>
    /// <param name="document">The owning document.</param>
    /// <returns>The component's direct or media schema, or null when it has none.</returns>
    private static IOpenApiSchema? ResolveParameterSchemaFromReference(IOpenApiParameter parameter, OpenApiDocument document)
    {
        if (parameter.Schema != null) return null;
        if (document.Components?.Parameters == null) return null;

        string? refId = null;
        if (parameter is OpenApiParameterReference paramRef)
            refId = paramRef.Reference?.Id;

        if (string.IsNullOrEmpty(refId) || !document.Components.Parameters.TryGetValue(refId, out var resolved))
            return null;

        return resolved.Schema ?? resolved.Content?.Values.FirstOrDefault()?.Schema;
    }

    /// <summary>
    /// Builds a parameter contract preserving its wire identity, schema constraints, and normalized serialization metadata.
    /// </summary>
    /// <param name="parameter">The source parameter, including location-specific style and explode defaults.</param>
    /// <param name="document">The document used to resolve referenced parameter schemas.</param>
    /// <returns>The language-independent parameter contract.</returns>
    /// <exception cref="InvalidOperationException">The reader supplies an unrecognized serialization style.</exception>
    private IrParameter BuildParameter(IOpenApiParameter parameter, OpenApiDocument document)
    {
        var name = _namingConverter.SanitizeIdentifier(parameter.Name ?? "param");
        var defaultSchema = new OpenApiSchema { Type = JsonSchemaType.String };
        var schema = parameter.Schema ?? parameter.Content?.Values.FirstOrDefault()?.Schema
            ?? ResolveParameterSchemaFromReference(parameter, document) ?? defaultSchema;
        var type = BuildType(schema, document);
        var constraints = ExtractConstraints(schema);
        var isRequired = parameter.Required;
        
        return new IrParameter
        {
            Name = name,
            // Keep the wire name even when source identifier sanitization changes punctuation.
            OriginalName = parameter.Name ?? name,
            Type = type,
            IsRequired = isRequired,
            // Parameter-level description wins; otherwise fall back to the parameter's schema description
            // (some OpenAPI emitters put it there). Then the default comes from the parameter's schema.
            Description = !string.IsNullOrWhiteSpace(parameter.Description) ? parameter.Description : schema.Description,
            DefaultValue = constraints?.DefaultValue,
            Constraints = constraints,
            Style = NormalizeParameterStyle(parameter),
            Explode = parameter.Explode,
        };
    }

    /// <summary>Maps the reader's effective parameter style into the SDK-independent IR vocabulary.</summary>
    /// <param name="parameter">The source parameter whose location supplies an omitted style's default.</param>
    /// <returns>The normalized serialization style.</returns>
    /// <exception cref="InvalidOperationException">The reader supplies a style absent from the shared IR vocabulary.</exception>
    private static IrParameterStyle NormalizeParameterStyle(IOpenApiParameter parameter)
    {
        var style = parameter.Style ?? (parameter.In is ParameterLocation.Query or ParameterLocation.Cookie
            ? ParameterStyle.Form
            : ParameterStyle.Simple);
        return TranslateStyle(style, parameter.Name);
    }

    /// <summary>Shares the reader-to-IR style mapping between parameters and response headers.</summary>
    /// <param name="style">The explicit or default serialization style.</param>
    /// <param name="name">The wire name used for diagnostics.</param>
    /// <returns>The equivalent serialization style.</returns>
    /// <exception cref="InvalidOperationException">The style is absent from the shared IR vocabulary.</exception>
    private static IrParameterStyle TranslateStyle(ParameterStyle style, string? name)
    {
        return style switch
        {
            ParameterStyle.Matrix => IrParameterStyle.Matrix,
            ParameterStyle.Label => IrParameterStyle.Label,
            ParameterStyle.Form => IrParameterStyle.Form,
            ParameterStyle.Simple => IrParameterStyle.Simple,
            ParameterStyle.SpaceDelimited => IrParameterStyle.SpaceDelimited,
            ParameterStyle.PipeDelimited => IrParameterStyle.PipeDelimited,
            ParameterStyle.DeepObject => IrParameterStyle.DeepObject,
            ParameterStyle.Cookie => IrParameterStyle.Cookie,
            _ => throw new InvalidOperationException($"Parameter '{name}' has unsupported serialization style '{style}'."),
        };
    }
    
    /// <summary>Builds a request-body contract with presence controlled only by requestBody.required.</summary>
    /// <param name="requestBody">The request-body presence and media-type contract.</param>
    /// <param name="document">The OpenAPI document used to resolve referenced schemas.</param>
    /// <param name="operationId">The optional operation identity used to name inline form models.</param>
    /// <returns>The body contract whose required flag is independent of its model's required properties.</returns>
    private IrRequestBody BuildRequestBody(IOpenApiRequestBody requestBody, OpenApiDocument document, string? operationId = null)
    {
        // Keep the selected representation consistent with existing request-body consumers.
        var contentType = requestBody.Content?.Keys.FirstOrDefault();
        var content = contentType != null && requestBody.Content != null
            ? requestBody.Content[contentType]
            : null;
        
        var schema = content?.Schema;
        
        var mediaType = IrRequestBody.NormalizeMediaType(contentType);
        var isMultipart = mediaType == "multipart/form-data";
        var isForm = isMultipart || mediaType == "application/x-www-form-urlencoded";
        var propertyContext = isForm && !string.IsNullOrEmpty(operationId)
            ? new PropertyContext { IsForm = true, OperationId = operationId }
            : null;

        var type = WithContext(
            new SchemaBuildContext(_ctx) { Role = SchemaRole.RequestBody, ContentType = contentType },
            () => isMultipart && schema != null
                ? BuildMultipartRequestType(schema, document, propertyContext)
                : BuildMediaValue(schema, contentType, document, propertyContext))
            ?? new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        
        return new IrRequestBody
        {
            Type = type,
            IsRequired = requestBody.Required,
            ContentType = contentType,
            Description = requestBody.Description
        };
    }

    /// <summary>Builds a form-specific model when top-level parts contain files.</summary>
    /// <param name="schema">The inline or referenced multipart request schema.</param>
    /// <param name="document">The document declaring referenced form members.</param>
    /// <param name="propertyContext">The operation naming context for the form model.</param>
    /// <returns>A reference to the form-specific model, or the ordinary type for a form without file parts.</returns>
    /// <exception cref="InvalidOperationException">A composed form redeclares a field or has cyclic inheritance.</exception>
    private IrType BuildMultipartRequestType(IOpenApiSchema schema, OpenApiDocument document, PropertyContext? propertyContext)
    {
        var declarations = MultipartDeclarations(schema, new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance)).ToArray();
        if (!declarations.Any(declaration => declaration.Properties?.Values.Any(ContainsMultipartFile) == true))
            return BuildValueType(schema, document, propertyContext);

        var name = GenerateInlineModelNameFromContext(propertyContext);
        var fields = declarations.SelectMany(declaration => ExtractProperties(declaration, document, name, multipart: true)).ToArray();
        ApplyRequiredNames(fields, declarations);
        var duplicate = fields.GroupBy(field => field.OriginalName, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Multipart field '{duplicate.Key}' is declared more than once — at {_ctx.Describe()}");

        var constraints = ExtractConstraints(schema);
        _inlineModels.Add(name, new IrModel
        {
            Name = name,
            Description = schema.Description ?? _schemaResolver.ResolveSchema(schema).Description,
            Properties = fields,
            Constraints = constraints,
            OriginalSchema = schema
        });
        IrType type = new IrModelReference { ModelName = name };
        if (SchemaAllowsJsonNull(_schemaResolver.ResolveSchema(schema)))
            type = IrCompositionNormalizer.WrapNullable(type);
        return type.WithConstraints(constraints);
    }

    /// <summary>Enumerates top-level field declarations before flattening the multipart form.</summary>
    /// <param name="schema">The current structural declaration or reference.</param>
    /// <param name="ancestors">The resolved schemas along the current inheritance path.</param>
    /// <returns>The declarations in composition order, ending with the current declaration.</returns>
    /// <exception cref="InvalidOperationException">The same resolved schema recurs within its inheritance path.</exception>
    private IEnumerable<IOpenApiSchema> MultipartDeclarations(IOpenApiSchema schema, HashSet<IOpenApiSchema> ancestors)
    {
        var declaration = _schemaResolver.ResolveSchema(schema);
        if (!ancestors.Add(declaration))
            throw new InvalidOperationException($"Cyclic multipart form inheritance — at {_ctx.Describe()}");

        foreach (var parent in declaration.AllOf ?? [])
        {
            foreach (var inherited in MultipartDeclarations(parent, ancestors))
                yield return inherited;
        }

        ancestors.Remove(declaration);
        yield return declaration;
    }

    /// <summary>Detects a binary file part or an array of binary file parts, including schema references.</summary>
    /// <param name="schema">The OpenAPI schema for a named multipart field.</param>
    /// <returns>Whether this field carries files rather than ordinary JSON or scalar values.</returns>
    private bool ContainsMultipartFile(IOpenApiSchema schema)
    {
        var part = _schemaResolver.ResolveSchema(schema);
        var type = part.Type & ~JsonSchemaType.Null;
        if (type == JsonSchemaType.Array && part.Items is { } item)
        {
            part = _schemaResolver.ResolveSchema(item);
            type = part.Type & ~JsonSchemaType.Null;
        }

        return type == JsonSchemaType.String && NormalizePrimitiveFormat(part.Format) == "binary";
    }

    /// <summary>Changes binary multipart values into file values while retaining array and nullability metadata.</summary>
    /// <param name="type">The preexisting structural type of the field.</param>
    /// <param name="schema">The resolved part schema used to resolve array item aliases.</param>
    /// <param name="document">The source document for array item schemas.</param>
    /// <returns>The file type, or the equivalent array or nullable wrapper around it.</returns>
    private IrType LowerMultipartFile(IrType type, IOpenApiSchema schema, OpenApiDocument document) => type switch
    {
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary } binary => new IrPrimitiveType(binary) { PrimitiveKind = IrPrimitiveKind.File },
        IrArrayType array when schema.Items is { } item => new IrArrayType(array)
        {
            ElementType = LowerMultipartFile(
                array.ElementType is IrModelReference ? BuildValueType(_schemaResolver.ResolveSchema(item), document) : array.ElementType,
                _schemaResolver.ResolveSchema(item), document)
        },
        IrNullableType nullable => new IrNullableType(nullable) { InnerType = LowerMultipartFile(nullable.InnerType, schema, document) },
        _ => type
    };
    
    /// <summary>Infers raw body types from their media declaration and preserves constraints on an explicit schema.</summary>
    /// <param name="schema">The optional request or response schema.</param>
    /// <param name="contentType">The unmodified media declaration.</param>
    /// <param name="document">The containing document.</param>
    /// <param name="propertyContext">The optional naming context for a form.</param>
    /// <returns>The translated payload, or null when the declaration supplies no type information.</returns>
    /// <exception cref="InvalidOperationException">A declared schema cannot be translated.</exception>
    private IrType? BuildMediaValue(IOpenApiSchema? schema, string? contentType, OpenApiDocument document,
        PropertyContext? propertyContext = null)
    {
        var media = IrRequestBody.NormalizeMediaType(contentType);
        if (schema is null)
            return media switch
            {
                "application/octet-stream" => BuildPrimitiveType(JsonSchemaType.String, "binary"),
                "text/plain" => BuildPrimitiveType(JsonSchemaType.String, null),
                _ => null
            };

        var type = BuildValueType(schema, document, propertyContext);
        if (media != "application/octet-stream")
            return type;
        if (type is IrModelReference)
        {
            var target = ResolveValueShape(schema);
            if ((target.Type & ~JsonSchemaType.Null) == JsonSchemaType.String &&
                target.Enum is not { Count: > 0 } && string.IsNullOrWhiteSpace(target.Format))
                type = BuildValueType(target, document, propertyContext).WithConstraints(type.Constraints);
        }
        return AsRawBinary(type);
    }

    /// <summary>Interprets an unformatted string in an octet stream as bytes through presence wrappers.</summary>
    /// <param name="type">The value translated from the media schema.</param>
    /// <returns>The binary representation, preserving constraints and any explicit non-string format.</returns>
    private static IrType AsRawBinary(IrType type) => type switch
    {
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String, Format: null } text =>
            new IrPrimitiveType(text) { PrimitiveKind = IrPrimitiveKind.Binary, Format = "binary" },
        IrNullableType nullable => new IrNullableType(nullable) { InnerType = AsRawBinary(nullable.InnerType) },
        IrOptionalType optional => new IrOptionalType(optional) { InnerType = AsRawBinary(optional.InnerType) },
        _ => type
    };

    /// <summary>Extracts the payload of the first declared response representation.</summary>
    /// <param name="response">The OpenAPI response for the current status.</param>
    /// <param name="statusCode">The declared response status.</param>
    /// <param name="document">The OpenAPI document used to resolve the payload schema.</param>
    /// <returns>The type explicitly declared by the schema or inferred from a raw media declaration.</returns>
    private IrType? ExtractResponseType(IOpenApiResponse response, string statusCode, OpenApiDocument document)
    {
        var content = response.Content?.FirstOrDefault();
        var schema = content.HasValue ? content.Value.Value?.Schema : null;

        return WithContext(
            new SchemaBuildContext(_ctx) { Role = SchemaRole.Response, StatusCode = statusCode, ContentType = content?.Key },
            () => BuildMediaValue(schema, content?.Key, document));
    }

    /// <summary>Retains each response representation without changing the primary body selected by existing generators.</summary>
    /// <param name="response">The response supplying the media declarations.</param>
    /// <param name="statusCode">The status used for diagnostics.</param>
    /// <param name="primaryType">The body type already translated from the first media declaration.</param>
    /// <param name="document">The document used to resolve schemas.</param>
    /// <param name="completeMediaTypes">The actions run after existing inline model names have been allocated.</param>
    /// <returns>The representations in document order, populated before the IR is returned.</returns>
    private IReadOnlyList<IrResponseMediaType> ExtractResponseMediaTypes(IOpenApiResponse response, string statusCode,
        IrType? primaryType, OpenApiDocument document, List<Action> completeMediaTypes)
    {
        if (response.Content is not { Count: > 0 } content)
            return [];

        var primary = content.First();
        var media = new List<IrResponseMediaType>(content.Count)
        {
            new() { Name = primary.Key, Type = primaryType, InlineSchema = primary.Value?.Schema as OpenApiSchema }
        };
        if (content.Count > 1)
        {
            var responseContext = new SchemaBuildContext(_ctx) { Role = SchemaRole.Response, StatusCode = statusCode };
            completeMediaTypes.Add(() =>
            {
                foreach (var (name, representation) in content.Skip(1))
                {
                    var schema = representation?.Schema;
                    var sameEncoding = (IrRequestBody.NormalizeMediaType(name) == "application/octet-stream") ==
                                       (IrRequestBody.NormalizeMediaType(primary.Key) == "application/octet-stream");
                    var type = schema is not null && sameEncoding && ReferenceEquals(primary.Value?.Schema, schema)
                        ? primaryType
                        : WithContext(new SchemaBuildContext(responseContext) { ContentType = name },
                            () => BuildMediaValue(schema, name, document));
                    media.Add(new IrResponseMediaType { Name = name, Type = type, InlineSchema = schema as OpenApiSchema });
                }
            });
        }

        return media;
    }

    /// <summary>Extracts typed response headers without consuming inline names reserved for operation bodies.</summary>
    /// <param name="response">The OpenAPI response supplying the header declarations.</param>
    /// <param name="statusCode">The declared status used in diagnostics.</param>
    /// <param name="document">The owning document used for reference resolution.</param>
    /// <param name="completeMediaTypes">Deferred translations run after the primary representations are allocated.</param>
    /// <returns>The declared headers, excluding Content-Type which is defined by the response content keys.</returns>
    private IReadOnlyList<IrResponseHeader> ExtractResponseHeaders(IOpenApiResponse response, string statusCode,
        OpenApiDocument document, List<Action> completeMediaTypes)
    {
        if (response.Headers is not { Count: > 0 } declarations)
            return [];

        var headers = new List<IrResponseHeader>(declarations.Count);
        var context = new SchemaBuildContext(_ctx) { Role = SchemaRole.Response, StatusCode = statusCode };
        completeMediaTypes.Add(() =>
        {
            foreach (var (name, header) in declarations)
            {
                if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                    continue;

                var schema = header.Schema ?? header.Content?.Values.FirstOrDefault()?.Schema;
                headers.Add(new IrResponseHeader
                {
                    Name = name,
                    Description = header.Description ?? schema?.Description,
                    IsRequired = header.Required,
                    Style = TranslateStyle(header.Style ?? ParameterStyle.Simple, name),
                    Explode = header.Explode,
                    ContentType = header.Schema is null ? header.Content?.Keys.FirstOrDefault() : null,
                    Type = schema is null ? null : WithContext(
                        new SchemaBuildContext(context) { PropertyPath = ["headers", name] },
                        () => BuildValueType(schema, document, new PropertyContext { PropertyName = name }))
                });
            }
        });
        return headers;
    }
    
    /// <summary>
    /// Reserves an inline model name without overwriting another inline or declared type.
    /// </summary>
    /// <remarks>Preserves the historical simple name when free, then uses contextual and numeric disambiguation.</remarks>
    /// <param name="propertyContext">Optional property or form information used for readable names.</param>
    /// <returns>A unique name reserved before recursively constructing the inline model.</returns>
    private string GenerateInlineModelNameFromContext(PropertyContext? propertyContext)
    {
        string name;
        if (propertyContext?.IsForm == true && !string.IsNullOrEmpty(propertyContext.OperationId))
        {
            var operationIdPascal = _namingConverter.ToPascalCase(propertyContext.OperationId);
            name = _namingConverter.SanitizeIdentifier($"{operationIdPascal}FormModel");
        }
        else if (!string.IsNullOrEmpty(propertyContext?.PropertyName))
        {
            var propertyNamePascal = _namingConverter.ToPascalCase(propertyContext.PropertyName);
            name = _namingConverter.SanitizeIdentifier($"{propertyNamePascal}InlineModel");
        }
        else
        {
            name = _namingConverter.SanitizeIdentifier($"InlineModel{_inlineModelCounter++}");
        }

        if (_allocatedTypeNames.Add(_namingConverter.ToPascalCase(name)))
            return name;

        var owner = _ctx.RootModelName ?? _ctx.OperationId ?? propertyContext?.ParentModelName;
        var propertyPath = string.Concat(_ctx.PropertyPath.Select(_namingConverter.ToPascalCase));
        var contextualName = string.IsNullOrEmpty(owner)
            ? name
            : _namingConverter.SanitizeIdentifier(owner + (propertyPath.Length == 0 ? name : propertyPath + "InlineModel"));
        var candidate = contextualName;
        var suffix = 2;
        while (!_allocatedTypeNames.Add(_namingConverter.ToPascalCase(candidate)))
            candidate = contextualName + (suffix++).ToString(CultureInfo.InvariantCulture);

        return candidate;
    }

    /// <summary>
    /// Возвращает оригинальное имя схемы из ссылки или через resolver, без преобразования регистра.
    /// </summary>
    private string? GetSchemaNameRaw(IOpenApiSchema schema)
    {
        if (schema is IOpenApiReferenceHolder<OpenApiSchema, IOpenApiSchema, JsonSchemaReference> refHolder)
        {
            var reference = refHolder.Reference;
            if (reference != null && !string.IsNullOrEmpty(reference.Id))
                return reference.Id;
        }

        var schemaName = _schemaResolver.GetSchemaName(schema, string.Empty);
        if (!string.IsNullOrEmpty(schemaName) && schemaName != "object")
            return schemaName;

        return null;
    }
}
