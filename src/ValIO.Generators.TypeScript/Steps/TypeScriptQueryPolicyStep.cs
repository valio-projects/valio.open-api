using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Validates opt-in React query policy against the finalized operation and response declarations.</summary>
public sealed class TypeScriptQueryPolicyStep : ICodeGenerationStep
{
    /// <summary>Gets the stable policy validation step identity.</summary>
    /// <value>The TypeScript-only policy validation step name.</value>
    public string Name => "typescript-query-policy";

    /// <summary>Gets the order before models or operation files are emitted.</summary>
    /// <value>Six, immediately after transport resolution.</value>
    public int Order => 6;

    /// <inheritdoc />
    public bool ShouldExecute(GenerationContext context) => context.PluginOptions is TypeScriptGenerationOptions options
        && (options.ReadOnlyOperations is null || options.CursorPagination is null || options.QueryErrorMessages is null
            || options.ReadOnlyOperations.Count > 0 || options.CursorPagination.Count > 0 || options.QueryErrorMessages.Count > 0);

    /// <inheritdoc />
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var options = (TypeScriptGenerationOptions)context.PluginOptions!;
        var shapeErrors = TypeScriptQueryPolicy.ShapeErrors(options);
        if (shapeErrors.Count > 0) throw new InvalidOperationException(string.Join(" ", shapeErrors));
        if (!context.Configuration.GenerateClients || options.QueryWrapper is not ("tanstack-react" or "tanstack" or "react-query"))
            throw new InvalidOperationException("Explicit TypeScript query policies require generated TanStack React clients.");

