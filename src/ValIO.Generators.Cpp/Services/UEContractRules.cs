using System.Globalization;
using System.Text;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Services;

/// <summary>Describes a public rule group and its original wire contract.</summary>
/// <param name="Symbol">An identifier unique within the Unreal module, including under FName comparison.</param>
/// <param name="WireName">Unmodified property or parameter spelling.</param>
/// <param name="Type">The concrete schema used by Unreal's native and reflected code.</param>
/// <param name="Required">Whether the key must be supplied, independent of nullability.</param>
/// <param name="Format">The original scalar format when present.</param>
/// <param name="Constraints">The owner's standardized validation metadata.</param>
/// <param name="DefaultValue">The schema default or a parameter-specific default supplied by an IR producer.</param>
internal sealed record UEContractField(string Symbol, string WireName, IrType Type, bool Required,
    string? Format, IrPropertyConstraints Constraints, object? DefaultValue);

/// <summary>Indexes schema owners once per generation plan so all independently generated files share native identifiers.</summary>
/// <remarks>
/// An identical range on two unrelated fields still receives two public names. Resolving a shared alias keeps
/// its original owner as the reference target. No cache survives a generator request or crosses modules.
/// </remarks>
internal sealed class UEContractRules
{
    /// <summary>Associates each declaration with its source metadata, preserving unrelated but equal ranges.</summary>
    private readonly Dictionary<IrPropertyConstraints, UEContractField> _bindings = new(ReferenceEqualityComparer.Instance);

    /// <summary>Also indexes copied operation parameters whose producer stores the default outside Constraints.</summary>
    private readonly Dictionary<IrParameter, UEContractField> _arguments = new(ReferenceEqualityComparer.Instance);

    /// <summary>Canonical rule accessors for repeated primitive HTTP response headers in this module.</summary>
    private readonly List<(IrResponseHeader Header, UEContractField Field, IrOperation Owner)> _responseHeaders = [];

    /// <summary>Retains native validators only for identical scalar checks used by several operations.</summary>
    private readonly SortedDictionary<string, IrResponseHeader> _headerReaders = new(StringComparer.Ordinal);

    /// <summary>Gets the module-private header readers in stable symbol order.</summary>
    /// <value>Each reader is shared by wire name, presence, style, format and constraints.</value>
    internal IReadOnlyDictionary<string, IrResponseHeader> HeaderReaders => _headerReaders;

    /// <summary>Looks up the native reader for a repeated scalar header.</summary>
    /// <param name="header">The resolved response declaration.</param>
    /// <returns>The private function name, or null when the check belongs to this endpoint only.</returns>
    internal string? HeaderReader(IrResponseHeader header) =>
        _headerReaders.FirstOrDefault(pair => SameHeader(pair.Value, header)).Key;

    /// <summary>Identifies scalar fields for which no JSON value needs to be allocated.</summary>
    /// <param name="header">The original encoding and style.</param>
    /// <param name="type">The concrete Unreal schema.</param>
    /// <returns>The unwrapped text-compatible scalar or null for a compound wire codec.</returns>
    internal static IrPrimitiveType? TextHeader(IrResponseHeader header, IrType? type)
    {
        if (type is null || header.Style != IrParameterStyle.Simple) return null;
        var media = header.ContentType?.Split(';', 2)[0].Trim();
        if (media is not null && !media.Equals("text/plain", StringComparison.OrdinalIgnoreCase)) return null;
        return UETypeMapper.ValueType(type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or
            IrPrimitiveKind.Uuid or IrPrimitiveKind.Date or IrPrimitiveKind.DateTime or IrPrimitiveKind.Time } scalar
            ? scalar : null;
    }

    /// <summary>Compares wire contracts, excluding descriptive prose and retaining presence and schema limits.</summary>
    /// <param name="a">The first declared header.</param>
    /// <param name="b">Another declaration being considered for shared validation.</param>
    /// <returns>True when both declarations enforce the same checks.</returns>
    internal static bool SameHeader(IrResponseHeader a, IrResponseHeader b) =>
        ReferenceEquals(a, b) || a.Name == b.Name && a.IsRequired == b.IsRequired && a.Style == b.Style &&
        a.Explode == b.Explode && a.ContentType == b.ContentType &&
        IrTypeComparer.AreSemanticallyEqual(a.Type, b.Type, ignorePresence: false);

