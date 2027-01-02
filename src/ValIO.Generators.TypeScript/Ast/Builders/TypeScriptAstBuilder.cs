using System.Collections.Immutable;
using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Interfaces;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Http;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Models;
using ValIO.Core.Services;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Validation;
using ValIO.Generators.TypeScript.Axios;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>
/// Построитель AST для TypeScript (Builder Pattern)
/// Использует IR для построения AST узлов
/// </summary>
public partial class TypeScriptAstBuilder : AstBuilderBase, ITypeScriptAstBuilder
{

    /// <summary>
    /// Identifies the kind of generated file an import is being built for. Drives both the base
    /// import path and whether dependency imports are emitted as type-only (see <see cref="BuildImports"/>).
    /// </summary>
    private enum FileCategory
    {
        /// <summary>A model/enum declaration file under <c>models/</c>; dependency imports are type-only.</summary>
        Models,

        /// <summary>A client/endpoint file under <c>api/</c>; dependency imports may include runtime schema values.</summary>
        Clients,

        /// <summary>A validation-schema file under <c>schemas/</c>.</summary>
        Schemas
    }
    
    private readonly INamingConverter _namingConverter;
    private readonly HttpAstBuilder _httpBuilder;
    private readonly TypeScriptGenerationOptions? _options;


    /// <summary>
    /// Стратегия валидации для выбранной библиотеки (zod/valibot/typebox/none). Строит выражения
    /// валидации и runtime-импорты, не завязываясь на конкретную библиотеку.
    /// </summary>
    private readonly IClientValidationStrategy _validation;