        var operations = context.IrDocument.Clients.SelectMany(client => client.Operations)
            .GroupBy(operation => operation.OriginalMethodName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        foreach (var id in options.ReadOnlyOperations)
        {
            ct.ThrowIfCancellationRequested();
            var operation = RequireOperation(operations, id);
            if (operation.HttpMethod != "POST")
                throw InvalidPolicy(id, "readOnlyOperations overrides POST operations only");
            if (operation.RequestBody is { } body && !SupportsJsonCacheIdentity(context.DocumentContext, body))
                throw InvalidPolicy(id, "read-only POST caching supports JSON bodies only; form and binary payloads require explicit content identity");
        }
        foreach (var (id, pagination) in options.CursorPagination)
        {
            ct.ThrowIfCancellationRequested();
            var operation = RequireOperation(operations, id);
            if (operation.HttpMethod != "GET" && (operation.HttpMethod != "POST" || TypeScriptQueryPolicy.IsMutation(operation, options)))
                throw InvalidPolicy(id, "cursor pagination requires GET or an explicitly read-only POST");
            var parameters = operation.QueryParameters.Where(parameter => parameter.OriginalName == pagination.CursorParameter).ToArray();
            if (parameters.Length != 1 || parameters[0].IsRequired || parameters[0].Type is not IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String })
                throw InvalidPolicy(id, "cursorParameter must identify one optional string query parameter");

            var responses = operation.Responses.Where(response => response.StatusCode.Length == 3 && response.StatusCode[0] == '2').ToArray();
            if (responses.Length == 0 || responses.Any(response => response.Type is null
                || !PathHasType(context.DocumentContext, response.Type, pagination.NextCursorPath, IrPrimitiveKind.String)
                || pagination.HasMorePath is not null && !PathHasType(context.DocumentContext, response.Type, pagination.HasMorePath, IrPrimitiveKind.Boolean)))
                throw InvalidPolicy(id, "every successful response must establish the configured cursor and optional continuation paths");
        }
        foreach (var id in options.QueryErrorMessages.Keys)
        {
            ct.ThrowIfCancellationRequested();
            var operation = RequireOperation(operations, id);
            if (TypeScriptQueryPolicy.IsMutation(operation, options))
                throw InvalidPolicy(id, "queryErrorMessages applies only to query operations");
            if (!operation.Responses.Any(response => response.Type is not null))
                throw InvalidPolicy(id, "queryErrorMessages requires a generated discriminated response rather than a bodyless operation");
        }
        return Task.CompletedTask;
    }

    /// <summary>Confirms that native JSON serialization and the query-key hash describe the same supported body family.</summary>
    /// <param name="context">The finalized model and enum declarations.</param>
    /// <param name="body">The declared request body.</param>
    /// <returns>True for ordinary JSON media types without binary or form values.</returns>
    private static bool SupportsJsonCacheIdentity(IrDocumentContext context, IrRequestBody body)
    {
        var mediaType = body.ContentType?.Split(';', 2)[0].Trim();
        if (mediaType is not null && !mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            && !(mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase) && mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
            return false;
        var remaining = 4096;
        return IsJsonType(context, body.Type, new HashSet<string>(StringComparer.Ordinal), ref remaining);
    }

    /// <summary>Rejects native binary values that stable JSON cache hashing cannot distinguish by content.</summary>
    /// <param name="context">The finalized declaration index.</param>
    /// <param name="type">The request body type or a nested constituent.</param>
    /// <param name="models">The already inspected model names, allowing finite recursive JSON declarations.</param>
    /// <param name="remaining">The shared bound on examined type nodes.</param>
    /// <returns>True when every reachable supported value family has JSON-compatible identity.</returns>
    private static bool IsJsonType(IrDocumentContext context, IrType type, HashSet<string> models, ref int remaining)
    {
        if (--remaining < 0) return false;
        switch (type)
        {
            case IrPrimitiveType primitive:
                return primitive.PrimitiveKind is not (IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File);
            case IrNullableType nullable:
                return IsJsonType(context, nullable.InnerType, models, ref remaining);
            case IrOptionalType optional:
                return IsJsonType(context, optional.InnerType, models, ref remaining);
            case IrArrayType array:
                return IsJsonType(context, array.ElementType, models, ref remaining);
            case IrDictionaryType dictionary:
                return IsJsonType(context, dictionary.KeyType, models, ref remaining) && IsJsonType(context, dictionary.ValueType, models, ref remaining);
            case IrUnionType union:
                foreach (var branch in union.Types)
                    if (!IsJsonType(context, branch, models, ref remaining)) return false;
                return true;
            case IrIntersectionType intersection:
                foreach (var branch in intersection.Types)
                    if (!IsJsonType(context, branch, models, ref remaining)) return false;
                return true;
            case IrModelReference reference:
                if (context.EnumsByName.ContainsKey(reference.ModelName) || !models.Add(reference.ModelName)) return true;
                if (!context.ModelsByName.TryGetValue(reference.ModelName, out var model)) return false;
                foreach (var property in model.Properties)
                    if (!IsJsonType(context, property.Type, models, ref remaining)) return false;
                if (model.Composition is not null)
                    foreach (var branch in model.Composition.Types)
                        if (!IsJsonType(context, branch, models, ref remaining)) return false;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Finds one exact original operation ID without heuristic fallback.</summary>
    /// <param name="operations">The finalized operation groups.</param>
    /// <param name="id">The configured original operation ID.</param>
    /// <returns>The unique matching operation.</returns>
    /// <exception cref="InvalidOperationException">The operation ID is unknown or ambiguous.</exception>
    private static IrOperation RequireOperation(IReadOnlyDictionary<string, IrOperation[]> operations, string id)
    {
        if (!operations.TryGetValue(id, out var values) || values.Length != 1)
            throw InvalidPolicy(id, "operation ID must match one finalized operation");
        return values[0];
    }

    /// <summary>Builds a bounded actionable error for a validated policy identifier.</summary>
    /// <param name="id">The control-free configured operation ID.</param>
    /// <param name="reason">A fixed policy validation reason.</param>
    /// <returns>The invalid configuration exception.</returns>
    private static InvalidOperationException InvalidPolicy(string id, string reason) =>
        new($"Invalid TypeScript query policy for operation '{id}': {reason}.");

    /// <summary>Validates one schema-backed path through nullable and union wrappers.</summary>
    /// <param name="context">The immutable declaration index.</param>
    /// <param name="type">The response body type.</param>
    /// <param name="path">The validated dot-separated property path.</param>
    /// <param name="expected">The required terminal primitive kind.</param>
    /// <returns>True when every non-null alternative proves the same supported path.</returns>
    private static bool PathHasType(IrDocumentContext context, IrType type, string path, IrPrimitiveKind expected)
    {
        var remaining = 1024;
        return Visit(context, type, path.Split('.'), 0, expected, new HashSet<string>(StringComparer.Ordinal), ref remaining);
    }

    /// <summary>Traverses one bounded response type branch without interpreting arrays or arbitrary maps as fields.</summary>
    /// <param name="context">The immutable declaration index.</param>
    /// <param name="type">The type at the current path position.</param>
    /// <param name="parts">The validated field-name components.</param>
    /// <param name="index">The next component to resolve.</param>
    /// <param name="expected">The required terminal primitive kind.</param>
    /// <param name="active">The current alias traversal stack.</param>
    /// <param name="remaining">The shared bound on examined type nodes.</param>
    /// <returns>True when the branch proves a supported terminal type.</returns>
    private static bool Visit(IrDocumentContext context, IrType type, string[] parts, int index, IrPrimitiveKind expected, HashSet<string> active, ref int remaining)
    {
        if (--remaining < 0) return false;
        switch (type)
        {
            case IrNullableType nullable:
                return Visit(context, nullable.InnerType, parts, index, expected, active, ref remaining);
            case IrOptionalType optional:
                return Visit(context, optional.InnerType, parts, index, expected, active, ref remaining);
            case IrUnionType union:
                var branches = union.Types.Where(branch => branch is not IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null }).ToArray();
                if (branches.Length == 0) return false;
                foreach (var branch in branches)
                    if (!Visit(context, branch, parts, index, expected, active, ref remaining)) return false;
                return true;
            case IrPrimitiveType primitive:
                return index == parts.Length && primitive.PrimitiveKind == expected;
            case IrModelReference reference:
                var key = reference.ModelName + ":" + index;
                if (!active.Add(key) || !context.ModelsByName.TryGetValue(reference.ModelName, out var model)) return false;
                try
                {
                    if (index == parts.Length) return false;
                    var matches = model.Properties.Where(property => property.OriginalName == parts[index]).ToArray();
                    if (matches.Length != 1 || matches[0].Name != matches[0].OriginalName) return false;
                    return Visit(context, matches[0].Type, parts, index + 1, expected, active, ref remaining);
                }
                finally { active.Remove(key); }
            default:
                return false;
        }
    }
}