    /// <summary>Tracks FName-insensitive collisions between generated symbols.</summary>
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Holds the stable declaration order used by Unreal's header tool and the native compiler.</summary>
    private readonly List<UEContractField> _fields = [];

    /// <summary>Constructs an unbound resolver for standalone type projection without file generation.</summary>
    internal UEContractRules() { }

    /// <summary>Walks models, parameters, body schemas, response representations and headers.</summary>
    /// <param name="mapper">The resolver used by the DTO and endpoint builders.</param>
    /// <param name="options">The module export symbol and generation options.</param>
    /// <param name="models">Whether the pipeline generates model declarations.</param>
    /// <param name="clients">Whether the pipeline generates endpoint declarations.</param>
    /// <exception cref="NotSupportedException">Two generated declarations would share an Unreal type or output path.</exception>
    internal UEContractRules(UETypeMapper mapper, CppGenerationOptions options, bool models, bool clients)
    {
        var prefix = options.ModuleApiMacro;
        if (prefix.EndsWith("_API", StringComparison.OrdinalIgnoreCase))
            prefix = prefix[..^4];
        var document = mapper.DocumentContext.Document;
        var naming = new UENamingConvention();
        Stem = AvailableStem(Identifier(prefix, "ValIOGenerated") + "Rules", document, naming);
        var typeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (models || clients)
        {
            foreach (var enumeration in document.Enums)
            {
                if (models)
                    ReserveOutput(typeNames, outputPaths, naming.EnumName(enumeration.Name), naming.EnumFullPath(enumeration.OriginalName));
                if (enumeration.Constraints is not { } metadata)
                    continue;
                IrType type = UETypeMapper.SupportsNativeEnum(enumeration, naming)
                    ? new IrModelReference { ModelName = enumeration.Name }
                    : new UEEnumType(enumeration, native: false);
                Register(Identifier(enumeration.Name) + "_Value", enumeration.OriginalName, type, true, metadata);
            }
            foreach (var model in document.Models)
            {
                if (models)
                    ReserveOutput(typeNames, outputPaths, naming.StructName(model.Name), naming.ModelFullPath(model.OriginalName));
                var parent = Identifier(model.Name);
                if (model.ScalarType is not null || model.Constraints is not null)
                {
                    // A nominal reference alone does not carry the nullability of a named composition.
                    var root = mapper.ResolveType(model.ScalarType ?? new IrModelReference { ModelName = model.Name });
                    Register(parent + "_Value", model.OriginalName, root, true, model.Constraints);
                }
                // Register named alternatives here once. Register only walks anonymous unions and intersections.
                if (model.Composition is not null)
                    RegisterBranches(parent, model.Composition.Types.Select(mapper.ResolveType));
                foreach (var property in mapper.ResolveProperties(model.Properties))
                    Register($"{parent}_{Identifier(property.Name)}", property.OriginalName,
                        property.Type, property.IsRequired, property.Constraints, exposePresence: true);
            }
        }
        if (!clients)
            return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var client in document.Clients)
        foreach (var operation in client.Operations)
        {
            // Both the reflected result and its file path are global across all generated clients.
            ReserveOutput(typeNames, outputPaths, naming.ResultStructName(operation.MethodName), naming.ResultFullPath(operation.OriginalMethodName));
            ReserveOutput(typeNames, outputPaths, naming.ParamsStructName(operation.MethodName), naming.ParamsFullPath(operation.OriginalMethodName));
            var resolved = mapper.ResolveOperation(operation);
            RegisterOperation(mapper, resolved, options.ShareResponseHeaderRules);
            if (resolved.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase)) continue;
            // Keep wrapped, constrained and single-operation payloads local. An endpoint may
            // expose one DTO more than once without requiring an extra translation unit.
            foreach (var reference in resolved.Responses.SelectMany(Payloads).DistinctBy(r => r.ModelName))
            {
                if (seen.Add(reference.ModelName) || _sharedModels.ContainsKey(reference.ModelName)
                    || !mapper.DocumentContext.ModelsByName.ContainsKey(reference.ModelName)) continue;
                _sharedModels.Add(reference.ModelName, reference);
            }
        }
    }

    /// <summary>Rejects conflicting native names and pre-affix file paths before a generation step writes either declaration.</summary>
    /// <param name="typeNames">The case-insensitive Unreal type namespace of this module.</param>
    /// <param name="outputPaths">The emitted headers in the module's output directory.</param>
    /// <param name="typeName">The final generated type name.</param>
    /// <param name="path">The relative header path derived from the unmodified schema name.</param>
    /// <exception cref="NotSupportedException">A type name or output path was already reserved.</exception>
    private static void ReserveOutput(HashSet<string> typeNames, HashSet<string> outputPaths, string typeName, string path)
    {
        if (!typeNames.Add(typeName))
            throw new NotSupportedException($"Multiple declarations map to the Unreal type '{typeName}'. Use distinct schema or operation names.");
        if (!outputPaths.Add(path))
            throw new NotSupportedException($"Multiple declarations map to the Unreal header '{path}'. Use distinct schema or operation names.");
    }

    /// <summary>Tracks repeated DTOs in deterministic order irrespective of endpoint emission order.</summary>
    private readonly SortedDictionary<string, IrModelReference> _sharedModels = new(StringComparer.Ordinal);

    /// <summary>Gets the unwrapped JSON payloads decoded by more than one operation.</summary>
    /// <value>Only DTOs with no status-specific constraints on the root object.</value>
    internal IReadOnlyDictionary<string, IrModelReference> SharedModels => _sharedModels;

    /// <summary>Gets the private header used by endpoints that call common model decoders.</summary>
    /// <value>A path relative to the generated module's private directory.</value>
    internal string DecoderHeader => $"Rules/{Stem}Decoders.h";

    /// <summary>Creates a module-specific free function name without relying on unity build boundaries.</summary>
    /// <param name="model">The unique Unreal name of the model.</param>
    /// <returns>The C++ identifier of its shared decoder.</returns>
    internal IdentifierNode Decoder(string model) => new(Stem + "Decode" + Identifier(model));

    /// <summary>Enumerates JSON object schemas that can safely share a decoder.</summary>
    /// <param name="response">A projected response with its concrete media types.</param>
    /// <returns>Named DTO references whose constraints are entirely declared by their model.</returns>
    private static IEnumerable<IrModelReference> Payloads(IrResponse response)
    {
        if (response.MediaTypes.Count > 1)
        {
            foreach (var media in response.MediaTypes)
                if (media.Type is IrModelReference { Constraints: null } variant && UETypeMapper.IsJsonMedia(media.Name))
                    yield return variant;
        }
        else if (response.Type is IrModelReference { Constraints: null } body &&
                 UETypeMapper.IsJsonMedia(UETypeMapper.PrimaryMediaType(response)))
            yield return body;
    }

    /// <summary>Gets the module-specific base name shared by the value and Blueprint headers.</summary>
    /// <value>The export prefix with a Rules suffix.</value>
    internal string Stem { get; } = "ValIOGeneratedRules";

    /// <summary>Gets the native include path for headers that reference constants.</summary>
    /// <value>The public include path or null for a document without exported rules.</value>
    internal string? Header => _fields.Count == 0 ? null : $"Rules/{Stem}.h";

    /// <summary>Gets the indexed declarations in deterministic document order.</summary>
    /// <value>Each named field appears once.</value>
    internal IReadOnlyList<UEContractField> Fields => _fields;

    /// <summary>Returns a qualified constant for a schema-owned guard or initializer.</summary>
    /// <param name="constraints">The source node used when projecting the property's type.</param>
    /// <param name="member">The exact kind of constant the expression needs.</param>
    /// <param name="fallback">An expression for isolated builders and synthetic language bounds.</param>
    /// <returns>A typed AST reference when a matching schema declaration exists.</returns>
    internal ExpressionNode Reference(IrPropertyConstraints? constraints, UEFieldRule member, ExpressionNode fallback) =>
        constraints is not null && _bindings.TryGetValue(constraints, out var field)
            ? Member(field, member.ToString()) : fallback;

    /// <summary>Resolves parameter defaults even for producers without a constraint record.</summary>
    /// <param name="parameter">The projected request parameter.</param>
    /// <param name="member">The default representation requested.</param>
    /// <param name="fallback">A literal for standalone builders.</param>
    /// <returns>A module-scoped expression or its unbound equivalent.</returns>
    internal ExpressionNode Reference(IrParameter parameter, UEFieldRule member, ExpressionNode fallback) =>
        _arguments.TryGetValue(parameter, out var field)
            ? Member(field, member.ToString()) : Reference(parameter.Constraints, member, fallback);

    /// <summary>Builds a static member selection without concatenating C++ operators into identifiers.</summary>
    /// <param name="field">The named schema owner.</param>
    /// <param name="suffix">The exported metadata member.</param>
    /// <returns>The qualified expression used by native callers and the Blueprint adapter.</returns>
    internal MemberAccessExpressionNode Member(UEContractField field, string suffix) =>
        new(new IdentifierExpressionNode(new IdentifierNode("F" + Stem)),
            new IdentifierNode($"{field.Symbol}_{suffix}"), useScopeOperator: true);

    /// <summary>Indexes HTTP locations independently, including parameters sharing a wire name.</summary>
    /// <param name="mapper">Resolves response header aliases.</param>
    /// <param name="operation">The operation after Unreal type projection.</param>
    /// <param name="shareHeaders">Whether the module opts into shared exported header rule names.</param>
    private void RegisterOperation(UETypeMapper mapper, IrOperation operation, bool shareHeaders)
    {
        var prefix = Identifier(operation.MethodName);
        RegisterArguments(prefix + "_Path", operation.PathParameters);
        RegisterArguments(prefix + "_Query", operation.QueryParameters);
        RegisterArguments(prefix + "_Header", operation.HeaderParameters);
        if (operation.RequestBody is { } body)
            Register(prefix + "_Body", "body", body.Type, body.IsRequired, exposePresence: true);
        foreach (var response in operation.Responses)
        {
            var owner = $"{prefix}_Response{Identifier(response.StatusCode)}";
            if (response.Type is { } bodyType)
                Register(owner + "_Body", "body", bodyType, true);
            foreach (var media in response.MediaTypes)
            {
                if (media.Type is { } type && type != response.Type)
                    Register($"{owner}_{Identifier(media.Name)}", media.Name, type, true);
            }
            foreach (var header in response.Headers)
            {
                if (header.Type is null) continue;
                var type = mapper.ResolveType(header.Type);
                // Scalar response headers are often shared by the entire document. Bind each IR
                // occurrence to the first declaration, while preserving distinct wire contracts.
                if (!shareHeaders || type is not IrPrimitiveType)
                {
                    Register($"{owner}_Header_{Identifier(header.Name)}", header.Name, type, header.IsRequired, exposePresence: true);
                    continue;
                }

                var reuse = _responseHeaders.FirstOrDefault(entry => SameHeader(entry.Header, header));
                if (reuse.Field is { } field)
                {
                    if (!ReferenceEquals(reuse.Owner, operation) && TextHeader(header, type) is not null)
                        _headerReaders.TryAdd(Stem + "Check" + field.Symbol, reuse.Header);
                    if (type.Constraints is { } limits)
                        _bindings.TryAdd(limits, field);
                    if (UETypeMapper.ValueType(type).Constraints is { } inner)
                        _bindings.TryAdd(inner, field);
                    continue;
                }

                var index = _fields.Count;
                Register($"ResponseHeader_{Identifier(header.Name)}", header.Name, type, header.IsRequired, exposePresence: true);
                _responseHeaders.Add((header, _fields[index], operation));
            }
        }
    }

    /// <summary>Retains per-argument defaults on request parameters.</summary>
    /// <param name="prefix">Operation and HTTP location.</param>
    /// <param name="parameters">All arguments in declaration order.</param>
    private void RegisterArguments(string prefix, IEnumerable<IrParameter> parameters)
    {
        foreach (var parameter in parameters)
            Register($"{prefix}_{Identifier(parameter.Name)}", parameter.OriginalName, parameter.Type,
                parameter.IsRequired, parameter.Constraints, parameter, exposePresence: true);
    }

    /// <summary>Registers a field and nested inline types without expanding recursive model references.</summary>
    /// <param name="prefix">The readable candidate symbol.</param>
    /// <param name="wireName">The exact protocol name.</param>
    /// <param name="type">The input or result schema.</param>
    /// <param name="required">Whether the owner requires the value.</param>
    /// <param name="declared">Constraints applied by the containing field.</param>
    /// <param name="parameter">Optional parameter holding a default independent of the schema.</param>
    /// <param name="exposePresence">
    /// Set for named fields, HTTP arguments, request bodies and response headers. A caller can ask whether
    /// these are required even when no constraints were declared. Synthetic array items, composition branches
    /// and map keys only need separate symbols when they carry their own validation metadata.
    /// </param>
    private void Register(string prefix, string wireName, IrType type, bool required,
        IrPropertyConstraints? declared = null, IrParameter? parameter = null, bool exposePresence = false)
    {
        var value = IrTypeQueries.UnwrapNullableOptional(type);
        var constraints = declared ?? type.Constraints ?? value.Constraints;
        var format = (value as IrPrimitiveType)?.Format;
        if (exposePresence || constraints is not null || parameter?.DefaultValue is not null || !string.IsNullOrEmpty(format))
        {
            constraints ??= new IrPropertyConstraints();
            var name = UniqueName(prefix);
            var field = new UEContractField(name, wireName, type, required && !UETypeMapper.IsOptional(type),
                format, constraints, parameter?.DefaultValue ?? constraints.DefaultValue);
            _fields.Add(field);
            if (!HasBinding(constraints, type))
                _bindings[constraints] = field;
            if (parameter is not null)
                _arguments.TryAdd(parameter, field);

            // The IR may put defaults on a field and an otherwise identical rule set on its type.
            BindTypeRules(field, type.Constraints, name + "_Type");
            if (!ReferenceEquals(type, value))
                BindTypeRules(field, value.Constraints, name + "_Value");
        }

        switch (value)
        {
            case IrArrayType array:
                Register(prefix + "_Item", "item", array.ElementType, true);
                break;
            case IrDictionaryType map:
                Register(prefix + "_Key", "key", map.KeyType, true);
                Register(prefix + "_Value", "value", map.ValueType, true);
                break;
            case IrUnionType union:
                RegisterBranches(prefix, union.Types);
                break;
            case IrIntersectionType intersection:
                RegisterBranches(prefix, intersection.Types);
                break;
        }
    }

    /// <summary>Checks that a reused rule also supplies the native default needed by the current representation.</summary>
    /// <remarks>A raw buffer only exports DefaultJson. The JSON string exports both that value and a typed initializer.</remarks>
    /// <param name="constraints">The rule instance shared between declarations.</param>
    /// <param name="type">The destination field's reflected value schema.</param>
    /// <returns>Whether the existing owner supplies every constant needed by this field.</returns>
    private bool HasBinding(IrPropertyConstraints constraints, IrType type) =>
        _bindings.TryGetValue(constraints, out var owner) &&
        !(constraints.DefaultValue is not null &&
          UETypeMapper.ValueType(owner.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.ByteArray } &&
          UETypeMapper.IsByteString(type));

    /// <summary>Shares the owner for matching type constraints or emits an independent named type range.</summary>
    /// <param name="owner">The field-level metadata.</param>
    /// <param name="constraints">Potentially independent constraints on its type.</param>
    /// <param name="prefix">The unique type location when rules differ.</param>
    private void BindTypeRules(UEContractField owner, IrPropertyConstraints? constraints, string prefix)
    {
        if (constraints is null || HasBinding(constraints, owner.Type))
            return;
        var withoutDefault = new IrPropertyConstraints(owner.Constraints)
        {
            DefaultValue = constraints.DefaultValue,
            IsExplicitNullDefault = constraints.IsExplicitNullDefault
        };
        if (constraints.Equals(withoutDefault) && !constraints.HasDefault)
        {
            _bindings[constraints] = owner;
            return;
        }
        if (constraints.Equals(owner.Constraints))
        {
            _bindings[constraints] = owner;
            return;
        }
        var field = owner with
        {
            Symbol = UniqueName(prefix), Constraints = constraints, DefaultValue = constraints.DefaultValue
        };
        _bindings[constraints] = field;
        _fields.Add(field);
    }

    /// <summary>Indexes each independent composition rule in declared order.</summary>
    /// <param name="parent">The composition's owning symbol.</param>
    /// <param name="types">The resolved branch types.</param>
    private void RegisterBranches(string parent, IEnumerable<IrType> types)
    {
        var index = 0;
        foreach (var type in types)
        {
            var branch = "Branch" + (++index).ToString(CultureInfo.InvariantCulture);
            Register(parent + "_" + branch, branch, type, true);
        }
    }

    /// <summary>Reserves both the constants struct and the reflected library before emitting any includes.</summary>
    /// <remarks>
    /// Header basenames follow original schema names while C++ and reflection use affixed declarations.
    /// Unreal drops the F and U prefixes from reflected structs and classes. Only the endpoint header
    /// and its library can overlap the rule names, as other endpoint types end in Params, Result or Async.
    /// </remarks>
    /// <param name="candidate">The conventional module prefix followed by Rules.</param>
    /// <param name="document">The full document, shared even when models and clients are generated separately.</param>
    /// <param name="naming">The module's filename and identifier conventions.</param>
    /// <returns>The original pair of names when available, otherwise the first available numbered pair.</returns>
    private static string AvailableStem(string candidate, IrDocument document, UENamingConvention naming)
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ValIOFieldRules", "ValIOFieldRulesLibrary"
        };
        foreach (var model in document.Models)
        {
            occupied.Add(naming.StructName(model.Name)[1..]);
            occupied.Add(Path.GetFileNameWithoutExtension(naming.ModelFileName(model.OriginalName)));
        }
        foreach (var enumeration in document.Enums)
        {
            occupied.Add(naming.EnumName(enumeration.Name));
            occupied.Add(Path.GetFileNameWithoutExtension(naming.EnumFileName(enumeration.OriginalName)));
        }
        foreach (var client in document.Clients)
        foreach (var operation in client.Operations)
        {
            occupied.Add(naming.OperationLibraryClassName(client.Name, operation.MethodName)[1..]);
            occupied.Add(Path.GetFileNameWithoutExtension(naming.EndpointHeaderFileName(operation.OriginalMethodName)));
        }

        var stem = candidate;
        for (var index = 2; occupied.Contains(stem) || occupied.Contains(stem + "Library"); index++)
            stem = candidate + index.ToString(CultureInfo.InvariantCulture);
        return stem;
    }

    /// <summary>Disambiguates punctuation and case collisions without process-dependent hashes.</summary>
    /// <param name="candidate">The candidate after identifier normalization.</param>
    /// <returns>A unique identifier within the module's single constant namespace.</returns>
    private string UniqueName(string candidate)
    {
        // Sanitized IR identifiers can start with an underscore followed by a digit. Identifier
        // removes the separator, so repair only the leading segment and keep e.g. Response200 intact.
        if (char.IsAsciiDigit(candidate[0]))
            candidate = "Field" + candidate;
        var name = candidate;
        for (var index = 2; !_names.Add(name); index++)
            name = candidate + "_" + index.ToString(CultureInfo.InvariantCulture);
        return name;
    }

    /// <summary>Builds a readable ASCII identifier segment, escaping non-ASCII symbols for UnrealHeaderTool.</summary>
    /// <param name="raw">The declaration or module prefix.</param>
    /// <param name="fallback">The segment to use for names consisting solely of delimiters.</param>
    /// <returns>An identifier fragment that never contains C++ punctuation or header separators.</returns>
    internal static string Identifier(string raw, string fallback = "Field")
    {
        var result = new StringBuilder(raw.Length);
        var upper = true;
        foreach (var character in raw)
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                result.Append(upper ? char.ToUpperInvariant(character) : character);
                upper = false;
            }
            else if (!char.IsAscii(character))
            {
                result.Append('U').Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                upper = true;
            }
            else
                upper = true;
        }
        return result.Length == 0 ? fallback : result.ToString();
    }
}