    /// <summary>Creates a TypeScriptAstBuilder for one finalized IR document.</summary>
    /// <param name="documentContext">The shared immutable indexes of the finalized IR document.</param>
    /// <param name="namingConverter">The generated identifier naming policy.</param>
    /// <param name="options">The TypeScript generation settings.</param>
    /// <exception cref="ArgumentNullException">A required context or collaborator is null.</exception>
    public TypeScriptAstBuilder(IrDocumentContext documentContext,
        INamingConverter namingConverter,
        TypeScriptGenerationOptions? options = null)
        : base(documentContext)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _options = options;
        _httpBuilder = new HttpAstBuilder();
        _validation = ClientValidationStrategyFactory.Create(options);
    }
    
    public TypeAliasDeclarationNode BuildTypeAlias(string name, TypeNode type)
    {
        return new TypeAliasDeclarationNode(
            name: new IdentifierNode(name),
            type: type);
    }

    // Приватные вспомогательные методы
    
    /// <summary>Builds dependency imports using independent type and operation source-name scopes.</summary>
    /// <param name="dependencies">The referenced generated type names.</param>
    /// <param name="importPath">An optional import directory override.</param>
    /// <param name="fileOrganization">The generated source layout.</param>
    /// <param name="currentFileCategory">The kind of importing source file.</param>
    /// <param name="currentModelOrEnumName">The generated declaration being built.</param>
    /// <param name="currentOperationName">The original operation name used for its source directory.</param>
    /// <returns>The imports required by the declaration.</returns>
    private IReadOnlyList<ImportNode> BuildImports(
        IReadOnlyList<string> dependencies, 
        string? importPath,
        FileOrganization? fileOrganization = null,
        FileCategory? currentFileCategory = null,
        string? currentModelOrEnumName = null,
        string? currentOperationName = null)
    {
        if (dependencies.Count == 0)
        {
            return ImmutableList<ImportNode>.Empty;
        }
        
        var importsByFile = new Dictionary<string, List<string>>();
        var modelsPath = fileOrganization?.ModelsPath ?? "./models";
        var clientsPath = fileOrganization?.ClientsPath ?? "./api";
        var separateModels = fileOrganization?.SeparateModels ?? true;
        
        var currentBasePath = separateModels && !string.IsNullOrEmpty(currentModelOrEnumName)
            ? $"{modelsPath}/{GetModelFileName(currentModelOrEnumName)}"
            : !string.IsNullOrEmpty(currentOperationName)
            ? $"{clientsPath}/{_namingConverter.ToCamelCase(currentOperationName)}"
                : currentFileCategory switch
                {
                    FileCategory.Models => modelsPath,
                    FileCategory.Clients => clientsPath,
                    FileCategory.Schemas => "./schemas",
                    _ => "./"
                };
        
        foreach (var dependency in dependencies.Distinct().OrderBy(d => d))
        {
            var fileName = GetModelFileName(dependency);
            var dependencyDir = separateModels ? $"{modelsPath}/{fileName}" : modelsPath;
            
            string importPathForFile;
            if (!string.IsNullOrEmpty(importPath))
            {
                importPathForFile = $"{importPath}/{fileName}";
            }
            else if (!string.IsNullOrEmpty(currentModelOrEnumName) || !string.IsNullOrEmpty(currentOperationName))
            {
                importPathForFile = CalculateRelativePath(currentBasePath, dependencyDir, fileName);
            }
            else if (currentBasePath == modelsPath)
            {
                importPathForFile = separateModels ? $"./{fileName}/{fileName}" : $"./{fileName}";
            }
            else
            {
                importPathForFile = CalculateRelativePath(currentBasePath, dependencyDir, fileName);
            }
            
            importPathForFile = NormalizePath(importPathForFile);
            
            if (!importsByFile.ContainsKey(importPathForFile))
            {
                importsByFile[importPathForFile] = new List<string>();
            }
            
            importsByFile[importPathForFile].Add(dependency);
        }
        
        // Model files reference their dependencies (other models, enum string-literal-union aliases)
        // exclusively in type position, so under verbatimModuleSyntax those imports MUST be `import type`
        // (otherwise TS1484). Client/schema files are left as value imports because they also pull in
        // runtime Zod/Valibot schema values, which must not be type-only.
        var dependenciesAreTypeOnly = currentFileCategory == FileCategory.Models;

        // Создаем ImportNode для каждой группы
        var imports = new List<ImportNode>();
        foreach (var kvp in importsByFile.OrderBy(kvp => kvp.Key))
        {
            var items = kvp.Value.Select(name => new IdentifierNode(name)).ToImmutableList();
            var importNode = new ImportNode(
                items: items,
                from: kvp.Key,
                kind: ImportKind.Named,
                isTypeOnly: dependenciesAreTypeOnly);
            imports.Add(importNode);
        }
        
        return imports;
    }
    
    /// <summary>
    /// Вычисляет относительный путь между двумя папками
    /// </summary>
    private string CalculateRelativePath(string fromPath, string toPath, string fileName)
    {
        // Нормализуем пути
        fromPath = NormalizePath(fromPath);
        toPath = NormalizePath(toPath);
        
        // Если пути одинаковые, используем относительный путь в той же папке
        if (fromPath == toPath)
        {
            return $"./{fileName}";
        }
        
        // Разбиваем пути на части
        var fromParts = fromPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var toParts = toPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        
        // Находим общий префикс
        int commonLength = 0;
        int minLength = Math.Min(fromParts.Length, toParts.Length);
        while (commonLength < minLength && fromParts[commonLength] == toParts[commonLength])
        {
            commonLength++;
        }
        
        // Вычисляем количество уровней вверх
        int upLevels = fromParts.Length - commonLength;
        
        // Формируем относительный путь
        var relativeParts = new List<string>();
        
        // Добавляем уровни вверх
        for (int i = 0; i < upLevels; i++)
        {
            relativeParts.Add("..");
        }
        
        // Добавляем оставшиеся части пути к целевой папке
        for (int i = commonLength; i < toParts.Length; i++)
        {
            relativeParts.Add(toParts[i]);
        }
        
        // Добавляем имя файла
        relativeParts.Add(fileName);
        
        return string.Join("/", relativeParts);
    }
    
    /// <summary>
    /// Нормализует путь (убирает двойные слеши, заменяет обратные слеши)
    /// </summary>
    private string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return "./";
        
        // Заменяем обратные слеши на прямые
        path = path.Replace("\\", "/");
        
        // Убираем двойные слеши
        while (path.Contains("//"))
        {
            path = path.Replace("//", "/");
        }
        
        // Убираем начальный слеш, если это не абсолютный путь
        if (path.StartsWith("/") && !path.StartsWith("//") && !path.StartsWith("http"))
        {
            path = path.Substring(1);
        }
        
        // Убираем конечный слеш
        if (path.EndsWith("/") && path.Length > 1)
        {
            path = path.Substring(0, path.Length - 1);
        }
        
        return path;
    }
    
    /// <summary>
    /// Resolves a model or enum file name through the shared document declaration indexes.
    /// </summary>
    /// <param name="typeName">The generated declaration identifier.</param>
    /// <returns>The source-derived file basename.</returns>
    private string GetModelFileName(string typeName)
    {
        if (string.IsNullOrEmpty(typeName))
            return string.Empty;

        var original = OriginalNameMap.GetTypeOriginalName(DocumentContext, typeName);
        return _namingConverter.ToCamelCase(original);
    }
    
    private static LiteralExpressionNode BuildLiteralFromValue(object value)
    {
        var kind = value switch
        {
            string => LiteralKind.String,
            bool => LiteralKind.Boolean,
            null => LiteralKind.Null,
            _ => LiteralKind.Number
        };
        return new LiteralExpressionNode(value, kind);
    }

    private SimpleTypeNode BuildSimpleType(string typeName)
    {
        return new SimpleTypeNode(new IdentifierNode(typeName), isPrimitive: false);
    }
    
    // IR → AST методы
    
    /// <summary>
    /// Строит TypeNode из IrType
    /// </summary>
    public TypeNode BuildType(IrType irType)
    {
        return irType switch
        {
            IrPrimitiveType p => BuildPrimitiveType(p),
            IrModelReference r => BuildModelReference(r),
            IrArrayType arr => BuildArrayType(arr),
            IrDictionaryType dict => BuildDictionaryType(dict),
            IrUnionType union => BuildUnionType(union),
            IrIntersectionType intersection => BuildIntersectionType(intersection),
            IrNullableType nullable => BuildNullableType(nullable),
            IrOptionalType optional => BuildOptionalType(optional),
            _ => throw new NotSupportedException($"IrType {irType.GetType().Name} is not supported")
        };
    }
    
    /// <summary>Создаёт тип значения свойства, не смешивая отсутствие свойства и JSON null.</summary>
    /// <param name="property">Свойство, тип которого может содержать обёртку optional.</param>
    /// <returns>Тип значения; необязательность выражается маркером свойства.</returns>
    private TypeNode BuildInterfacePropertyTypeNode(IrProperty property)
    {
        return BuildType(UnwrapMemberOptional(property.Type));
    }

    /// <summary>Removes member-level optional wrappers while preserving nullable values.</summary>
    /// <param name="type">The original member type.</param>
    /// <returns>The member value type with its nullable wrappers retained.</returns>
    private static IrType UnwrapMemberOptional(IrType type) => type switch
    {
        IrOptionalType optional => UnwrapMemberOptional(optional.InnerType),
        IrNullableType nullable => new IrNullableType(nullable) { InnerType = UnwrapMemberOptional(nullable.InnerType) },
        _ => type
    };

    /// <summary>Определяет необязательность через вложенные обёртки nullable и optional.</summary>
    /// <param name="type">Исходный тип члена.</param>
    /// <returns>Допускает ли член отсутствие значения.</returns>
    internal static bool IsOptionalMemberType(IrType type) => type switch
    {
        IrOptionalType => true,
        IrNullableType nullable => IsOptionalMemberType(nullable.InnerType),
        _ => false
    };

    /// <summary>
    /// Creates the model source with explicit constraints and any requested defaults.
    /// </summary>
    /// <param name="model">The declared model.</param>
    /// <param name="importPath">An optional path override for imports.</param>
    /// <param name="fileOrganization">The generated directory layout.</param>
    /// <returns>The complete source tree.</returns>
    public SourceFileNode BuildSourceFile(IrModel model, string? importPath = null, FileOrganization? fileOrganization = null)
    {

        var dependencies = ExtractDependencies(model);
        dependencies = dependencies.Where(d => d != model.Name).ToList();
        var imports = BuildImports(dependencies, importPath, fileOrganization, FileCategory.Models, model.Name);
        
        var declarations = new List<DeclarationNode> { BuildModelDeclaration(model) };
        var exactDocument = _options?.ExactJsonNumbers == true ? DocumentContext : null;
        TypeScriptConstraints.AddMetadata(declarations, model.Name,
            model.Properties.Select(p => new TypeScriptConstraints.Field(p.Name, p.Type, p.Constraints)),
            _options?.GenerateDefaultValues == true, exactDocument);
        TypeScriptConstraints.AddMetadata(declarations, model.Name + "Root",
            [new("value", model.ScalarType ?? new IrModelReference { ModelName = model.Name }, model.Constraints)],
            _options?.GenerateDefaultValues == true, exactDocument);

        var exports = declarations.Select(d => new ExportNode(d, ExportKind.Named)).ToImmutableList();

        var modelFileBase = _namingConverter.ToCamelCase(model.OriginalName);
        return new SourceFileNode(
            imports: imports,
            exports: exports,
            declarations: declarations.ToImmutableList(),
            fileDocumentation: TypeScriptDoc.FileHeader(
                $"{modelFileBase}.ts",
                $"models/{modelFileBase}",
                string.IsNullOrWhiteSpace(model.Description) ? $"{model.Name} model." : model.Description));
    }

    /// <summary>Gets the opt-in projection for a dedicated time model builder. Wire builders leave this unset.</summary>
    /// <value>The active companion model graph, or null for standard SDK generation.</value>
    internal DateTimeProjection? TimeProjection { get; init; }

    /// <summary>Builds a companion declaration using the same inheritance and optionality rules as its wire model.</summary>
    /// <param name="model">The unmodified wire model, including its original file name.</param>
    /// <returns>The declaration with projected references and time fields.</returns>
    internal DeclarationNode BuildTimeDeclaration(IrModel model) =>
        BuildModelDeclaration(new IrModel(model) { Name = DateTimeProjection.View(model.Name), OriginalName = model.OriginalName });

    /// <summary>Builds aliases for scalar and union models and preserves their documentation and sibling fields.</summary>
    /// <param name="model">The source model.</param>
    /// <returns>The interface or composed model type alias.</returns>
    private DeclarationNode BuildModelDeclaration(IrModel model)
    {
        if (ZodJsonValue.Enabled(_options) && ZodJsonValue.IsUnconstrained(model))
            return new TypeAliasDeclarationNode(new IdentifierNode(model.Name), new SimpleTypeNode(new("ValioJsonValue")),
                string.IsNullOrWhiteSpace(model.Description) ? null : new CommentNode(model.Description, CommentKind.JSDoc));
        if (model.ScalarType is { } scalar)
            return new TypeAliasDeclarationNode(new IdentifierNode(model.Name), BuildType(scalar),
                string.IsNullOrWhiteSpace(model.Description) ? null : new CommentNode(model.Description, CommentKind.JSDoc));

        TypeNode valueType;
        if (model.Composition is { Kind: IrCompositionKind.OneOf or IrCompositionKind.AnyOf } alternatives)
        {
            valueType = BuildUnionType(new IrUnionType { Types = alternatives.Types });
        }
        else if (model.Composition is { Kind: IrCompositionKind.AllOf } intersection && NeedsIntersectionAlias(model, intersection))
        {
            valueType = BuildIntersectionType(new IrIntersectionType { Types = intersection.Types });
            if (ZodJsonValue.Enabled(_options) && model.OriginalSchema?.AdditionalPropertiesAllowed == true)
                valueType = new IntersectionTypeNode([valueType, AdditionalProperties()]);
        }
        else
        {
            return BuildInterface(model);
        }

        if (model.Properties.Count > 0)
        {
            var members = model.Properties.Select(property => new TypeLiteralMember(
                property.Name, BuildInterfacePropertyTypeNode(property),
                isOptional: !property.IsRequired || IsOptionalMemberType(property.Type)));
            valueType = new IntersectionTypeNode([valueType, new TypeLiteralNode(members.ToImmutableList())]);
        }
        return new TypeAliasDeclarationNode(new IdentifierNode(model.Name), valueType,
            string.IsNullOrWhiteSpace(model.Description) ? null : new CommentNode(model.Description, CommentKind.JSDoc));
    }

    /// <summary>Chooses an intersection when several bases disagree on a member or a base cannot be extended.</summary>
    /// <param name="model">The derived model containing the composition.</param>
    /// <param name="composition">The original ordered allOf constraints.</param>
    /// <returns>True when TypeScript interface inheritance would reject the constraints or silently drop a type.</returns>
    private bool NeedsIntersectionAlias(IrModel model, IrComposition composition)
    {
        foreach (var type in composition.Types)
        {
            if (type is not IrModelReference reference)
                return true;
            if (ModelsByName.TryGetValue(reference.ModelName, out var parent) &&
                (parent.ScalarType is not null || parent.Composition is { Kind: IrCompositionKind.OneOf or IrCompositionKind.AnyOf }))
                return true;
        }

        if (composition.Types.Count < 2)
            return false;
        foreach (var members in CollectInheritedProperties(model).Values)
        {
            if (members.Skip(1).Any(member => !HasEquivalentPropertyContract(member, members[0])))
                return true;
        }
        return false;
    }

    /// <summary>Preserves the dynamic keys permitted by an open JSON object in either declaration style.</summary>
    /// <returns>The shared index-signature contract used by interfaces and intersection aliases.</returns>
    private static GenericTypeNode AdditionalProperties() =>
        new(new("Record"), [new SimpleTypeNode(new("string")), new SimpleTypeNode(new("unknown"))]);

    /// <summary>Builds a model interface including inherited properties and any permitted dynamic keys.</summary>
    /// <param name="model">The declared object model.</param>
    /// <returns>The generated interface.</returns>
    public InterfaceDeclarationNode BuildInterface(IrModel model)
    {
        var name = new IdentifierNode(model.Name);
        var comment = !string.IsNullOrEmpty(model.Description)
            ? new CommentNode(model.Description, CommentKind.JSDoc)
            : null;
        
        // allOf intersects inherited and local constraints instead of discarding local overrides.
        var inherited = CollectInheritedProperties(model);
        var properties = model.Properties
            .Where(property => !inherited.TryGetValue(property.OriginalName, out var bases) ||
                !bases.All(baseProperty => HasEquivalentPropertyContract(property, baseProperty)))
            .Select(property =>
            inherited.TryGetValue(property.OriginalName, out var bases)
                ? BuildIntersectedProperty(property, bases)
                : BuildProperty(property)).ToList<DeclarationNode>();

        var baseTypes = ImmutableList<TypeNode>.Empty;
        if (ZodJsonValue.Enabled(_options) && model.OriginalSchema?.AdditionalPropertiesAllowed == true)
            baseTypes = baseTypes.Add(AdditionalProperties());
        if (model.Composition?.Kind == IrCompositionKind.AllOf && model.Composition.Types.Count > 0)
        {
            // A repeated reference does not add a new constraint or a second base type.
            baseTypes = baseTypes.AddRange(model.Composition.Types
                .OfType<IrModelReference>()
                .DistinctBy(reference => reference.ModelName, StringComparer.Ordinal)
                .Select(reference => BuildType(reference)));
        }
        
        return new InterfaceDeclarationNode(
            name: name,
            accessModifier: AccessModifier.Public,
            baseTypes: baseTypes,
            members: properties.ToImmutableList(),
            documentation: comment);
    }
    
    /// <summary>Собирает объявления всех свойств, наследуемых по графу allOf.</summary>
    /// <param name="model">Модель, базовые типы которой проверяются.</param>
    /// <returns>Наследуемые объявления, индексированные по исходному имени в данных.</returns>
    private Dictionary<string, List<IrProperty>> CollectInheritedProperties(IrModel model)
    {
        var result = new Dictionary<string, List<IrProperty>>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        // Traverse each reachable base once, retaining declarations with the same wire name.
        void Collect(IrModel current)
        {
            if (current.Composition is not { Kind: IrCompositionKind.AllOf } composition)
                return;
            foreach (var reference in composition.Types.OfType<IrModelReference>())
            {
                if (!visited.Add(reference.ModelName) || !ModelsByName.TryGetValue(reference.ModelName, out var parent))
                    continue;
                foreach (var property in parent.Properties)
                {
                    if (!result.TryGetValue(property.OriginalName, out var declarations))
                        result[property.OriginalName] = declarations = [];
                    declarations.Add(property);
                }
                Collect(parent);
            }
        }
        Collect(model);
        return result;
    }

    /// <summary>Tests whether a local property adds any constraints to an inherited wire member.</summary>
    /// <param name="left">The local declaration.</param>
    /// <param name="right">One declaration reachable through the base graph.</param>
    /// <returns>True when presence, nullability, constraints and the underlying types agree.</returns>
    private static bool HasEquivalentPropertyContract(IrProperty left, IrProperty right) =>
        (left.IsRequired && !IsOptionalMemberType(left.Type)) ==
            (right.IsRequired && !IsOptionalMemberType(right.Type)) &&
        left.Constraints == right.Constraints &&
        IrTypeComparer.AreSemanticallyEqual(left.Type, right.Type, ignorePresence: false);

    /// <summary>Intersects distinct value types while resolving required presence across all bases.</summary>
    /// <param name="property">The locally declared property.</param>
    /// <param name="bases">All inherited declarations of this wire member, in traversal order.</param>
    /// <returns>A single value type or an intersection retaining the distinct null and value constraints.</returns>
    private PropertyDeclarationNode BuildIntersectedProperty(IrProperty property, IReadOnlyList<IrProperty> bases)
    {
        var declarations = bases.Append(property).ToArray();
        var intersection = BuildIntersectionType(new IrIntersectionType
        {
            Types = declarations.Select(declaration => UnwrapMemberOptional(declaration.Type)).ToArray()
        });
        var required = declarations.Any(item => item.IsRequired && !IsOptionalMemberType(item.Type));
        var comment = string.IsNullOrEmpty(property.Description) ? null : new CommentNode(property.Description, CommentKind.JSDoc);
        var defaultValue = property.Constraints?.DefaultValue is { } value ? BuildLiteralFromValue(value) : null;
        return new PropertyDeclarationNode(new IdentifierNode(property.Name), intersection,
            isRequired: required, accessor: PropertyAccessorKind.Get, defaultValue: defaultValue,
            documentation: comment, constraints: property.Constraints);
    }

    /// <summary>
    /// Builds a model property, preserving required presence independently from nullable or optional value types.
    /// </summary>
    /// <param name="property">The source IR property.</param>
    /// <returns>The property declaration with the original presence and value constraints.</returns>
    public PropertyDeclarationNode BuildProperty(IrProperty property)
    {
        var name = new IdentifierNode(property.Name);
        var type = BuildInterfacePropertyTypeNode(property);
        
        var comment = !string.IsNullOrEmpty(property.Description)
            ? new CommentNode(property.Description, CommentKind.JSDoc)
            : null;
        
        var defaultValue = property.Constraints?.DefaultValue != null
            ? BuildLiteralFromValue(property.Constraints.DefaultValue)
            : null;
        
        return new PropertyDeclarationNode(
            name: name,
            type: type,
            isRequired: property.IsRequired && !IsOptionalMemberType(property.Type),
            accessor: PropertyAccessorKind.Get,
            defaultValue: defaultValue,
            documentation: comment,
            constraints: property.Constraints);
    }
    
    /// <summary>Produces the selected enum representation and the validators' shared ordered values.</summary>
    /// <param name="enumModel">The wire enum and its declared names.</param>
    /// <param name="importPath">An optional custom base directory for dependent symbols.</param>
    /// <param name="fileOrganization">The generated directory layout.</param>
    /// <returns>A complete TypeScript model module.</returns>
    /// <exception cref="InvalidOperationException">The configured representation or an enum member is invalid.</exception>
    public SourceFileNode BuildSourceFile(IrEnum enumModel, string? importPath = null, FileOrganization? fileOrganization = null)
    {

        var imports = BuildImports(Array.Empty<string>(), importPath, fileOrganization, FileCategory.Models, enumModel.Name);
        var declarations = new TypeScriptEnumBuilder(_namingConverter).Build(enumModel,
            _options?.EnumFormat ?? TypeScriptOptionIds.EnumFormat.Union);
        var exports = declarations.Select(d => new ExportNode(d, ExportKind.Named)).ToImmutableList();

        var enumFileBase = _namingConverter.ToCamelCase(enumModel.OriginalName);
        return new SourceFileNode(
            imports: imports,
            exports: exports,
            declarations: declarations,
            fileDocumentation: TypeScriptDoc.FileHeader(
                $"{enumFileBase}.ts",
                $"models/{enumFileBase}",
                string.IsNullOrWhiteSpace(enumModel.Description) ? $"{enumModel.Name} enumeration, wire values and type guard." : enumModel.Description));
    }

    /// <summary>Maps a primitive to its wire type or the type selected by its time adapter.</summary>
    /// <param name="primitiveType">The primitive and its OpenAPI format.</param>
    /// <returns>The TypeScript type used in this builder's declarations.</returns>
    private TypeNode BuildPrimitiveType(IrPrimitiveType primitiveType)
    {
        if (TimeProjection?.Primitive(primitiveType) is { } projection)
            return new SimpleTypeNode(new(projection.Type));

        if (_options?.ExactJsonNumbers == true && TypeScriptExactJson.IsExact(primitiveType))
            return TypeScriptExactJson.LosslessNumber();

        var typeName = MapPrimitiveToTypeScript(primitiveType.PrimitiveKind);
        return new SimpleTypeNode(
            name: new IdentifierNode(typeName),
            isPrimitive: true,
            isNullable: false,
            isOptional: false);
    }
    
    /// <summary>Resolves model and enum references through the current projection.</summary>
    /// <param name="modelReference">The document-level reference before projection.</param>
    /// <returns>The projected name, or the original declaration for wire and timeless types.</returns>
    private SimpleTypeNode BuildModelReference(IrModelReference modelReference)
    {
        return new SimpleTypeNode(
            name: new IdentifierNode(TimeProjection?.TypeName(modelReference.ModelName) ?? modelReference.ModelName),
            isPrimitive: false,
            isNullable: false,
            isOptional: false);
    }
    
    private TypeNode BuildArrayType(IrArrayType arrayType)
    {
        var elementType = BuildType(arrayType.ElementType);
        return new ArrayTypeNode(elementType, isNullable: false, isOptional: false);
    }
    
    private TypeNode BuildDictionaryType(IrDictionaryType dictionaryType)
    {
        var keyType = BuildType(dictionaryType.KeyType);
        var valueType = BuildType(dictionaryType.ValueType);
        return new DictionaryTypeNode(keyType, valueType, isNullable: false, isOptional: false);
    }
    
    private TypeNode BuildUnionType(IrUnionType unionType)
    {
        var types = unionType.Types.Select(BuildType).ToImmutableList();
        if (types.Count == 0)
            return new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: true);
        if (types.Count == 1)
            return types[0];
        return new UnionTypeNode(types);
    }

    /// <summary>Intersects each distinct constraint in declaration order without losing optional or nullable branches.</summary>
    /// <param name="intersectionType">The unrendered value constraints, possibly repeated through a diamond of references.</param>
    /// <returns>A single value, an ordered intersection, or unknown for a vacuous constraint.</returns>
    private TypeNode BuildIntersectionType(IrIntersectionType intersectionType)
    {
        var unique = new List<IrType>();
        foreach (var candidate in intersectionType.Types)
        {
            if (!unique.Any(value => IrTypeComparer.AreSemanticallyEqual(value, candidate, ignorePresence: false)))
                unique.Add(candidate);
        }
        var types = unique.Select(BuildType).ToImmutableList();
        if (types.Count == 0)
            return new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: true);
        if (types.Count == 1)
            return types[0];
        return new IntersectionTypeNode(types);
    }
    
    private TypeNode BuildNullableType(IrNullableType nullableType)
    {
        var innerType = BuildType(nullableType.InnerType);
        return new NullableTypeNode(innerType);
    }
    
    private TypeNode BuildOptionalType(IrOptionalType optionalType)
    {
        var innerType = BuildType(optionalType.InnerType);
        return new OptionalTypeNode(innerType);
    }
    
    /// <summary>
    /// Проверяет, допускает ли TypeNode значение null (в объединении или как NullableType).
    /// </summary>
    private static bool IsTypeNullable(TypeNode type)
    {
        return type switch
        {
            NullableTypeNode => true,
            UnionTypeNode union when union.Types.Any(t =>
                t is NullableTypeNode ||
                t is SimpleTypeNode st && st.Name.Name is "null" or "undefined") => true,
            SimpleTypeNode simple when simple.IsNullable => true,
            ArrayTypeNode array when array.IsNullable => true,
            GenericTypeNode generic when generic.IsNullable => true,
            DictionaryTypeNode dict when dict.IsNullable => true,
            IntersectionTypeNode intersection when intersection.IsNullable => true,
            RawTypeNode raw when raw.IsNullable => true,
            _ => false
        };
    }
    
    private string MapPrimitiveToTypeScript(IrPrimitiveKind primitiveKind)
    {
        return primitiveKind switch
        {
            IrPrimitiveKind.String => "string",
            IrPrimitiveKind.Number => "number",
            IrPrimitiveKind.Integer => "number",
            IrPrimitiveKind.Long => "number",
            IrPrimitiveKind.Boolean => "boolean",
            IrPrimitiveKind.DateTime => "string", // ISO string в TypeScript
            IrPrimitiveKind.Date => "string",
            IrPrimitiveKind.Time => "string",
            IrPrimitiveKind.Binary => "Blob",
            IrPrimitiveKind.ByteArray => "Uint8Array",
            IrPrimitiveKind.Uuid => "string",
            IrPrimitiveKind.Any => "any",
            IrPrimitiveKind.Void => "void",
            IrPrimitiveKind.Null => "null",
            IrPrimitiveKind.File => "Blob",
            _ => "unknown"
        };
    }
    
    /// <summary>Collects named dependencies from aliases, members and inherited intersections.</summary>
    /// <param name="model">The declared TypeScript model.</param>
    /// <returns>The referenced model names.</returns>
    private IReadOnlyList<string> ExtractDependencies(IrModel model)
    {
        var dependencies = new HashSet<string>();
        if (model.ScalarType is { } scalar)
            ExtractDependenciesFromType(scalar, dependencies);
        
        var inherited = CollectInheritedProperties(model);
        foreach (var property in model.Properties)
        {
            if (inherited.TryGetValue(property.OriginalName, out var equivalentBases) &&
                equivalentBases.All(baseProperty => HasEquivalentPropertyContract(property, baseProperty)))
                continue;
            ExtractDependenciesFromType(property.Type, dependencies);
            if (!inherited.TryGetValue(property.OriginalName, out var bases)) continue;
            foreach (var parentProperty in bases)
            {
                ExtractDependenciesFromType(parentProperty.Type, dependencies);
            }
        }
        
        if (model.Composition != null)
        {
            foreach (var type in model.Composition.Types)
            {
                ExtractDependenciesFromType(type, dependencies);
            }
        }
        
        return dependencies.ToList();
    }
    
    private void ExtractDependenciesFromType(IrType type, HashSet<string> dependencies)
    {
        switch (type)
        {
            case IrModelReference modelRef:
                dependencies.Add(modelRef.ModelName);
                break;
            case IrArrayType arrayType:
                ExtractDependenciesFromType(arrayType.ElementType, dependencies);
                break;
            case IrDictionaryType dictType:
                ExtractDependenciesFromType(dictType.KeyType, dependencies);
                ExtractDependenciesFromType(dictType.ValueType, dependencies);
                break;
            case IrUnionType unionType:
                foreach (var t in unionType.Types)
                    ExtractDependenciesFromType(t, dependencies);
                break;
            case IrIntersectionType intersectionType:
                foreach (var t in intersectionType.Types)
                    ExtractDependenciesFromType(t, dependencies);
                break;
            case IrNullableType nullableType:
                ExtractDependenciesFromType(nullableType.InnerType, dependencies);
                break;
            case IrOptionalType optionalType:
                ExtractDependenciesFromType(optionalType.InnerType, dependencies);
                break;
        }
    }
    
    /// <summary>
    /// Builds the default Axios function for an operation without mutable transport state.
    /// </summary>
    /// <param name="operation">The HTTP operation to map.</param>
    /// <param name="isExported">Whether the function is exported.</param>
    /// <returns>The operation function declaration.</returns>
    public FunctionDeclarationNode BuildFunction(IrOperation operation, bool isExported = false) =>
        BuildFunctionForTransport(operation, "axios", isExported);

    /// <summary>Builds an operation function with its transport supplied explicitly by the caller.</summary>
    /// <param name="operation">The HTTP operation to map.</param>
    /// <param name="transport">The selected HTTP transport.</param>
    /// <param name="isExported">Whether the function is exported.</param>
    /// <returns>The transport-specific function declaration.</returns>
    private FunctionDeclarationNode BuildFunctionForTransport(IrOperation operation, string transport, bool isExported)
    {
        var name = new IdentifierNode(operation.MethodName);
        
        var useResultType = UseParamsStyleEndpointTransport(transport)
            && operation.Responses.Any(r => r.Type != null);
        var returnType = useResultType
            ? new GenericTypeNode(
                new IdentifierNode("Promise"),
                new[] { new SimpleTypeNode(new IdentifierNode(TypeScriptResultsAstBuilder.ComposeResultTypeName(_namingConverter, operation.MethodName, _options?.ResultTypePrefix, _options?.ResultTypeSuffix)), isPrimitive: false) }.ToImmutableList())
            : ExtractReturnType(operation.Responses);
        
        var comment = !string.IsNullOrEmpty(operation.Description)
            ? new CommentNode(operation.Description, CommentKind.JSDoc)
            : !string.IsNullOrEmpty(operation.Summary)
                ? new CommentNode(operation.Summary, CommentKind.JSDoc)
                : null;
        
        var parameters = BuildFunctionParameters(operation, transport);
        var body = BuildFunctionBody(operation, transport);
        
        return new FunctionDeclarationNode(
            name: name,
            returnType: returnType,
            parameters: parameters,
            body: body,
            isArrowFunction: false,
            isAsync: true,
            documentation: comment,
            isExported: isExported);
    }
    
    /// <summary>
    /// Builds the document's models, enums, and optional endpoints using the shared declaration order.
    /// </summary>
    /// <param name="document">The finalized document associated with this builder.</param>
    /// <param name="importPath">An optional import directory override.</param>
    /// <param name="fileOrganization">The generated source layout.</param>
    /// <param name="includeOperationEndpointFiles">Whether to include endpoint source files.</param>
    /// <returns>The generated source declarations in dependency order.</returns>
    public IReadOnlyList<SourceFileNode> BuildSourceFiles(
        IrDocument document,
        string? importPath = null,
        FileOrganization? fileOrganization = null,
        bool includeOperationEndpointFiles = false)
    {
        var sourceFiles = new List<SourceFileNode>();
        
        foreach (var model in DocumentContext.ModelsInDependencyOrder)
            sourceFiles.Add(BuildSourceFile(model, importPath, fileOrganization));
        
        // Генерируем enum'ы
        foreach (var enumModel in document.Enums)
        {
            sourceFiles.Add(BuildSourceFile(enumModel, importPath, fileOrganization));
        }
        
        if (includeOperationEndpointFiles)
        {
            foreach (var client in document.Clients)
            {
                foreach (var operation in client.Operations)
                {
                    var transport = InferDefaultEndpointTransport();
                    sourceFiles.Add(BuildSourceFileForOperation(operation, importPath, fileOrganization, transport));
                }
            }
        }

        return sourceFiles;
    }

    /// <summary>Determines whether the transport uses the shared operation parameter object.</summary>
    /// <param name="transport">The explicitly selected transport.</param>
    /// <returns>Whether to emit a params-object function signature.</returns>
    private static bool UseParamsStyleEndpointTransport(string transport) =>
        transport is TypeScriptOptionIds.Transport.Axios or TypeScriptOptionIds.Transport.Fetch or TypeScriptOptionIds.Transport.Solid;

    private string InferDefaultEndpointTransport()
    {
        if (_options?.Transports?.Contains("axios") == true)
            return "axios";
        return "fetch";
    }
    
    /// <summary>
    /// Builds one source file containing all operations of an API client.
    /// </summary>
    /// <param name="client">The client operation group.</param>
    /// <param name="importPath">An optional import directory override.</param>
    /// <param name="fileOrganization">The generated source layout.</param>
    /// <returns>The client source file.</returns>
    public SourceFileNode BuildSourceFile(IrClient client, string? importPath = null, FileOrganization? fileOrganization = null)
    {

        var imports = BuildImports(ExtractDependencies(client), importPath, fileOrganization, FileCategory.Clients);
        var transport = InferDefaultEndpointTransport();
        var declarations = client.Operations.Select(op => (DeclarationNode)BuildFunctionForTransport(op, transport, isExported: false)).ToList();
        var exports = declarations.Select(d => new ExportNode(d, ExportKind.Named)).ToImmutableList();

        var clientFileBase = _namingConverter.ToCamelCase(client.Name);
        return new SourceFileNode(
            imports: imports,
            exports: exports,
            declarations: declarations,
            fileDocumentation: TypeScriptDoc.FileHeader(
                $"{clientFileBase}.ts",
                $"endpoints/{clientFileBase}",
                $"HTTP client functions for the {client.Name} API."));
    }

    /// <summary>
    /// Builds one operation source file without changing the builder's transport state.
    /// </summary>
    /// <param name="operation">The HTTP operation contract.</param>
    /// <param name="importPath">An optional import directory override.</param>
    /// <param name="fileOrganization">The generated source layout.</param>
    /// <param name="transport">The selected transport implementation.</param>
    /// <returns>The transport operation source file.</returns>
    public SourceFileNode BuildSourceFileForOperation(
        IrOperation operation,
        string? importPath = null,
        FileOrganization? fileOrganization = null,
        string transport = "axios")
    {
        var client = new IrClient { Name = "Temp", Operations = new[] { operation } };

        var dependencies = UseParamsStyleEndpointTransport(transport)
            ? Array.Empty<string>()
            : ExtractDependencies(client, excludeResponseModels: false);
        var imports = BuildImports(dependencies, importPath, fileOrganization, FileCategory.Clients, currentOperationName: operation.OriginalMethodName);

        imports = transport switch
        {
            "axios" => AddAxiosAndParamsImports(imports, operation, fileOrganization),
            TypeScriptOptionIds.Transport.Fetch or TypeScriptOptionIds.Transport.Solid =>
                AddFetchAndParamsImports(imports, operation, fileOrganization, transport),
            _ => imports
        };

        var declarations = new List<DeclarationNode> { BuildFunctionForTransport(operation, transport, isExported: true) };
        var exports = declarations.Select(d => new ExportNode(d, ExportKind.Named)).ToImmutableList();

        var endpointFileBase = _namingConverter.ToCamelCase(operation.OriginalMethodName);
        return new SourceFileNode(
            imports: imports,
            exports: exports,
            declarations: declarations,
            fileDocumentation: TypeScriptDoc.FileHeader(
                $"{endpointFileBase}.{transport}.ts",
                $"endpoints/{endpointFileBase}",
                $"{transport} client for the {operation.MethodName} operation."));
    }

    /// <summary>Adds the transport codec import unless an inline Zod schema already imported it.</summary>
    /// <param name="imports">The imports already collected for the endpoint file.</param>
    /// <param name="operation">The endpoint contract.</param>
    /// <param name="needsResponseCodec">Whether the endpoint decodes a JSON response.</param>
    private void AddExactJsonImport(List<ImportNode> imports, IrOperation operation, bool needsResponseCodec)
    {
        if (_options?.ExactJsonNumbers == true
            && (operation.RequestBody is { IsJson: true } || needsResponseCodec)
            && !imports.Any(import => import.From == TypeScriptExactJson.PackageName))
            imports.Add(TypeScriptExactJson.Import());
    }

    /// <summary>Identifies Axios operations whose response body can be read as JSON text.</summary>
    /// <param name="operation">The endpoint contract.</param>
    /// <returns>Whether a response can reach the JSON fallback, including errors on binary operations.</returns>
    private static bool HasExactAxiosResponse(IrOperation operation) =>
        operation.Responses.Any(response => response.Type != null)
        && !operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the configured Axios default without allowing an exported name to shadow generated parameters.
    /// </summary>
    /// <returns>The qualified default client expression and its runtime import.</returns>
    private (ExpressionNode DefaultClient, ImportNode Import) GetAxiosInstanceImport()
    {
        var path = _options?.Axios?.CustomInstancePath;
        var name = _options?.Axios?.CustomInstanceName;

        if (!string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(name))
        {
            return (Member(Id("axiosDefaults"), name), new ImportNode(
                items: new[] { new IdentifierNode("axiosDefaults") }.ToImmutableList(),
                from: NormalizeModuleSpecifier(path),
                kind: ImportKind.Namespace));
        }

        return (Id("axios"), new ImportNode(
            items: new[] { new IdentifierNode("axios") }.ToImmutableList(),
            from: "axios",
            kind: ImportKind.Default));
    }

    /// <summary>
    /// Turns a configured path into a TypeScript import specifier: normalises separators and strips a trailing
    /// <c>.ts</c>/<c>.tsx</c> extension (TypeScript specifiers are written without it).
    /// </summary>
    /// <remarks>
    /// Shared by every option that imports a user-provided module (the custom axios instance, the TanStack Query
    /// result-unwrap function) so they all emit the same specifier for the same configured path.
    /// </remarks>
    /// <param name="path">The configured module path, e.g. <c>@shared/api/api-mutator.ts</c>.</param>
    /// <returns>The import specifier, e.g. <c>@shared/api/api-mutator</c>.</returns>
    internal static string NormalizeModuleSpecifier(string path)
    {
        var specifier = path.Trim().Replace('\\', '/');
        if (specifier.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase))
            return specifier[..^4];
        if (specifier.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            return specifier[..^3];
        return specifier;
    }

    /// <summary>Collects Axios, schema, parameter and optional diagnostic imports for an operation.</summary>
    /// <param name="existingImports">Imports already associated with the operation.</param>
    /// <param name="operation">The endpoint contract.</param>
    /// <param name="fileOrganization">The generated file layout.</param>
    /// <returns>The ordered endpoint imports.</returns>
    private IReadOnlyList<ImportNode> AddAxiosAndParamsImports(
        IReadOnlyList<ImportNode> existingImports,
        IrOperation operation,
        FileOrganization? fileOrganization)
    {
        var result = new List<ImportNode>();

        var (_, axiosInstanceImport) = GetAxiosInstanceImport();
        result.Add(axiosInstanceImport);

        var parsingPolicy = TypeScriptResponseParsing.Enabled(operation, _options, axios: true);
        var emitHook = parsingPolicy && _options!.EmitResponseParseErrorHook;
        var axiosTypes = new List<IdentifierNode> { new("AxiosRequestConfig"), new("AxiosInstance") };
        if (emitHook)
            axiosTypes.Add(new IdentifierNode("AxiosResponse"));

        result.Add(new ImportNode(
            items: axiosTypes.ToImmutableList(),
            from: "axios",
            kind: ImportKind.Named,
            isTypeOnly: true));

        AddCommonEndpointImports(result, operation, fileOrganization);
        AddExactJsonImport(result, operation, needsResponseCodec: HasExactAxiosResponse(operation));
        if (_options?.UsesTransportDiagnostics(TypeScriptOptionIds.Transport.Axios) == true)
        {
            var module = TypeScriptResponseParsing.RelativeModule(fileOrganization, TypeScriptResponseParsing.AxiosDiagnosticsModule);
            result.Add(new ImportNode([new IdentifierNode("createValioAxiosCall")], module, ImportKind.Named));
            result.Add(new ImportNode([new IdentifierNode("ValioCallOptions")], module, ImportKind.Named, isTypeOnly: true));
        }
        if (parsingPolicy)
            result.AddRange(TypeScriptResponseParsing.Imports(fileOrganization, axios: true, emitHook: emitHook,
                readsAxiosText: HasExactAxiosResponse(operation)));
        result.AddRange(existingImports);
        return result;
    }

    /// <summary>Collects the types, validators and runtime helpers used by a Fetch or SolidStart operation.</summary>
    /// <param name="existingImports">The imports already required by the operation.</param>
    /// <param name="operation">The endpoint contract.</param>
    /// <param name="fileOrganization">The generated directory layout.</param>
    /// <param name="transport">The Fetch-based transport selecting the diagnostic profile.</param>
    /// <returns>All imports for the operation module.</returns>
    private IReadOnlyList<ImportNode> AddFetchAndParamsImports(
        IReadOnlyList<ImportNode> existingImports,
        IrOperation operation,
        FileOrganization? fileOrganization,
        string transport)
    {
        var result = new List<ImportNode>();

        AddCommonEndpointImports(result, operation, fileOrganization);
        AddExactJsonImport(result, operation, needsResponseCodec: operation.Responses.Any(r => r.Type != null)
            && !operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase));
        if (_options?.UsesTransportDiagnostics(transport) == true)
            result.AddRange(TypeScriptCallDiagnostics.Imports(
                TypeScriptResponseParsing.RelativeModule(fileOrganization, TypeScriptCallDiagnostics.ModulePath), stripObserver: true));
        if (TypeScriptResponseParsing.Enabled(operation, _options))
            result.AddRange(TypeScriptResponseParsing.Imports(fileOrganization, axios: false, emitHook: _options!.EmitResponseParseErrorHook));
        result.AddRange(existingImports);
        return result;
    }

    /// <summary>Collects operation types, validation schemas and optional diagnostics shared by Axios and Fetch.</summary>
    /// <param name="result">The imports collected for this operation.</param>
    /// <param name="operation">The operation whose schemas and types are used.</param>
    /// <param name="fileOrganization">The generated directory layout.</param>
    private void AddCommonEndpointImports(
        List<ImportNode> result,
        IrOperation operation,
        FileOrganization? fileOrganization)
    {
        var operationFileName = _namingConverter.ToCamelCase(operation.OriginalMethodName);

        var paramsBuilder = new TypeScriptParamsAstBuilder(DocumentContext, _namingConverter, BuildType);
        if (paramsBuilder.HasParameters(operation))
        {
            result.Add(new ImportNode(
                items: new[] { new IdentifierNode(paramsBuilder.ParamsInterfaceName(operation.MethodName)) }.ToImmutableList(),
                from: $"./{operationFileName}.params",
                kind: ImportKind.Named,
                isTypeOnly: true));
        }

        var resultsBuilder = new TypeScriptResultsAstBuilder(DocumentContext, _namingConverter, BuildType, _options?.ResultTypeSuffix, _options?.ResultTypePrefix);
        if (resultsBuilder.HasResponsesWithBody(operation))
        {
            result.Add(new ImportNode(
                items: new[] { new IdentifierNode(resultsBuilder.ResultTypeName(operation.MethodName)) }.ToImmutableList(),
                from: $"./{operationFileName}.results",
                kind: ImportKind.Named,
                isTypeOnly: true));
        }

        AddValidationSchemaImports(result, operation, fileOrganization);
        result.AddRange(TypeScriptClientValidation.Imports(_validation, fileOrganization, operation,
            TypeScriptResponseParsing.Enabled(operation, _options)));
    }

    /// <summary>Imports the request and response validators used by the generated HTTP client.</summary>
    /// <param name="result">The client module's imports.</param>
    /// <param name="operation">The endpoint whose inputs and outputs need validation.</param>
    /// <param name="fileOrganization">The generated directory layout.</param>
    private void AddValidationSchemaImports(
        List<ImportNode> result,
        IrOperation operation,
        FileOrganization? fileOrganization)
    {
        if (!_validation.IsEnabled)
            return;

        var opName = _namingConverter.ToPascalCase(operation.MethodName);
        var operationFileName = _namingConverter.ToCamelCase(operation.OriginalMethodName);
        // Model schemas are co-located with their models under modelsPath (not a separate schemas/ tree).
        var modelsPath = fileOrganization?.ModelsPath ?? "models";
        var hasParams = operation.PathParameters.Count > 0 || operation.QueryParameters.Count > 0;

        var paramsSchemaImports = TypeScriptParamsSchemasAstBuilder.SchemaNames(operation, opName);

        if (paramsSchemaImports.Count > 0)
        {
            result.Add(new ImportNode(
                items: paramsSchemaImports.ToImmutableList(),
                from: $"./{operationFileName}.params.schema",
                kind: ImportKind.Named));
        }

        // Вынесенные result-схемы (constructed-ответы: union/array/...) из {op}.results.schemas.
        var resultSchemaNames = ClientResultSchemaNames(operation);
        if (resultSchemaNames.Count > 0)
        {
            result.Add(new ImportNode(
                items: resultSchemaNames.OrderBy(n => n, StringComparer.Ordinal)
                    .Select(n => new IdentifierNode(n)).ToImmutableList(),
                from: $"./{operationFileName}.results.schemas",
                kind: ImportKind.Named));
        }

        // Model-схемы тела/голых-ответов. Схемы enum/model, на которые ссылаются типы параметров,
        // импортируются файлом {op}.params.schema.ts — клиенту они не нужны.
        var modelSchemaNames = ClientModelSchemaNames(operation);

        foreach (var modelName in modelSchemaNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            var modelFileName = GetModelFileName(modelName);
            result.Add(new ImportNode(
                items: new[] { new IdentifierNode($"{modelName}Schema") }.ToImmutableList(),
                from: $"../../{modelsPath}/{modelFileName}/{modelFileName}.schema",
                kind: ImportKind.Named));
        }

        if (_validation.UuidConstName is { } uuidConst
            && TypeScriptOptionIds.UuidFormat.Resolve(_options?.UuidFormat) == TypeScriptOptionIds.UuidFormat.Regex
            && operation.RequestBody is { Type: var bodyType }
            && ValidationTypes.IsValidatable(bodyType)
            && ValidationTypes.NeedsConstructedSchema(bodyType)
            && UuidFormatSupport.ContainsUuid(bodyType))
        {
            result.Add(new ImportNode(
                items: ImmutableList.Create(new IdentifierNode(uuidConst)),
                from: $"../../{modelsPath}/{TypeScriptOptionIds.UuidFormat.ConstFileName}",
                kind: ImportKind.Named));
        }

        // Runtime-импорты библиотеки (z / v / Type / Value) — зависят от генерируемых выражений.
        result.AddRange(_validation.RuntimeImports(
            ClientInlineConstructedTypes(operation), hasParams, ClientHasResponseValidation(operation)));
    }

    // Приватные вспомогательные методы для IR операций

    /// <summary>Builds the operation signature using an explicit transport selection.</summary>
    /// <param name="operation">The operation parameter contract.</param>
    /// <param name="transport">The selected HTTP transport.</param>
    /// <returns>The ordered function parameters.</returns>
    private IReadOnlyList<ParameterDeclarationNode> BuildFunctionParameters(IrOperation operation, string transport)
    {
        if (UseParamsStyleEndpointTransport(transport))
        {
            var paramsBuilder = new TypeScriptParamsAstBuilder(DocumentContext, _namingConverter, BuildType);
            var endpointParams = new List<ParameterDeclarationNode>();
            if (paramsBuilder.HasParameters(operation))
            {
                var paramsTypeName = paramsBuilder.ParamsInterfaceName(operation.MethodName);
                endpointParams.Add(new ParameterDeclarationNode(
                        name: new IdentifierNode("params"),
                        type: new SimpleTypeNode(new IdentifierNode(paramsTypeName), isPrimitive: false, isNullable: false, isOptional: false),
                        isRequired: true));
            }

            var optionsTypeName = transport == "axios"
                ? "AxiosRequestConfig"
                : "RequestInit";
            TypeNode optionsType = new SimpleTypeNode(new IdentifierNode(optionsTypeName), isPrimitive: false, isNullable: false, isOptional: false);
            if (TypeScriptResponseParsing.Enabled(operation, _options) && _options!.EmitResponseParseErrorHook)
                optionsType = TypeScriptResponseParsing.OptionsType(optionsType, axios: transport == "axios");
            if (_options?.UsesTransportDiagnostics(transport) == true)
                optionsType = new IntersectionTypeNode([optionsType, TypeScriptCallDiagnostics.OptionsType()]);
            var optionsDoc = transport == "axios"
                ? "Optional Axios request config (headers, timeout, etc.)"
                : "Optional RequestInit (headers, credentials, etc.)";
            endpointParams.Add(new ParameterDeclarationNode(
                name: new IdentifierNode("options"),
                type: optionsType,
                isRequired: false,
                documentation: new CommentNode(optionsDoc, CommentKind.JSDoc)));
            endpointParams.Add(new ParameterDeclarationNode(
                name: new IdentifierNode("signal"),
                type: new SimpleTypeNode(new IdentifierNode("AbortSignal"), isPrimitive: false, isNullable: false, isOptional: false),
                isRequired: false,
                documentation: new CommentNode("Optional AbortSignal for request cancellation", CommentKind.JSDoc)));
            endpointParams.Add(TypeScriptHttpClientInjection.Parameter(transport == "axios"
                ? new SimpleTypeNode(new IdentifierNode("AxiosInstance"))
                : new TypeQueryTypeNode(Id("fetch"))));
            return endpointParams.ToImmutableList();
        }

        var parameters = new List<ParameterDeclarationNode>();

        foreach (var param in operation.PathParameters)
        {
            var type = BuildType(param.Type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode(param.Name),
                type: type,
                isRequired: true));
        }

        foreach (var param in operation.QueryParameters)
        {
            var type = BuildType(param.Type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode(param.Name),
                type: type,
                isRequired: param.IsRequired));
        }

        foreach (var param in operation.HeaderParameters)
        {
            var type = BuildType(param.Type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode(param.Name),
                type: type,
                isRequired: param.IsRequired));
        }

        if (operation.RequestBody != null)
        {
            var bodyType = BuildType(operation.RequestBody.Type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode("request"),
                type: bodyType,
                isRequired: operation.RequestBody.IsRequired));
        }

        return parameters.ToImmutableList();
    }
    
    /// <summary>
    /// Builds an operation body using the explicitly selected transport.
    /// </summary>
    /// <param name="operation">The operation to generate.</param>
    /// <param name="transport">The selected HTTP transport.</param>
    /// <returns>The function body, or null for an unsupported transport.</returns>
    private BlockNode? BuildFunctionBody(IrOperation operation, string transport)
    {
        return transport switch
        {
            "axios" => BuildAxiosFunctionBody(operation),
            TypeScriptOptionIds.Transport.Fetch or TypeScriptOptionIds.Transport.Solid => BuildFetchFunctionBody(operation, transport),
            _ => null
        };
    }
    
    /// <summary>Builds the Axios request and dispatches all documented response status variants.</summary>
    /// <param name="operation">The operation whose endpoint is generated.</param>
    /// <returns>The complete Axios operation body.</returns>
    private BlockNode BuildAxiosFunctionBody(IrOperation operation)
    {
        var statements = new List<StatementNode>();
        var diagnostics = _options?.UsesTransportDiagnostics(TypeScriptOptionIds.Transport.Axios) == true;
        var ctx = PrepareHttpParamSourcesWithOptionalZod(operation, diagnostics);
        statements.AddRange(ctx.LeadingStatements);

        var routeSource = ctx.RouteSource;
        var querySource = ctx.QuerySource;
        var bodySource = ctx.BodySource;
        var headersSource = ctx.HeadersSource;

        var (defaultAxiosClient, _) = GetAxiosInstanceImport();
        statements.Add(TypeScriptHttpClientInjection.Declaration(defaultAxiosClient, "axiosInstance"));
        statements.Add(CreateBlankLineStatement());

        var paramsSource = new Axios.Models.AxiosConfigParamsSource(routeSource, querySource, bodySource, headersSource);
        var axiosBuilder = new Axios.Ast.Builders.AxiosAstBuilder(DocumentContext, _namingConverter, BuildType);
        var inlineQuery = operation.Path.Contains('?') || operation.Path.Contains('#')
            ? operation.QueryParameters.ToArray()
            : operation.QueryParameters.Where(TypeScriptQueryString.IsFormArray).ToArray();
        var wireQueryParameters = operation.QueryParameters;
        ExpressionNode? requestUrl = null;
        if (inlineQuery.Length > 0)
        {
            requestUrl = TypeScriptQueryString.AppendQueryToUrl(new IrOperation(operation) { QueryParameters = inlineQuery },
                axiosBuilder.BuildUrlWithSource(operation, routeSource), querySource, ctx.QueryMayBeUndefined, statements);
            wireQueryParameters = operation.QueryParameters.Except(inlineQuery).ToArray();
        }
        var configNode = axiosBuilder.BuildAxiosConfigWithParams(operation, paramsSource,
            _options?.ExactJsonNumbers == true, requestUrl, wireQueryParameters);

        // Используем unknown — не добавляем импорт модели body, работаем с params
        var bodyTypeNode = new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: true);
        var axiosConfigGeneric = new GenericTypeNode(
            new IdentifierNode("AxiosRequestConfig"),
            new[] { bodyTypeNode }.ToImmutableList());

        var useResultType = operation.Responses.Any(r => r.Type != null);
        var negotiatedResponse = TypeScriptResponseMedia.HasAlternatives(operation);
        var binaryResponse = TypeScriptRawBody.HasBinary(operation);
        var rawResponse = binaryResponse || TypeScriptRawBody.HasText(operation);
        var includeResponseHeaders = _options?.IncludeResponseHeaders == true;
        var parsingPolicy = TypeScriptResponseParsing.Enabled(operation, _options, axios: true);
        var emitHook = parsingPolicy && _options!.EmitResponseParseErrorHook;
        var preserveFailureMetadata = includeResponseHeaders || parsingPolicy;
        var readsAxiosText = parsingPolicy && HasExactAxiosResponse(operation);
        var operationReturnType = useResultType
            ? new SimpleTypeNode(new IdentifierNode("unknown"), isPrimitive: false)
            : ExtractReturnType(operation.Responses);

        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("baseConfig"),
            type: axiosConfigGeneric,
            initializer: configNode));

        var optionsRef = new IdentifierExpressionNode(new IdentifierNode("options"));
        var signalRef = new IdentifierExpressionNode(new IdentifierNode("signal"));
        var emptyObject = new ObjectLiteralExpressionNode(ImmutableList<PropertyAssignmentNode>.Empty);
        var optionsSpread = new BinaryExpressionNode(TypeScriptResponseParsing.RequestOptions(optionsRef, emitHook),
            BinaryOperator.NullishCoalescing, emptyObject);
        var signalSpread = new ConditionalExpressionNode(
            signalRef,
            new ObjectLiteralExpressionNode(new[]
            {
                new PropertyAssignmentNode(new IdentifierNode("signal"), signalRef)
            }.ToImmutableList()),
            emptyObject);

        var placeholderId = new IdentifierNode("_");
        var mergedConfigProps = new List<PropertyAssignmentNode>
        {
            new(placeholderId, new IdentifierExpressionNode(new IdentifierNode("baseConfig")), isSpread: true),
            new(placeholderId, optionsSpread, isSpread: true),
            new(placeholderId, signalSpread, isSpread: true)
        };
        if (Axios.Ast.Builders.AxiosAstBuilder.HasOperationHeaders(operation))
        {
            mergedConfigProps.Add(new PropertyAssignmentNode(new IdentifierNode("headers"),
                new ObjectLiteralExpressionNode([
                    new PropertyAssignmentNode(placeholderId, Member(Id("baseConfig"), "headers"), isSpread: true),
                    new PropertyAssignmentNode(placeholderId,
                        new MemberAccessExpressionNode(optionsRef, new IdentifierNode("headers"), useOptionalChaining: true),
                        isSpread: true)
                ])));
        }
        var exactJsonNumbers = _options?.ExactJsonNumbers == true;
        if (exactJsonNumbers && operation.RequestBody is { IsJson: true })
            mergedConfigProps.Add(new PropertyAssignmentNode(new IdentifierNode("transformRequest"),
                new ArrayLiteralExpressionNode([TypeScriptExactJson.AxiosRequestTransform()])));
        if (negotiatedResponse || readsAxiosText || rawResponse)
        {
            var identityTransform = new ArrowFunctionExpressionNode([new(new IdentifierNode("data"), type: null)], Id("data"));
            mergedConfigProps.Add(new PropertyAssignmentNode(new IdentifierNode("responseType"), Str(binaryResponse ? "arraybuffer" : "text")));
            mergedConfigProps.Add(new PropertyAssignmentNode(new IdentifierNode("transformResponse"),
                new ArrayLiteralExpressionNode([identityTransform])));
        }
        else if (exactJsonNumbers && HasExactAxiosResponse(operation))
        {
            mergedConfigProps.Add(new PropertyAssignmentNode(new IdentifierNode("responseType"), Str("text")));
            mergedConfigProps.Add(new PropertyAssignmentNode(new IdentifierNode("transformResponse"),
                new ArrayLiteralExpressionNode([TypeScriptExactJson.AxiosResponseTransform(includeResponseHeaders)])));
        }

        if (useResultType)
        {
            mergedConfigProps.Add(new PropertyAssignmentNode(
                new IdentifierNode("validateStatus"),
                new ArrowFunctionExpressionNode(
                    ImmutableList<ParameterDeclarationNode>.Empty,
                    new LiteralExpressionNode(true, LiteralKind.Boolean))));
        }

        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("axiosConfig"),
            type: axiosConfigGeneric,
            initializer: new ObjectLiteralExpressionNode(mergedConfigProps.ToImmutableList(), type: null, metadata: null, preferMultilineFormat: true)));

        ExpressionNode axiosCall = diagnostics
            ? new CallExpressionNode(Member(Id("valioCall"), "request"), [Id("axiosInstance"), Id("axiosConfig")])
            : new Axios.Ast.Nodes.AxiosCallExpressionNode(Id("axiosInstance"), Id("axiosConfig"));

        statements.Add(CreateBlankLineStatement());
        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("response"),
            type: null,
            initializer: new AwaitExpressionNode(axiosCall)));
        statements.Add(CreateBlankLineStatement());
        if (diagnostics && !useResultType)
            statements.Add(new ExpressionStatementNode(new CallExpressionNode(Member(Id("valioCall"), "decoded"), [Member(Id("response"), "data")])));

        if (useResultType)
        {
            if (preserveFailureMetadata || negotiatedResponse || rawResponse)
                statements.AddRange(TypeScriptResponseHeaders.ReadAxios(Member(Id("response"), "headers")));
            if (parsingPolicy)
                TypeScriptResponseParsing.AddAxiosParser(operation, _options!, statements);
            var bodyStart = statements.Count;

            ExpressionNode responseBody = operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
                ? Id("undefined")
                : Member(Id("response"), "data");
            statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("responseStatus"),
                initializer: Member(Id("response"), "status")));
            var responseStatusRef = Id("responseStatus");
            if (negotiatedResponse || preserveFailureMetadata || rawResponse)
            {
                var contentType = new CallExpressionNode(Member(Id("Reflect"), "get"), [Id("responseHeaders"), Str("content-type")]);
                TypeScriptResponseMedia.AddContentTypeGuards(operation, Id("response"), contentType, statements, preserveFailureMetadata);
                var failureFallback = preserveFailureMetadata
                    ? TypeScriptResponseBody.AddFailureFallback(operation, responseStatusRef, contentType, statements)
                    : null;
                if (rawResponse)
                {
                    if (!negotiatedResponse && failureFallback == null && !readsAxiosText)
                        statements.Add(new VariableDeclarationStatementNode(new("responseMediaType"),
                            initializer: TypeScriptResponseMedia.NormalizeContentType(contentType)));
                    var text = binaryResponse ? TypeScriptRawBody.AxiosText(responseBody) : responseBody;
                    var json = readsAxiosText
                        ? TypeScriptResponseParsing.ReadAxiosJson(operation, responseStatusRef, text, contentType, exactJsonNumbers)
                        : TypeScriptResponseMedia.DecodeAxiosResponse(text, exactJsonNumbers);
                    responseBody = TypeScriptRawBody.SelectAxios(operation, responseStatusRef, responseBody, contentType, json, text);
                    if (includeResponseHeaders && !parsingPolicy)
                        responseBody = TypeScriptResponseBody.DecodeFailure(responseStatusRef, responseBody);
                    responseBody = TypeScriptResponseBody.Read(operation, responseStatusRef, responseBody);
                }
                else if (readsAxiosText)
                {
                    responseBody = TypeScriptResponseParsing.ReadAxiosJson(operation, responseStatusRef, responseBody, contentType, exactJsonNumbers);
                    responseBody = TypeScriptResponseBody.Read(operation, responseStatusRef, responseBody);
                }
                else if (negotiatedResponse)
                {
                    responseBody = TypeScriptResponseMedia.DecodeAxiosResponse(responseBody, exactJsonNumbers);
                    if (includeResponseHeaders)
                        responseBody = TypeScriptResponseBody.DecodeFailure(responseStatusRef, responseBody);
                    responseBody = TypeScriptResponseBody.Read(operation, responseStatusRef, responseBody);
                }
                if (failureFallback is not null)
                    responseBody = new ConditionalExpressionNode(failureFallback, Id("undefined"), responseBody);
            }
            statements.Add(new VariableDeclarationStatementNode(new IdentifierNode("responseData"), initializer: responseBody));
            var responseDataRef = Id("responseData");
            if (diagnostics)
                statements.Add(new ExpressionStatementNode(new CallExpressionNode(Member(Id("valioCall"), "decoded"), [responseDataRef])));
            var hasResponseData = TypeScriptResponseBody.AddResponseDataAvailability(operation, responseDataRef,
                statements, preserveFailureMetadata);
            var resultType = TypeScriptResultsAstBuilder.ComposeResultTypeName(
                _namingConverter, operation.MethodName, _options?.ResultTypePrefix, _options?.ResultTypeSuffix);
            foreach (var resp in TypeScriptResponseBody.Variants(operation))
            {
                var isSuccessful = TypeScriptResponseBody.IsSuccess(resp.StatusCode);
                var parseCall = TypeScriptResponseMedia.SelectBody(operation, resp,
                    variant => BuildStatusResultBody(operation, variant, responseDataRef));
                if (readsAxiosText && !_validation.IsEnabled && resp.Type is not null)
                    parseCall = DeclaredResultBody(operation, resp, parseCall);
                if (_validation.IsEnabled && resp.Type != null && !ReferenceEquals(parseCall, responseDataRef))
                {
                    if (parsingPolicy)
                        parseCall = TypeScriptResponseParsing.Parse("schema", parseCall);
                    else if (includeResponseHeaders)
                        parseCall = TypeScriptResponseBody.ValidateFailure(resp, parseCall);
                }
                var responseBranch = new List<StatementNode>();
                parseCall = TypeScriptResponseBody.BindResultBody(parseCall, responseBranch);

                var returnObj = new ObjectLiteralExpressionNode(new[]
                {
                    new PropertyAssignmentNode(new IdentifierNode("status"),
                        TypeScriptResponseBody.ResultStatus(resp, responseStatusRef)),
                    new PropertyAssignmentNode(new IdentifierNode("body"), parseCall),
                    new PropertyAssignmentNode(new IdentifierNode("isSuccessful"),
                        new LiteralExpressionNode(isSuccessful, LiteralKind.Boolean)),
                    new PropertyAssignmentNode(new IdentifierNode("isFailed"),
                        new LiteralExpressionNode(!isSuccessful, LiteralKind.Boolean))
                }.ToImmutableList());

                var condition = TypeScriptResponseBody.MatchStatus(resp, responseStatusRef, hasResponseData);

                responseBranch.Add(new ReturnStatementNode(TypeScriptResponseBody.Result(resp,
                    TypeScriptResponseHeaders.Attach(returnObj, includeResponseHeaders), resultType)));
                statements.Add(new IfStatementNode(
                    condition,
                    new BlockNode(responseBranch),
                    null));
            }

            statements.Add(new ReturnStatementNode(
                TypeScriptResponseHeaders.Attach(new ObjectLiteralExpressionNode(new[]
                {
                    new PropertyAssignmentNode(new IdentifierNode("status"), responseStatusRef),
                    new PropertyAssignmentNode(new IdentifierNode("body"), responseDataRef),
                    // Undocumented status → catch-all `…ResultOther`, typed as a literal failure
                    // (isSuccessful: false, isFailed: true) so the result union stays discriminable.
                    new PropertyAssignmentNode(new IdentifierNode("isSuccessful"),
                        new LiteralExpressionNode(false, LiteralKind.Boolean)),
                    new PropertyAssignmentNode(new IdentifierNode("isFailed"),
                        new LiteralExpressionNode(true, LiteralKind.Boolean))
                }.ToImmutableList()), includeResponseHeaders)));
            if (parsingPolicy)
                TypeScriptResponseParsing.WrapResult(statements, bodyStart, includeResponseHeaders, _validation.DetailedValidation);
        }
        else if (operationReturnType is not SimpleTypeNode { Name.Name: "void" })
        {
            statements.Add(new VariableDeclarationStatementNode(
                new IdentifierNode("responseData"),
                type: null,
                initializer: new MemberAccessExpressionNode(
                    new IdentifierExpressionNode(new IdentifierNode("response")),
                    new IdentifierNode("data"))));

            if (_validation.IsEnabled)
            {
                var successResponse = operation.Responses.FirstOrDefault(r =>
                    int.TryParse(r.StatusCode, out var code) && code >= 200 && code < 300);
                if (successResponse?.Type is { } successType && ValidationTypes.IsValidatable(successType))
                {
                    var parseCall = CreateParseCall(ClientResponseSchemas.SchemaName(_namingConverter, operation, successResponse),
                        new IdentifierExpressionNode(new IdentifierNode("responseData")));
                    statements.Add(new VariableDeclarationStatementNode(
                        new IdentifierNode("parsedResponse"),
                        type: null,
                        initializer: parseCall));
                    statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("parsedResponse"))));
                }
                else
                {
                    statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("responseData"))));
                }
            }
            else
            {
                statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("responseData"))));
            }
        }

        if (!diagnostics)
            return new BlockNode(statements.ToImmutableList());

        return TypeScriptCallDiagnostics.Guard(operation, TypeScriptOptionIds.Transport.Axios, new BlockNode(statements));
    }

    /// <summary>
    /// Создаёт statement для пустой строки (форматирование)
    /// </summary>
    private static BlankLineStatementNode CreateBlankLineStatement()
    {
        return new BlankLineStatementNode();
    }

    /// <summary>
    /// Создаёт выражение Schema.parse(input)
    /// </summary>
    /// <summary>
    /// Валидирует <paramref name="input"/> импортируемой именованной схемой <paramref name="schemaName"/>
    /// согласно выбранной библиотеке валидации (делегирует в стратегию).
    /// </summary>
    private ExpressionNode CreateParseCall(string schemaName, ExpressionNode input) =>
        _validation.ValidateNamed(schemaName, input);

    /// <summary>
    /// Narrows the JSON reader's unknown value only after selecting an exact status in a client
    /// that explicitly omits runtime validation. References its result declaration so that model
    /// imports and alternative media types cannot drift between the endpoint and the result.
    /// </summary>
    /// <param name="operation">Operation that owns the results module.</param>
    /// <param name="response">Selected numeric response variant.</param>
    /// <param name="body">Decoded value at the unchecked contract boundary.</param>
    /// <returns>A type-only reference to the selected variant's body.</returns>
    private CastExpressionNode DeclaredResultBody(IrOperation operation, IrResponse response, ExpressionNode body)
    {
        var module = $"./{_namingConverter.ToCamelCase(operation.OriginalMethodName)}.results";
        var variant = TypeScriptResultsAstBuilder.ResultVariantName(_namingConverter, operation.MethodName, response.StatusCode);
        var declaration = new ImportTypeNode(module, new IdentifierNode(variant));
        var member = new SimpleTypeNode(new IdentifierNode("string"), literalValue: "body");
        var type = new IndexedAccessTypeNode(declaration, member);
        return new CastExpressionNode(type, body, useAsOperator: true);
    }

    /// <summary>Builds a per-status body, preserving bodyless variants and applying named validation schemas.</summary>
    /// <param name="operation">The operation whose response is validated.</param>
    /// <param name="response">The documented response variant.</param>
    /// <param name="dataRef">The decoded response data expression.</param>
    /// <returns>Undefined for a bodyless response, otherwise its raw or validated value.</returns>
    private ExpressionNode BuildStatusResultBody(IrOperation operation, IrResponse response, ExpressionNode dataRef)
    {
        if (response.Type == null)
            return new IdentifierExpressionNode(new IdentifierNode("undefined"));
        var type = response.Type;
        if (!_validation.IsEnabled || !ValidationTypes.IsValidatable(type))
            return dataRef;

        var schema = ClientResponseSchemas.SchemaName(_namingConverter, operation, response);
        return TypeScriptClientValidation.Response(_validation, operation, schema, dataRef, Id("responseStatus"));
    }

    /// <summary>
    /// Типы, которые КЛИЕНТ строит inline (тело запроса). Ответы используют именованные/вынесенные схемы.
    /// </summary>
    private static List<IrType> ClientInlineConstructedTypes(IrOperation operation)
    {
        var types = new List<IrType>();
        if (operation.RequestBody != null && ValidationTypes.IsValidatable(operation.RequestBody.Type))
            types.Add(operation.RequestBody.Type);
        return types;
    }

    /// <summary>Determines whether the endpoint validates a response body.</summary>
    /// <param name="operation">The endpoint whose response schemas are used.</param>
    /// <returns>True when a primary or media-specific body needs validation.</returns>
    private static bool ClientHasResponseValidation(IrOperation operation)
        => ClientResponseSchemas.ValidatedResponses(operation, includeAlternatives: true).Any();

    /// <summary>Finds model schemas needed directly by the generated endpoint.</summary>
    /// <param name="operation">The endpoint supplying request and response types.</param>
    /// <returns>The model schema names required by the endpoint.</returns>
    private static HashSet<string> ClientModelSchemaNames(IrOperation operation)
        => ClientResponseSchemas.ModelSchemaNames(operation, includeAlternatives: true);

    /// <summary>Finds response validator constants imported by the generated endpoint.</summary>
    /// <param name="operation">The operation supplying the response definitions.</param>
    /// <returns>The schema constants required for status and media selection.</returns>
    private List<string> ClientResultSchemaNames(IrOperation operation)
        => ClientResponseSchemas.ConstructedResultSchemaNames(_namingConverter, operation, includeAlternatives: true);

    private TypeNode ExtractReturnType(IReadOnlyList<IrResponse> responses)
    {
        // Ищем первый успешный ответ (200-299)
        var successResponse = responses.FirstOrDefault(r =>
        {
            if (int.TryParse(r.StatusCode, out var code))
                return code >= 200 && code < 300;
            return false;
        });
        
        if (successResponse?.Type != null)
        {
            return BuildType(successResponse.Type);
        }
        
        // Если нет успешного ответа, возвращаем void
        return new SimpleTypeNode(
            name: new IdentifierNode("void"),
            isPrimitive: true,
            isNullable: false,
            isOptional: false);
    }
    
    private IReadOnlyList<string> ExtractDependencies(IrClient client, bool excludeResponseModels = false)
    {
        var dependencies = new HashSet<string>();
        
        foreach (var operation in client.Operations)
        {
            // Зависимости из параметров
            foreach (var param in operation.PathParameters.Concat(operation.QueryParameters).Concat(operation.HeaderParameters))
            {
                ExtractDependenciesFromType(param.Type, dependencies);
            }
            
            // Зависимости из request body
            if (operation.RequestBody != null)
            {
                ExtractDependenciesFromType(operation.RequestBody.Type, dependencies);
            }
            
            // Зависимости из responses (пропускаем при excludeResponseModels — используется Result type)
            if (!excludeResponseModels)
            {
                foreach (var response in operation.Responses)
                {
                    if (response.Type != null)
                    {
                        ExtractDependenciesFromType(response.Type, dependencies);
                    }
                }
            }
        }
        
        return dependencies.ToList();
    }
}
