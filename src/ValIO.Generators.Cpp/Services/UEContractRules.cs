using System.Globalization;
using System.Text;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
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
    internal UEContractRules(UETypeMapper mapper, CppGenerationOptions options, bool models, bool clients)
    {
        var prefix = options.ModuleApiMacro;
        if (prefix.EndsWith("_API", StringComparison.OrdinalIgnoreCase))
            prefix = prefix[..^4];
        var document = mapper.DocumentContext.Document;
        var naming = new UENamingConvention();
        Stem = AvailableStem(Identifier(prefix, "ValIOGenerated") + "Rules", document, naming);
        if (models || clients)
        {
            foreach (var enumeration in document.Enums)
            {
                if (enumeration.Constraints is not { } metadata)
                    continue;
                IrType type = UETypeMapper.SupportsNativeEnum(enumeration, naming)
                    ? new IrModelReference { ModelName = enumeration.Name }
                    : new UEEnumType(enumeration, native: false);
                Register(Identifier(enumeration.Name) + "_Value", enumeration.OriginalName, type, true, metadata);
            }
            foreach (var model in document.Models)
            {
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
        foreach (var client in document.Clients)
        foreach (var operation in client.Operations)
            RegisterOperation(mapper, mapper.ResolveOperation(operation));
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
    private void RegisterOperation(UETypeMapper mapper, IrOperation operation)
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
                if (header.Type is not null)
                    Register($"{owner}_Header_{Identifier(header.Name)}", header.Name,
                        mapper.ResolveType(header.Type), header.IsRequired, exposePresence: true);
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
            _bindings.TryAdd(constraints, field);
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

    /// <summary>Shares the owner for matching type constraints or emits an independent named type range.</summary>
    /// <param name="owner">The field-level metadata.</param>
    /// <param name="constraints">Potentially independent constraints on its type.</param>
    /// <param name="prefix">The unique type location when rules differ.</param>
    private void BindTypeRules(UEContractField owner, IrPropertyConstraints? constraints, string prefix)
    {
        if (constraints is null || _bindings.ContainsKey(constraints))
            return;
        var withoutDefault = new IrPropertyConstraints(owner.Constraints)
        {
            DefaultValue = constraints.DefaultValue,
            IsExplicitNullDefault = constraints.IsExplicitNullDefault
        };
        if (constraints.Equals(withoutDefault) && !constraints.HasDefault)
        {
            _bindings.Add(constraints, owner);
            return;
        }
        if (constraints.Equals(owner.Constraints))
        {
            _bindings.Add(constraints, owner);
            return;
        }
        var field = owner with
        {
            Symbol = UniqueName(prefix), Constraints = constraints, DefaultValue = constraints.DefaultValue
        };
        _bindings.Add(constraints, field);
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
    private static string Identifier(string raw, string fallback = "Field")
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
