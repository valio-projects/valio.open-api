using ValIO.Core.Ast.Builders;
using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Ast.Nodes.UE;
using ValIO.Generators.Cpp.Ast.Nodes.UE.Specifiers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Services;

namespace ValIO.Generators.Cpp.Ast.Builders;

/// <summary>Builds Unreal model headers with shared document declaration indexes.</summary>
public sealed class UEModelAstBuilder : AstBuilderBase
{
    /// <summary>Maps types using the shared document context.</summary>
    private readonly UETypeMapper _typeMapper;
    /// <summary>Supplies Unreal identifier and path naming.</summary>
    private readonly UENamingConvention _naming;
    /// <summary>Supplies the selected Unreal generation options.</summary>
    private readonly CppGenerationOptions _options;

    /// <summary>Requires one document context shared with the type mapper.</summary>
    /// <param name="typeMapper">The document-aware Unreal type mapper.</param>
    /// <param name="naming">The Unreal identifier and file naming rules.</param>
    /// <param name="options">The Unreal generation options.</param>
    /// <param name="documentContext">The mandatory finalized document indexes.</param>
    /// <exception cref="ArgumentNullException">A dependency is null.</exception>
    /// <exception cref="ArgumentException">The mapper belongs to a different document context.</exception>
    public UEModelAstBuilder(UETypeMapper typeMapper, UENamingConvention naming, CppGenerationOptions options, IrDocumentContext documentContext) : base(documentContext)
    {
        _typeMapper = typeMapper ?? throw new ArgumentNullException(nameof(typeMapper));
        if (!ReferenceEquals(typeMapper.DocumentContext, documentContext))
            throw new ArgumentException("The mapper and builder must share a document context.", nameof(typeMapper));
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Builds an Unreal Engine model header without discarding unsupported recursive properties.
    /// </summary>
    /// <param name="model">The model contract.</param>
    /// <param name="warnings">The optional generation diagnostics.</param>
    /// <returns>The generated Unreal Engine header.</returns>
    /// <exception cref="NotSupportedException">The model requires unsupported recursive ownership, composition codecs or duplicate reflected names.</exception>
    public CppHeaderFileNode Build(IrModel model, ICollection<string>? warnings = null)
    {
        var enumNames = EnumNames;
        var modelLookup = ModelsByName;
        var structName = _naming.StructName(model.Name);
        // File name uses the ORIGINAL (pre-affix) name so the emitted file/include doesn't change with affixes.
        var fileName = _naming.ModelFileName(model.OriginalName);
        if (_typeMapper.IsValueDeclaration(model))
            return BuildAlias(model, fileName, structName);

        var category = _naming.ModelTypeCategory(_options.BlueprintCategory);
        CppTypeReferenceCollector.EnsureSupportedComposition(model, modelLookup, allowVariantBase: true);
        var (baseStruct, baseModelName, properties) = GetPropertiesAndBase(model, modelLookup);
        var propertiesToUse = _typeMapper.ResolveProperties(properties);
        CppTypeReferenceCollector.EnsureNonRecursive(model, propertiesToUse, enumNames);
        // Keep all original positions for aggregate initialization in existing native callers.
        var fields = propertiesToUse.Select(property => BuildField(property, category)).ToList();
        for (var index = 0; index < propertiesToUse.Count; index++)
        {
            var property = propertiesToUse[index];
            var state = UETypeMapper.BuildPresenceField(_naming.PropertyName(property.Name), property.Type,
                property.IsRequired, category, editAnywhere: fields[index].Specifiers.EditAnywhere, wireName: property.OriginalName,
                constraints: property.Constraints);
            if (state is not null)
                fields.Add(state);
        }
        var names = fields.Select(field => field.Name.Name);
        if (baseModelName is not null)
            names = names.Concat(IrInheritancePlan.FlattenProperties(modelLookup[baseModelName], modelLookup)
                .Select(property => _naming.PropertyName(property.Name)));
        UETypeMapper.EnsureUniqueFieldNames(names);
        var structNode = new UStructDeclarationNode(
            name: new IdentifierNode(structName),
            specifiers: new UStructSpecifiers { BlueprintType = true, Category = category },
            fields: fields,
            baseStruct: baseStruct,
            documentation: StdDocumentation.Create($"{model.Name} model.", model.Description));

        var includes = CollectIncludes(model, fileName, enumNames, propertiesToUse, baseModelName);

        return new CppHeaderFileNode(
            fileName: fileName,
            headerComment: BuildCopyrightComment(),
            includes: includes,
            declarations: new AstNode[] { structNode });
    }

    /// <summary>Exposes a native alias while reflected call sites use its concrete target directly.</summary>
    /// <remarks>There is no USTRUCT in an alias header, so UHT does not create a generated header for it.</remarks>
    /// <param name="model">The declared scalar, collection or variant.</param>
    /// <param name="fileName">The header name before any declaration affix.</param>
    /// <param name="alias">The generated native type name.</param>
    /// <returns>A standalone header with the declaration's documentation.</returns>
    private CppHeaderFileNode BuildAlias(IrModel model, string fileName, string alias)
    {
        var includes = new List<CppIncludeDirectiveNode>();
        if (_options.AddUnrealEngineIncludesInHeaders)
            includes.Add(new("CoreMinimal.h"));
        var schema = model.ScalarType is null ? null : _typeMapper.ResolveType(model.ScalarType);
        if (schema is null || UETypeMapper.RequiresJsonValueHeader(schema))
            includes.Add(new(UETypeMapper.JsonValueHeader));
        if (schema is not null)
        {
            var models = new HashSet<string>();
            var enums = new HashSet<string>();
            var originalNames = new Dictionary<string, string>(StringComparer.Ordinal);
            CollectTypeReferences(schema, models, enums, EnumNames);
            CollectOriginalNames(schema, originalNames);
            AddDependencyIncludes(includes, models, enums, originalNames);
        }
        var type = schema is null
            ? new Core.Ast.Nodes.Types.SimpleTypeNode(new("FValIOJsonValue"))
            : _typeMapper.MapType(schema);
        var brief = model.Composition is { } composition
            ? $"{model.Name} preserves the original JSON for {composition.Kind} alternatives."
            : schema is not null && UETypeMapper.ValueType(schema) is IrArrayType or IrDictionaryType
                ? $"{model.Name} collection." : $"{model.Name} scalar.";
        return new CppHeaderFileNode(fileName, headerComment: BuildCopyrightComment(), includes: includes,
            usingAliases: [new CppUsingAliasNode(new(alias), type, documentation: StdDocumentation.Create(brief, model.Description))]);
    }

    /// <summary>Chooses native inheritance for concrete structs and flattens common fields of a variant base.</summary>
    /// <param name="model">The object schema being emitted.</param>
    /// <param name="modelLookup">The document's named models.</param>
    /// <returns>The native base declaration and effective fields in schema order.</returns>
    private (IdentifierNode? BaseStruct, string? BaseModelName, IReadOnlyList<IrProperty> Properties) GetPropertiesAndBase(IrModel model, IReadOnlyDictionary<string, IrModel> modelLookup)
    {
        var plan = IrInheritancePlan.Resolve(model, modelLookup);
        if (plan.BaseModelName is { } name && _typeMapper.IsValueDeclaration(modelLookup[name]))
            return (null, null, IrInheritancePlan.FlattenProperties(model, modelLookup));
        if (plan.UseInheritance)
            return (new IdentifierNode(_naming.StructName(plan.BaseModelName!)), plan.BaseModelName, plan.EffectiveProperties);
        return (null, null, plan.EffectiveProperties);
    }

    /// <summary>Builds a documented Unreal field from the property's IR contract.</summary>
    /// <param name="property">The field's property contract.</param>
    /// <param name="category">The Unreal Blueprint category.</param>
    /// <returns>The typed field with a useful Doxygen brief.</returns>
    private UPropertyFieldNode BuildField(IrProperty property, string category)
    {
        var type = _typeMapper.MapType(property.Type);
        var defaultValue = _typeMapper.InputDefault(property.Type, property.Constraints);

        return new UPropertyFieldNode(
            name: new IdentifierNode(_naming.PropertyName(property.Name)),
            type: type,
            specifiers: UETypeMapper.InputSpecifiers(property.Type, property.Constraints, category, parameter: false),
            defaultValue: defaultValue,
            documentation: StdDocumentation.Create($"{property.Name} field.", property.Description));
    }

    /// <summary>Collects includes for runtime values and model dependencies before the UHT header.</summary>
    /// <param name="model">The owner of the generated properties.</param>
    /// <param name="fileName">The header name before adding the generated suffix.</param>
    /// <param name="enumNames">Known enumeration declarations.</param>
    /// <param name="propertiesToUse">The properties emitted in this struct.</param>
    /// <param name="baseModelName">The optional inherited model.</param>
    /// <returns>Ordered include directives with the generated header last.</returns>
    private List<CppIncludeDirectiveNode> CollectIncludes(IrModel model, string fileName, IReadOnlySet<string> enumNames,
        IReadOnlyList<IrProperty> propertiesToUse, string? baseModelName)
    {
        var includes = new List<CppIncludeDirectiveNode>();
        if (_options.AddUnrealEngineIncludesInHeaders)
            includes.Add(new("CoreMinimal.h"));
        if (propertiesToUse.Count != 0)
            includes.Add(new(UETypeMapper.JsonValueHeader));
        if (_typeMapper.Rules.Header is { } rules)
            includes.Add(new("../" + rules));

        var referencedModels = new HashSet<string>();
        var referencedEnums = new HashSet<string>();
        // Map affixed reference name → ORIGINAL name so #include paths don't change with affixes.
        var orig = BuildOriginalNameMap(model, propertiesToUse);
        if (!string.IsNullOrEmpty(baseModelName))
            referencedModels.Add(baseModelName);
        foreach (var property in propertiesToUse)
        {
            if (TypeReferencesModel(property.Type, model.Name, enumNames))
                continue; // Skip recursive — already excluded from fields
            CollectTypeReferences(property.Type, referencedModels, referencedEnums, enumNames);
        }

        AddDependencyIncludes(includes, referencedModels.Where(name => name != model.Name), referencedEnums, orig);
        // UHT requires the generated header to follow all declarations used by the reflected fields.
        includes.Add(new CppIncludeDirectiveNode(fileName.Replace(".h", _options.GeneratedHeaderSuffix)));

        return includes;
    }

    /// <summary>Includes the concrete declarations used by both native aliases and reflected model fields.</summary>
    /// <param name="includes">The header's ordered includes before any UHT-generated include.</param>
    /// <param name="models">The referenced struct names after affix transforms.</param>
    /// <param name="enums">The referenced native enum names after affix transforms.</param>
    /// <param name="originalNames">Original schema names used for filenames.</param>
    private void AddDependencyIncludes(List<CppIncludeDirectiveNode> includes, IEnumerable<string> models,
        IEnumerable<string> enums, IReadOnlyDictionary<string, string> originalNames)
    {
        foreach (var name in models.OrderBy(name => name, StringComparer.Ordinal))
        {
            var file = originalNames.GetValueOrDefault(name, name);
            if (file == name && ModelsByName.TryGetValue(name, out var model))
                file = model.OriginalName;
            includes.Add(new(_naming.ModelFileName(file)));
        }
        foreach (var name in enums.OrderBy(name => name, StringComparer.Ordinal))
        {
            var file = originalNames.GetValueOrDefault(name, name);
            if (file == name && EnumsByName.TryGetValue(name, out var declaration))
                file = declaration.OriginalName;
            includes.Add(new("../" + _naming.EnumIncludePath(file)));
        }
    }

    /// <summary>
    /// Проверяет, содержит ли тип ссылку на указанную модель (прямо или через TArray, TMap и т.д.).
    /// UE не поддерживает рекурсивные типы.
    /// </summary>
    private static bool TypeReferencesModel(IrType type, string modelName, IReadOnlySet<string> enumNames)
        => CppTypeReferenceCollector.ReferencesModel(type, modelName, enumNames);

    /// <summary>
    /// Строит карту «affix-имя ссылки → исходное имя» по типам модели (свойства + composition).
    /// Используется для вычисления путей #include, которые не должны меняться при affix.
    /// При отсутствии affix исходное имя совпадает с affix-именем (карта работает как тождество).
    /// </summary>
    private static Dictionary<string, string> BuildOriginalNameMap(IrModel model, IReadOnlyList<IrProperty> propertiesToUse)
        => CppTypeReferenceCollector.BuildOriginalNameMap(model, propertiesToUse);

    /// <summary>Collects original filenames for all declaration references inside a named container.</summary>
    /// <param name="type">The projected value or collection type.</param>
    /// <param name="orig">A map from transformed identifiers to original schema names.</param>
    private static void CollectOriginalNames(IrType type, Dictionary<string, string> orig)
        => CppTypeReferenceCollector.CollectOriginalNames(type, orig);

    /// <summary>
    /// Рекурсивно собирает ссылки на модели и enum'ы из типа
    /// </summary>
    private static void CollectTypeReferences(IrType type, HashSet<string> models, HashSet<string> enums, IReadOnlySet<string> enumNames)
        => CppTypeReferenceCollector.Collect(type, models, enums, enumNames);

    private CommentNode? BuildCopyrightComment()
    {
        return _options.Copyright != null
            ? new CommentNode(_options.Copyright, CommentKind.MultiLine)
            : null;
    }
}
