using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Http;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Core.Utilities;
using ValIO.Generators.CSharp.Ast.Nodes;
using ValIO.Generators.CSharp.Models;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Ast.Builders;

/// <summary>
/// Builds C# declarations using one required, immutable document context.
/// </summary>
public partial class CSharpAstBuilder : AstBuilderBase, ICSharpAstBuilder
{
    /// <summary>Converts external names to valid C# identifiers.</summary>
    private readonly INamingConverter _namingConverter;
    /// <summary>Controls C# declarations and optional generated features.</summary>
    private readonly CSharpGenerationOptions _options;
    /// <summary>Provides the single IR-to-C# type mapping used throughout generation.</summary>
    private readonly CSharpIrTypeMapper _typeMapper;
    /// <summary>Identifies the namespace used to qualify enum defaults that can shadow property names.</summary>
    private string? _modelNamespace;

    /// <summary>Gets whether model properties use PascalCase and carry explicit JSON names.</summary>
    /// <value>True when the C# profile opts into PascalCase property naming.</value>
    internal bool UsePascalCaseProperties { get; init; }

    /// <summary>Initializes a builder with validated language options and shared naming rules.</summary>
    /// <param name="namingConverter">The C# identifier converter.</param>
    /// <param name="documentContext">The immutable indexes shared by this document's generation steps.</param>
    /// <param name="options">The canonical generator options, or default settings.</param>
    /// <exception cref="ArgumentNullException">The naming converter or document context is null.</exception>
    /// <exception cref="ArgumentException">A requested generation mode is not implemented.</exception>
    public CSharpAstBuilder(INamingConverter namingConverter, IrDocumentContext documentContext, CSharpGenerationOptions? options = null)
        : base(documentContext)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _options = options ?? new CSharpGenerationOptions();
        _typeMapper = new CSharpIrTypeMapper(_options.UseDateTimeOffset, _options.ExternalTypes);
        var errors = _options.ValidateSupportedFeatures();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(options));
    }
    
    public NamespaceDeclarationNode BuildNamespace(string name, IReadOnlyList<DeclarationNode> declarations)
    {
        var nameIdentifier = new IdentifierNode(name);
        return new NamespaceDeclarationNode(
            name: nameIdentifier,
            declarations: declarations.ToImmutableList());
    }
    
    // Приватные вспомогательные методы
    
    private IReadOnlyList<UsingDirectiveNode> BuildUsingDirectives(IReadOnlyList<string> dependencies)
    {
        return dependencies
            .Select(dep => new UsingDirectiveNode(new IdentifierNode(dep)))
            .ToImmutableList();
    }
    
    private SimpleTypeNode BuildSimpleType(string typeName)
    {
        return new SimpleTypeNode(new IdentifierNode(typeName), isPrimitive: false);
    }

    /// <summary>Places declarations in a named namespace or directly in the global compilation unit.</summary>
    /// <param name="usings">The imports required by the declarations.</param>
    /// <param name="declarations">The declarations emitted by this file.</param>
    /// <param name="namespace">The namespace name, or null/empty to use the global namespace.</param>
    /// <returns>A unit that never represents the global namespace as an empty identifier.</returns>
    private CompilationUnitNode CreateCompilationUnit(
        IReadOnlyList<UsingDirectiveNode> usings, IReadOnlyList<DeclarationNode> declarations, string? @namespace) =>
        string.IsNullOrEmpty(@namespace)
            ? new CompilationUnitNode(usings: usings, declarations: declarations.ToImmutableList())
            : new CompilationUnitNode(usings: usings,
                namespaces: new[] { BuildNamespace(@namespace, declarations) }.ToImmutableList());
    
    // IR → AST методы
    
    /// <summary>Builds C# syntax using the canonical language type mapper.</summary>
    /// <param name="irType">The normalized IR type.</param>
    /// <returns>The mapped C# type node.</returns>
    public TypeNode BuildType(IrType irType) => _typeMapper.MapType(irType);

    /// <summary>Identifies declarations requiring the mixed primitive JSON converter.</summary>
    /// <value>True when at least one emitted type uses the converter.</value>
    internal bool UsesJsonPrimitive => _typeMapper.UsesJsonPrimitive;
    
    /// <summary>Builds a model compilation unit with qualified defaults and required imports.</summary>
    /// <param name="model">The normalized model.</param>
    /// <param name="namespace">The generated namespace, or the global namespace.</param>
    /// <returns>The complete model compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnit(IrModel model, string? @namespace = null)
    {
        _modelNamespace = @namespace;
        var usings = BuildUsingDirectives(ExtractDependencies(model));
        var classNode = BuildClass(model);
        return CreateCompilationUnit(usings, [classNode], @namespace);
    }
    
    /// <summary>Builds a class using the shared inheritance or flattening plan.</summary>
    /// <param name="model">The model whose effective properties are generated.</param>
    /// <returns>A complete class declaration with coherent equality members.</returns>
    public ClassDeclarationNode BuildClass(IrModel model)
    {
        if (model.Composition is { } composition &&
            (composition.Kind != IrCompositionKind.AllOf || composition.Types.Any(type => type is not IrModelReference)))
            throw new NotSupportedException($"C# model '{model.Name}' requires a composed value representation; only allOf model references are supported.");
        var name = new IdentifierNode(model.Name);
        var comment = !string.IsNullOrEmpty(model.Description)
            ? new CommentNode(model.Description, CommentKind.Xml)
            : null;
        
        var inheritance = IrInheritancePlan.Resolve(model, ModelsByName);
        var effectiveProperties = inheritance.EffectiveProperties;
        if (UsePascalCaseProperties)
        {
            ValidatePascalCasePropertyNames(model);
            effectiveProperties = effectiveProperties
                .Select(property => new IrProperty(property) { Name = GetPascalCasePropertyName(property) })
                .ToArray();
        }

        var effectiveModel = new IrModel(model) { Properties = effectiveProperties };
        var properties = effectiveProperties
            .Select(property => BuildProperty(property, effectiveModel))
            .ToList<DeclarationNode>();
        var baseTypes = new List<TypeNode>();
        if (inheritance.BaseModelName is { } baseModelName)
        {
            baseTypes.Add(BuildSimpleType(_options.ExternalTypes.GetValueOrDefault(baseModelName) ?? baseModelName));
        }

        var hasDerivedModels = ModelsByName.Values.Any(candidate =>
            candidate.Name != model.Name &&
            IrInheritancePlan.Resolve(candidate, ModelsByName).BaseModelName == model.Name);
        var shouldBeSealed = _options.UseSealed && !hasDerivedModels;
        
        // Добавляем вложенные классы с константами валидации, если включено
        if (_options.GenerateValidationConstants)
        {
            var constantsClasses = BuildValidationConstantsClasses(effectiveModel);
            properties.AddRange(constantsClasses.Cast<DeclarationNode>());
        }
        
        // Добавляем интерфейс IEquatable<TModel> и методы Equals/GetHashCode, если включено
        if (_options.GenerateEqualityMembers)
        {
            // Добавляем интерфейс IEquatable<TModel>
            var modelType = new SimpleTypeNode(new IdentifierNode(model.Name), isPrimitive: false);
            var equatableInterface = new GenericTypeNode(
                name: new IdentifierNode("IEquatable"),
                typeArguments: new[] { modelType }.ToImmutableList(),
                isNullable: false);
            baseTypes.Add(equatableInterface);
            
            var equalityMethods = BuildEqualityMembers(effectiveModel, baseTypes);
            properties.AddRange(equalityMethods.Cast<DeclarationNode>());
        }
        
        return new ClassDeclarationNode(
            name: name,
            accessModifier: AccessModifier.Public,
            isSealed: shouldBeSealed,
            isStatic: false,
            isPartial: false,
            baseTypes: baseTypes.ToImmutableList(),
            members: properties.ToImmutableList(),
            documentation: comment);
    }
    
    /// <summary>Converts an OpenAPI property to a valid PascalCase C# identifier.</summary>
    /// <param name="property">The property carrying its exact wire name.</param>
    /// <returns>The language identifier used for the property.</returns>
    private string GetPascalCasePropertyName(IrProperty property)
    {
        var identifier = _namingConverter.SanitizeIdentifier(_namingConverter.ToPascalCase(property.OriginalName));
        return identifier switch
        {
            "Equals" or "GetHashCode" or "GetType" or "ToString" or "ReferenceEquals" or "MemberwiseClone" or "Finalize"
                => identifier + "Value",
            _ => identifier
        };
    }

    /// <summary>Validates names across all properties visible on the generated model.</summary>
    /// <param name="model">The model whose inherited and own properties must be distinguishable.</param>
    /// <exception cref="InvalidOperationException">A property conflicts with the class or another member name.</exception>
    private void ValidatePascalCasePropertyNames(IrModel model)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in IrInheritancePlan.FlattenProperties(model, ModelsByName))
        {
            var identifier = GetPascalCasePropertyName(property);
            if (identifier == model.Name)
                throw new InvalidOperationException(
                    $"C# PascalCase property '{property.OriginalName}' conflicts with model '{model.Name}'.");
            if (!names.TryAdd(identifier, property.OriginalName))
                throw new InvalidOperationException(
                    $"C# PascalCase properties '{names[identifier]}' and '{property.OriginalName}' in model '{model.Name}' both map to '{identifier}'.");
        }
    }

    /// <summary>Determines whether the property needs explicit protection from serializer naming policies.</summary>
    /// <param name="property">The generated property to annotate.</param>
    /// <returns>True when the source and wire names differ or the C# profile pins all JSON names.</returns>
    private bool RequiresJsonPropertyName(IrProperty property) =>
        UsePascalCaseProperties || property.Name != property.OriginalName;

    /// <summary>Identifies numeric model properties whose schema declares an alternate quoted wire value.</summary>
    /// <param name="property">The emitted model property.</param>
    /// <returns>True when the property should deserialize numeric strings using its numeric type.</returns>
    private static bool AcceptsNumericString(IrProperty property) =>
        UnwrapNullableOrOptional(property.Type) is IrPrimitiveType { AcceptsNumericString: true };

    /// <summary>Builds a typed property with wire metadata, validation, and safe initialization.</summary>
    /// <param name="property">The normalized schema property.</param>
    /// <param name="model">The containing model used for validation metadata.</param>
    /// <returns>The generated C# property declaration.</returns>
    public PropertyDeclarationNode BuildProperty(IrProperty property, IrModel? model = null)
    {
        var name = new IdentifierNode(property.Name);
        var type = BuildType(property.Type);

        // Необязательное свойство-enum должно быть nullable: enum — value-type, а сервер (по контракту
        // «свойство не в required») вправе прислать null. OpenAPI 3.0 не умеет ставить nullable рядом с
        // $ref, поэтому для примитивов признак приходит из схемы, а для enum-$ref теряется — компенсируем
        // здесь. Reference-типы ($ref на модель) не трогаем: им null присваивается штатно.
        var optionalEnum = !property.IsRequired && type is not NullableTypeNode && IsEnumReference(property.Type);
        if (optionalEnum)
        {
            type = new NullableTypeNode(type);
        }
        var comment = !string.IsNullOrEmpty(property.Description)
            ? new CommentNode(property.Description, CommentKind.Xml)
            : null;
        
        var detailed = _options.DetailedValidation && EmitClientValidationRules;
        var omitAbsentDefault = detailed && !property.IsRequired && PropertyConstraints(property)?.HasDefault == true &&
            UnwrapNullableOrOptional(property.Type) is not IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null } &&
            property.Type is not IrNullableType and not IrOptionalType { InnerType: IrNullableType };
        var mixed = CSharpIrTypeMapper.IsJsonPrimitive(UnwrapNullableOrOptional(property.Type));
        if (omitAbsentDefault && !mixed && type is not NullableTypeNode)
            type = new NullableTypeNode(type);
        ExpressionNode? defaultValue = detailed ? null : BuildPropertyDefault(property);
        
        // Собираем атрибуты
        var attributes = new List<AttributeNode>();
        if (detailed)
        {
            // Match the nullable enum projection used for optional OpenAPI 3.0 references.
            var validationType = optionalEnum ? new IrNullableType { InnerType = property.Type } : property.Type;
            foreach (var arguments in ValidationRuleArguments(validationType, property.IsRequired, property.Constraints,
                wireName: property.OriginalName))
                attributes.Add(new AttributeNode(new IdentifierNode("ApiValidationRule"), arguments));
        }
        if (mixed && property.IsRequired && !_options.UseRequired)
            attributes.Add(new AttributeNode(new IdentifierNode("JsonRequired")));
        if (omitAbsentDefault || mixed && !property.IsRequired)
            attributes.Add(new AttributeNode(new IdentifierNode("JsonIgnore"),
                [new BinaryExpressionNode(new IdentifierExpressionNode(new IdentifierNode("Condition")), BinaryOperator.Assign,
                    new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("JsonIgnoreCondition")),
                        new IdentifierNode(mixed ? "WhenWritingDefault" : "WhenWritingNull")), isNamedArgument: true)]));
        
        if (RequiresJsonPropertyName(property))
        {
            var jsonPropertyNameAttr = new AttributeNode(
                name: new IdentifierNode("JsonPropertyName"),
                arguments: new[] { new LiteralExpressionNode(property.OriginalName, LiteralKind.String) }.ToImmutableList());
            attributes.Add(jsonPropertyNameAttr);
        }

        if (AcceptsNumericString(property))
        {
            attributes.Add(new AttributeNode(new IdentifierNode("JsonNumberHandling"),
                [new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("JsonNumberHandling")),
                    new IdentifierNode("AllowReadingFromString"))]));
        }
        
        // Добавляем атрибуты валидации, если включено
        if (_options.GenerateValidationAttributes && model != null)
        {
            if (property.IsRequired && type is not NullableTypeNode)
            {
                var required = UnwrapNullableOrOptional(property.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String }
                    ? new AttributeNode(new IdentifierNode("Required"),
                        [new BinaryExpressionNode(new IdentifierExpressionNode(new IdentifierNode("AllowEmptyStrings")),
                            BinaryOperator.Assign, new LiteralExpressionNode(true, LiteralKind.Boolean), isNamedArgument: true)])
                    : new AttributeNode(new IdentifierNode("Required"));
                attributes.Add(required);
            }
            AddValidationAttributes(property, model, attributes);
        }
        
        // Определяем тип аксессора на основе опций
        var accessor = _options.PropertyAccessor == PropertyAccessorType.Init
            ? PropertyAccessorKind.GetInit
            : PropertyAccessorKind.GetSet;
        
        // Определяем, нужно ли добавлять required keyword
        var isRequiredKeyword = _options.UseRequired && property.IsRequired;

        // Non-nullable ссылочные свойства без required и без явного default вызывают CS8618 в
        // проектах с <Nullable>enable</Nullable> ("must contain a non-null value when exiting
        // constructor"). Раз required не используется по умолчанию (UseRequired = false), глушим
        // предупреждение стандартной идиомой `= default!;`.
        if (defaultValue == null && !isRequiredKeyword && RequiresNonNullableReferenceInitializer(type))
        {
            defaultValue = new DefaultExpressionNode(suppressNullableWarning: true);
        }

        return new PropertyDeclarationNode(
            name: name,
            type: type,
            isRequired: isRequiredKeyword,
            accessor: accessor,
            defaultValue: defaultValue,
            documentation: comment,
            attributes: attributes.Count > 0 ? attributes.ToImmutableList() : null);
    }
    
    /// <summary>Finds constraints supplied by the containing declaration or by the value schema.</summary>
    /// <param name="property">A property that may carry a nullable or optional wrapper.</param>
    /// <returns>The closest available declaration, including explicit zero and false values.</returns>
    private static IrPropertyConstraints? PropertyConstraints(IrProperty property) =>
        property.Constraints ?? property.Type.Constraints ?? UnwrapNullableOrOptional(property.Type).Constraints;

    /// <summary>Finds properties that require the Unicode-aware model validation attribute.</summary>
    /// <param name="property">A generated string property, possibly optional or nullable.</param>
    /// <returns>True when the schema declares any string validation keyword.</returns>
    internal static bool HasStringValidation(IrProperty property) =>
        UnwrapNullableOrOptional(property.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String } &&
        PropertyConstraints(property) is { MinLength: not null } or { MaxLength: not null } or { Pattern: not null };

    /// <summary>Builds annotations with the same string semantics and numeric limits as detailed validation.</summary>
    /// <param name="property">The schema property to validate.</param>
    /// <param name="model">The containing model used to disambiguate constants.</param>
    /// <param name="attributes">The destination attribute collection.</param>
    private void AddValidationAttributes(IrProperty property, IrModel model, List<AttributeNode> attributes)
    {
        if (PropertyConstraints(property) is not { } constraints)
            return;
        if (HasStringValidation(property))
        {
            var owner = new IdentifierExpressionNode(new IdentifierNode(ConstantsName(model, property)));
            var arguments = new List<ExpressionNode>();
            foreach (var (name, value) in new[] { ("MinLength", constraints.MinLength), ("MaxLength", constraints.MaxLength) })
                arguments.Add(_options.GenerateValidationConstants && value.HasValue
                    ? new MemberAccessExpressionNode(owner, new IdentifierNode(name))
                    : new LiteralExpressionNode(value ?? -1, LiteralKind.Number));
            arguments.Add(_options.GenerateValidationConstants && constraints.Pattern is not null
                ? new MemberAccessExpressionNode(owner, new IdentifierNode("Pattern"))
                : ValidationString(constraints.Pattern));
            attributes.Add(new AttributeNode(new IdentifierNode("OpenApiString"), arguments));
        }
        if (constraints.Min.HasValue || constraints.Max.HasValue ||
            constraints.ExclusiveMin.HasValue || constraints.ExclusiveMax.HasValue)
            attributes.Add(BuildNumericRangeAttribute(property));
    }
    
    /// <summary>Collects each effective and inherited wire property once for equality and hashing.</summary>
    /// <param name="model">The model whose full state is compared.</param>
    /// <param name="baseTypes">The emitted bases; language interfaces do not contribute properties.</param>
    /// <returns>The stable, deduplicated property list including the generated base class.</returns>
    private IReadOnlyList<IrProperty> GetAllPropertiesIncludingInherited(IrModel model, IReadOnlyList<TypeNode> baseTypes)
    {
        var properties = new Dictionary<string, IrProperty>(StringComparer.Ordinal);
        foreach (var baseType in baseTypes.OfType<SimpleTypeNode>())
        {
            if (!ModelsByName.TryGetValue(baseType.Name.Name, out var baseModel))
                continue;

            var plan = IrInheritancePlan.Resolve(baseModel, ModelsByName);
            var inheritedBases = plan.BaseModelName is { } name
                ? new TypeNode[] { BuildSimpleType(name) }
                : Array.Empty<TypeNode>();
            foreach (var property in GetAllPropertiesIncludingInherited(
                new IrModel(baseModel) { Properties = plan.EffectiveProperties }, inheritedBases))
            {
                properties[property.OriginalName] = UsePascalCaseProperties
                    ? new IrProperty(property) { Name = GetPascalCasePropertyName(property) }
                    : property;
            }
        }

        foreach (var property in model.Properties)
            properties[property.OriginalName] = property;

        return properties.Values.ToList();
    }

    /// <summary>
    /// Строит методы Equals и GetHashCode для класса модели
    /// </summary>
    private IReadOnlyList<MethodDeclarationNode> BuildEqualityMembers(IrModel model, IReadOnlyList<TypeNode> baseTypes)
    {
        var methods = new List<MethodDeclarationNode>();
        
        // Метод Equals(TModel? other) - реализация IEquatable<T>
        var modelType = new SimpleTypeNode(new IdentifierNode(model.Name), isPrimitive: false);
        var nullableModelType = new NullableTypeNode(modelType);
        
        var equalsTParam = new ParameterDeclarationNode(
            name: new IdentifierNode("other"),
            type: nullableModelType,
            isRequired: false);
        
        var allProperties = GetAllPropertiesIncludingInherited(model, baseTypes);
        var equalsTBody = BuildEqualsTMethodBody(model, allProperties);
        var equalsTMethod = new MethodDeclarationNode(
            name: new IdentifierNode("Equals"),
            returnType: new SimpleTypeNode(new IdentifierNode("bool"), isPrimitive: true),
            parameters: new[] { equalsTParam }.ToImmutableList(),
            body: equalsTBody,
            accessModifier: AccessModifier.Public,
            isAsync: false,
            documentation: new CommentNode("Определяет, равен ли указанный объект текущему объекту.", CommentKind.Xml));
        methods.Add(equalsTMethod);
        
        // Метод Equals(object? obj) - переопределение из System.Object
        var equalsObjParam = new ParameterDeclarationNode(
            name: new IdentifierNode("obj"),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("object"), isPrimitive: true)),
            isRequired: false);
        
        var equalsObjBody = BuildEqualsObjectMethodBody(model);
        var equalsObjMethod = new MethodDeclarationNode(
            name: new IdentifierNode("Equals"),
            returnType: new SimpleTypeNode(new IdentifierNode("bool"), isPrimitive: true),
            parameters: new[] { equalsObjParam }.ToImmutableList(),
            body: equalsObjBody,
            accessModifier: AccessModifier.Public,
            isAsync: false,
            documentation: new CommentNode("Определяет, равен ли указанный объект текущему объекту.", CommentKind.Xml),
            isOverride: true);
        methods.Add(equalsObjMethod);
        
        // Метод GetHashCode()
        var getHashCodeBody = BuildGetHashCodeMethodBody(model, allProperties);
        var getHashCodeMethod = new MethodDeclarationNode(
            name: new IdentifierNode("GetHashCode"),
            returnType: new SimpleTypeNode(new IdentifierNode("int"), isPrimitive: true),
            parameters: ImmutableList<ParameterDeclarationNode>.Empty,
            body: getHashCodeBody,
            accessModifier: AccessModifier.Public,
            isAsync: false,
            documentation: new CommentNode("Служит хэш-функцией по умолчанию.", CommentKind.Xml),
            isOverride: true);
        methods.Add(getHashCodeMethod);
        
        return methods;
    }
    
    /// <summary>Delegates object equality through a safe nullable model cast.</summary>
    /// <param name="model">The model declaring the equality member.</param>
    /// <returns>The object equality method body.</returns>
    private BlockNode BuildEqualsObjectMethodBody(IrModel model)
    {
        var statements = new List<StatementNode>();
        
        var objParam = new IdentifierExpressionNode(new IdentifierNode("obj"));
        var modelType = new SimpleTypeNode(new IdentifierNode(model.Name), isPrimitive: false);
        var asExpression = new CastExpressionNode(
            targetType: modelType,
            expression: objParam,
            useAsOperator: true);
        
        var equalsCall = new CallExpressionNode(
            target: new IdentifierExpressionNode(new IdentifierNode("Equals")),
            arguments: new[] { asExpression }.ToImmutableList());
        
        statements.Add(new ReturnStatementNode(equalsCall));
        
        return new BlockNode(statements.ToImmutableList());
    }
    
    /// <summary>Builds null-safe property comparison for a typed model value.</summary>
    /// <param name="model">The model being compared.</param>
    /// <param name="allProperties">The effective properties, including inherited properties once.</param>
    /// <returns>The typed equality method body.</returns>
    private BlockNode BuildEqualsTMethodBody(IrModel model, IReadOnlyList<IrProperty> allProperties)
    {
        var statements = new List<StatementNode>();
        
        // if (other == null) return false;
        var otherParam = new IdentifierExpressionNode(new IdentifierNode("other"));
        var nullCheck = new BinaryExpressionNode(
            left: otherParam,
            @operator: BinaryOperator.Equal,
            right: new LiteralExpressionNode("null", LiteralKind.Null));
        var ifNullReturn = new IfStatementNode(
            condition: nullCheck,
            thenBlock: new BlockNode(new[] { new ReturnStatementNode(new LiteralExpressionNode("false", LiteralKind.Boolean)) }.ToImmutableList()),
            elseBlock: null);
        statements.Add(ifNullReturn);
        
        // if (ReferenceEquals(this, other)) return true;
        var thisExpr = new IdentifierExpressionNode(new IdentifierNode("this"));
        var objectType = new IdentifierExpressionNode(new IdentifierNode("object"));
        var referenceEqualsMethod = new MemberAccessExpressionNode(
            @object: objectType,
            member: new IdentifierNode("ReferenceEquals"));
        var referenceEqualsCall = new CallExpressionNode(
            target: referenceEqualsMethod,
            arguments: new[] { thisExpr, otherParam }.ToImmutableList());
        var ifReferenceEqualsReturn = new IfStatementNode(
            condition: referenceEqualsCall,
            thenBlock: new BlockNode(new[] { new ReturnStatementNode(new LiteralExpressionNode("true", LiteralKind.Boolean)) }.ToImmutableList()),
            elseBlock: null);
        statements.Add(ifReferenceEqualsReturn);
        
        // Параметр "other" уже имеет тип TModel?, так что не нужно приводить тип
        
        // Сравниваем все свойства (включая наследуемые) через Equals
        var equalityChecks = new List<ExpressionNode>();
        foreach (var property in allProperties)
        {
            var thisProperty = new MemberAccessExpressionNode(
                @object: thisExpr,
                member: new IdentifierNode(property.Name));
            var otherProperty = new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("other")),
                member: new IdentifierNode(property.Name));
            
            // Static object equality accepts null reference properties without dereferencing them.
            var equalsMethod = new MemberAccessExpressionNode(
                @object: objectType,
                member: new IdentifierNode("Equals"));
            ExpressionNode propertyEquals = new CallExpressionNode(
                target: equalsMethod,
                arguments: new[] { thisProperty, otherProperty }.ToImmutableList());
            
            equalityChecks.Add(propertyEquals);
        }
        
        // Объединяем все проверки через &&
        if (equalityChecks.Count > 0)
        {
            ExpressionNode combinedCheck = equalityChecks[0];
            for (int i = 1; i < equalityChecks.Count; i++)
            {
                combinedCheck = new BinaryExpressionNode(
                    left: combinedCheck,
                    @operator: BinaryOperator.LogicalAnd,
                    right: equalityChecks[i]);
            }
            
            statements.Add(new ReturnStatementNode(combinedCheck));
        }
        else
        {
            statements.Add(new ReturnStatementNode(new LiteralExpressionNode("true", LiteralKind.Boolean)));
        }
        
        return new BlockNode(statements.ToImmutableList());
    }
    
    /// <summary>
    /// Строит тело метода GetHashCode
    /// </summary>
    private BlockNode BuildGetHashCodeMethodBody(IrModel model, IReadOnlyList<IrProperty> allProperties)
    {
        var statements = new List<StatementNode>();
        
        if (allProperties.Count == 0)
        {
            // return 0;
            statements.Add(new ReturnStatementNode(new LiteralExpressionNode("0", LiteralKind.Number)));
            return new BlockNode(statements.ToImmutableList());
        }
        
        // Создаем переменную HashCode hashCode = new();
        var hashCodeType = new SimpleTypeNode(new IdentifierNode("HashCode"), isPrimitive: false);
        var hashCodeVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode("hashCode"),
            type: hashCodeType,
            initializer: new CallExpressionNode(
                target: new IdentifierExpressionNode(new IdentifierNode("HashCode")),
                arguments: ImmutableList<ExpressionNode>.Empty,
                isNewExpression: true));
        statements.Add(hashCodeVar);
        
        // Добавляем все свойства (включая наследуемые) через hashCode.Add()
        var hashCodeIdentifier = new IdentifierExpressionNode(new IdentifierNode("hashCode"));
        var addMethod = new MemberAccessExpressionNode(
            @object: hashCodeIdentifier,
            member: new IdentifierNode("Add"));
        
        foreach (var property in allProperties)
        {
            var thisProperty = new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("this")),
                member: new IdentifierNode(property.Name));
            
            var addCall = new CallExpressionNode(
                target: addMethod,
                arguments: new[] { thisProperty }.ToImmutableList());
            
            statements.Add(new ExpressionStatementNode(addCall));
        }
        
        // return hashCode.ToHashCode();
        var toHashCodeMethod = new MemberAccessExpressionNode(
            @object: hashCodeIdentifier,
            member: new IdentifierNode("ToHashCode"));
        var toHashCodeCall = new CallExpressionNode(
            target: toHashCodeMethod,
            arguments: ImmutableList<ExpressionNode>.Empty);
        
        statements.Add(new ReturnStatementNode(toHashCodeCall));
        
        return new BlockNode(statements.ToImmutableList());
    }
    
    /// <summary>Allocates nested constants classes around model, member and normalized name collisions.</summary>
    /// <param name="model">The model with its emitted property names.</param>
    /// <param name="property">The property whose constants are referenced.</param>
    /// <returns>A unique name that can be used both in the annotation and the declaration.</returns>
    private string ConstantsName(IrModel model, IrProperty property)
    {
        var used = model.Properties.Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        used.Add(model.Name);
        foreach (var member in model.Properties)
        {
            var name = _namingConverter.ToPascalCase(member.OriginalName) + "Constants";
            while (!used.Add(name))
                name += "_";
            if (member.OriginalName == property.OriginalName)
                return name;
        }
        return _namingConverter.ToPascalCase(property.OriginalName) + "Constants";
    }

    /// <summary>Exports exact validation metadata in nested classes for each property.</summary>
    /// <param name="model">The containing model with resolved member names.</param>
    /// <returns>The classes that have at least one declared constant.</returns>
    private IReadOnlyList<ClassDeclarationNode> BuildValidationConstantsClasses(IrModel model)
    {
        var classes = new List<ClassDeclarationNode>();
        foreach (var property in model.Properties)
        {
            var constants = BuildConstantsClassMembers(property);
            if (constants.Count == 0)
                continue;
            classes.Add(new ClassDeclarationNode(new IdentifierNode(ConstantsName(model, property)),
                isStatic: true, members: constants,
                documentation: new CommentNode($"Declared wire constraints for {property.Name}.", CommentKind.Xml)));
        }
        return classes;
    }
    
    /// <summary>Preserves exact integer bounds and exclusive numeric constraints in data annotations.</summary>
    /// <param name="property">The numeric property and its decimal schema bounds.</param>
    /// <returns>A typed, invariant-culture range attribute.</returns>
    /// <exception cref="NotSupportedException">Numeric bounds are attached to a nonnumeric property.</exception>
    /// <exception cref="InvalidOperationException">The bounds cannot match any value of the generated type.</exception>
    private AttributeNode BuildNumericRangeAttribute(IrProperty property)
    {
        var constraints = PropertyConstraints(property)!;
        var minimum = constraints.Min;
        var maximum = constraints.Max;
        var minimumExclusive = constraints.ExclusiveMin is { } exclusiveMin &&
            (!minimum.HasValue || exclusiveMin >= minimum.Value);
        var maximumExclusive = constraints.ExclusiveMax is { } exclusiveMax &&
            (!maximum.HasValue || exclusiveMax <= maximum.Value);
        if (minimumExclusive) minimum = constraints.ExclusiveMin;
        if (maximumExclusive) maximum = constraints.ExclusiveMax;
        var primitive = UnwrapNullableOrOptional(property.Type) as IrPrimitiveType;
        var kind = primitive?.PrimitiveKind ?? IrPrimitiveKind.Any;
        string minimumText;
        string maximumText;
        if (kind is IrPrimitiveKind.Integer or IrPrimitiveKind.Long)
        {
            var (_, typeMinimum, typeMaximum, _) = CSharpIrTypeMapper.IntegerType(kind, primitive?.Format);
            if (minimum > typeMaximum || maximum < typeMinimum)
                throw new InvalidOperationException($"Numeric bounds for '{property.Name}' exclude every value of its C# type.");
            var lower = minimum.HasValue && minimum.Value >= typeMinimum
                ? decimal.Ceiling(minimum.Value) + (minimumExclusive && decimal.Truncate(minimum.Value) == minimum.Value ? 1 : 0)
                : typeMinimum;
            var upper = maximum.HasValue && maximum.Value <= typeMaximum
                ? decimal.Floor(maximum.Value) - (maximumExclusive && decimal.Truncate(maximum.Value) == maximum.Value ? 1 : 0)
                : typeMaximum;
            if (lower > upper)
                throw new InvalidOperationException($"Numeric bounds for '{property.Name}' have no permitted integer value.");
            minimumText = lower.ToString("0", CultureInfo.InvariantCulture);
            maximumText = upper.ToString("0", CultureInfo.InvariantCulture);
            minimumExclusive = false;
            maximumExclusive = false;
        }
        else if (kind == IrPrimitiveKind.Number)
        {
            if (primitive?.Format == "decimal")
            {
                var lower = minimum ?? decimal.MinValue;
                var upper = maximum ?? decimal.MaxValue;
                if (lower > upper || lower == upper && (minimumExclusive || maximumExclusive))
                    throw new InvalidOperationException($"Numeric bounds for '{property.Name}' have no permitted value.");
                minimumText = lower.ToString(CultureInfo.InvariantCulture);
                maximumText = upper.ToString(CultureInfo.InvariantCulture);
            }
            else if (primitive?.Format == "float")
                (minimumText, maximumText) = FloatingRange<float>(property.Name, minimum, maximum, ref minimumExclusive, ref maximumExclusive);
            else
                (minimumText, maximumText) = FloatingRange<double>(property.Name, minimum, maximum, ref minimumExclusive, ref maximumExclusive);
        }
        else
        {
            throw new NotSupportedException($"Numeric bounds on '{property.Name}' require an integer, long, or number schema.");
        }
        var arguments = new List<ExpressionNode>
        {
            new TypeOfExpressionNode(BuildType(UnwrapNullableOrOptional(property.Type))),
            new LiteralExpressionNode(minimumText, LiteralKind.String),
            new LiteralExpressionNode(maximumText, LiteralKind.String)
        };
        foreach (var (name, value) in new[]
        {
            ("ParseLimitsInInvariantCulture", true), ("ConvertValueInInvariantCulture", true),
            ("MinimumIsExclusive", minimumExclusive), ("MaximumIsExclusive", maximumExclusive)
        })
        {
            arguments.Add(new BinaryExpressionNode(new IdentifierExpressionNode(new IdentifierNode(name)),
                BinaryOperator.Assign, new LiteralExpressionNode(value, LiteralKind.Boolean), isNamedArgument: true));
        }
        return new AttributeNode(new IdentifierNode("Range"), arguments);
    }

    /// <summary>Keeps the annotation inside the schema domain when a decimal endpoint falls between IEEE values.</summary>
    /// <typeparam name="T">The generated floating-point type.</typeparam>
    /// <param name="name">The schema property used in diagnostics.</param>
    /// <param name="minimum">The strongest lower bound, if present.</param>
    /// <param name="maximum">The strongest upper bound, if present.</param>
    /// <param name="minimumExclusive">Retains exclusivity only for an exactly representable lower endpoint.</param>
    /// <param name="maximumExclusive">Retains exclusivity only for an exactly representable upper endpoint.</param>
    /// <returns>Two invariant literals accepted by the CLR type converter.</returns>
    /// <exception cref="InvalidOperationException">No representable value satisfies both endpoints.</exception>
    private static (string Minimum, string Maximum) FloatingRange<T>(string name, decimal? minimum, decimal? maximum,
        ref bool minimumExclusive, ref bool maximumExclusive)
        where T : struct, System.Numerics.IFloatingPointIeee754<T>, System.Numerics.IMinMaxValue<T>
    {
        var lower = minimum.HasValue ? FloatingBound<T>(minimum.Value, true, ref minimumExclusive) : T.MinValue;
        var upper = maximum.HasValue ? FloatingBound<T>(maximum.Value, false, ref maximumExclusive) : T.MaxValue;
        if ((minimumExclusive ? T.BitIncrement(lower) : lower) > (maximumExclusive ? T.BitDecrement(upper) : upper))
            throw new InvalidOperationException($"Numeric bounds for '{name}' have no permitted floating-point value.");
        return (lower.ToString("R", CultureInfo.InvariantCulture), upper.ToString("R", CultureInfo.InvariantCulture));
    }

    /// <summary>Moves an outward-rounded endpoint one step inward without excluding the new endpoint twice.</summary>
    /// <typeparam name="T">The generated floating-point type.</typeparam>
    /// <param name="bound">The original decimal endpoint.</param>
    /// <param name="lower">True for a lower endpoint, false for an upper endpoint.</param>
    /// <param name="exclusive">The original exclusivity flag, cleared when the bound was rounded.</param>
    /// <returns>A representable endpoint on the correct side of the source value.</returns>
    private static T FloatingBound<T>(decimal bound, bool lower, ref bool exclusive)
        where T : struct, System.Numerics.IFloatingPointIeee754<T>
    {
        var number = T.CreateChecked(bound);
        var comparison = decimal.TryParse(number.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var wire) ? wire.CompareTo(bound) : Math.Sign(bound);
        if (comparison == 0)
            return number;
        exclusive = false;
        if (lower && comparison < 0)
            return T.BitIncrement(number);
        return !lower && comparison > 0 ? T.BitDecrement(number) : number;
    }

    /// <summary>Builds public constants using invariant decimal literals and correctly typed defaults.</summary>
    /// <param name="property">The property whose schema metadata is exported.</param>
    /// <returns>Members for declared keywords only, including explicit zero, false and empty strings.</returns>
    private IReadOnlyList<DeclarationNode> BuildConstantsClassMembers(IrProperty property)
    {
        var constants = new List<DeclarationNode>();
        var constraints = PropertyConstraints(property);
        if (UnwrapNullableOrOptional(property.Type) is IrPrimitiveType { Format: { } format })
            constants.Add(ValidationConstant("Format", BuildSimpleType("string"), ValidationString(format)));
        if (constraints is null)
            return constants;

        foreach (var (name, value) in new[]
        {
            ("MinLength", constraints.MinLength), ("MaxLength", constraints.MaxLength),
            ("MinItems", constraints.MinItems), ("MaxItems", constraints.MaxItems),
            ("MinProperties", constraints.MinProperties), ("MaxProperties", constraints.MaxProperties)
        })
            if (value.HasValue)
                constants.Add(ValidationConstant(name, new SimpleTypeNode(new IdentifierNode("int"), isPrimitive: true),
                    new LiteralExpressionNode(value.Value, LiteralKind.Number)));

        foreach (var (name, value) in new[]
        {
            ("Min", constraints.Min), ("Max", constraints.Max),
            ("ExclusiveMin", constraints.ExclusiveMin), ("ExclusiveMax", constraints.ExclusiveMax),
            ("MultipleOf", constraints.MultipleOf)
        })
            if (value.HasValue)
                constants.Add(ValidationConstant(name, new SimpleTypeNode(new IdentifierNode("decimal"), isPrimitive: true),
                    new LiteralExpressionNode(value.Value.ToString(CultureInfo.InvariantCulture) + "m", LiteralKind.Number)));

        if (constraints.UniqueItems is { } unique)
            constants.Add(ValidationConstant("UniqueItems", new SimpleTypeNode(new IdentifierNode("bool"), isPrimitive: true),
                new LiteralExpressionNode(unique, LiteralKind.Boolean)));
        if (constraints.Pattern is { } pattern)
            constants.Add(ValidationConstant("Pattern", BuildSimpleType("string"), ValidationString(pattern)));
        if (constraints.HasDefault)
        {
            constants.Add(ValidationConstant("DefaultJson", BuildSimpleType("string"),
                ValidationString(JsonSerializer.Serialize(constraints.DefaultValue))));
            if (BuildPropertyDefault(property) is { } literal)
                constants.Add(ValidationConstant("DefaultValue", BuildType(property.Type), literal));
        }
        return constants;
    }

    /// <summary>Creates one documented public constant or read-only typed field.</summary>
    /// <param name="name">The C# keyword identifier used by consumers.</param>
    /// <param name="type">The exact CLR type of the constant.</param>
    /// <param name="value">The schema literal or typed initializer.</param>
    /// <returns>The declaration consumed by attributes and application code.</returns>
    private static FieldDeclarationNode ValidationConstant(string name, TypeNode type, ExpressionNode value) =>
        new(new IdentifierNode(name), type, AccessModifier.Public, isReadOnly: true, isStatic: true,
            defaultValue: value, documentation: new CommentNode($"Declared {name} value.", CommentKind.Xml));
    
    
    /// <summary>Builds an enum source file with its required JSON and serialization imports.</summary>
    /// <param name="enumModel">The normalized enum declaration.</param>
    /// <param name="namespace">The namespace name, or null/empty for the global namespace.</param>
    /// <returns>The enum compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnit(IrEnum enumModel, string? @namespace = null)
    {
        var dependencies = new HashSet<string>();

        // Если enum имеет строковые значения, добавляем using для EnumMember и для JsonConverter/
        // JsonStringEnumMemberName (System.Text.Json игнорирует [EnumMember] — см. BuildEnum)
        if (enumModel.BaseType == IrEnumBaseType.String)
        {
            dependencies.Add("System.Runtime.Serialization");
            dependencies.Add("System.Text.Json.Serialization");
            if (_options.GenerateXmlEnumAttributes)
                dependencies.Add("System.Xml.Serialization");
        }

        var usings = BuildUsingDirectives(dependencies.ToList());
        return CreateCompilationUnit(usings, [BuildEnum(enumModel)], @namespace);
    }
    
    /// <summary>Builds wire-aware enums without truncating numeric values to 32 bits.</summary>
    /// <param name="enumModel">The normalized enum declaration.</param>
    /// <returns>The enum with a sufficient underlying integer type.</returns>
    /// <exception cref="NotSupportedException">A numeric value is fractional or outside signed 64-bit range.</exception>
    /// <exception cref="InvalidOperationException">Distinct enum literals would generate the same PascalCase member.</exception>
    public EnumDeclarationNode BuildEnum(IrEnum enumModel)
    {
        var name = new IdentifierNode(enumModel.Name);
        var comment = !string.IsNullOrEmpty(enumModel.Description)
            ? new CommentNode(enumModel.Description, CommentKind.Xml)
            : null;
        
        var numericValues = enumModel.BaseType == IrEnumBaseType.Integer
            ? enumModel.Values.Select(value => NormalizeRawValue(value.Value) is { } raw && ToInvariantIntegerText(raw) is { } integer
                ? long.Parse(integer, CultureInfo.InvariantCulture)
                : throw new NotSupportedException($"Numeric enum '{enumModel.Name}' member '{value.Name}' is not a signed 64-bit integer.")).ToArray()
            : [];
        var numericKind = numericValues.Any(value => value is < int.MinValue or > int.MaxValue)
            ? IrPrimitiveKind.Long : IrPrimitiveKind.Integer;
        var underlyingType = enumModel.BaseType == IrEnumBaseType.Integer
            ? BuildType(new IrPrimitiveType { PrimitiveKind = numericKind })
            : null;
        
        var isStringEnum = enumModel.BaseType == IrEnumBaseType.String;
        var pascalNames = _options.PascalCaseEnumMembers ? new Dictionary<string, object>(StringComparer.Ordinal) : null;

        var members = enumModel.Values.Select(v =>
        {
            var memberName = GetEnumMemberName(v);
            if (pascalNames is not null && !pascalNames.TryAdd(memberName, v.Value))
                throw new InvalidOperationException(
                    $"C# enum '{enumModel.Name}' values '{pascalNames[memberName]}' and '{v.Value}' both map to '{memberName}'.");
            ExpressionNode? value = null;
            IReadOnlyList<AttributeNode>? attributes = null;

            if (isStringEnum)
            {
                var originalValue = v.Value?.ToString() ?? string.Empty;
                var memberAttributes = new List<AttributeNode>();

                // [EnumMember(Value = "...")] — для DataContract-совместимых сериализаторов
                // (Newtonsoft.Json, WCF и т.п.)
                var enumMemberAttributeName = new IdentifierNode("EnumMember");
                var namedArg = new BinaryExpressionNode(
                    left: new IdentifierExpressionNode(new IdentifierNode("Value")),
                    @operator: BinaryOperator.Add, // Временно, будет обработано в рендерере как именованный аргумент
                    right: new LiteralExpressionNode(originalValue, LiteralKind.String),
                    isNamedArgument: true);
                memberAttributes.Add(new AttributeNode(enumMemberAttributeName, new[] { (ExpressionNode)namedArg }.ToImmutableList()));

                // [JsonStringEnumMemberName("...")] — System.Text.Json игнорирует [EnumMember], но
                // (начиная с .NET 9, при [JsonConverter(typeof(JsonStringEnumConverter))] на самом
                // enum'е — см. ниже) уважает этот атрибут, поэтому исходное строковое значение
                // из схемы (даже если оно не совпадает с PascalCase-именем члена) сериализуется верно.
                memberAttributes.Add(new AttributeNode(
                    new IdentifierNode("JsonStringEnumMemberName"),
                    new[] { (ExpressionNode)new LiteralExpressionNode(originalValue, LiteralKind.String) }.ToImmutableList()));

                if (_options.GenerateXmlEnumAttributes)
                    memberAttributes.Add(new AttributeNode(new IdentifierNode("XmlEnum"),
                        [new LiteralExpressionNode(originalValue, LiteralKind.String)]));

                attributes = memberAttributes.ToImmutableList();
            }
            else
            {
                // Для числовых enum'ов используем обычное присваивание значения (BaseType уже
                // гарантирует Integer здесь — String уходит в ветку выше)
                value = BuildTypedLiteral(v.Value, numericKind);
            }

            return new EnumMemberDeclarationNode(
                name: new IdentifierNode(memberName),
                value: value,
                documentation: !string.IsNullOrEmpty(v.Description)
                    ? new CommentNode(v.Description, CommentKind.Xml)
                    : null,
                attributes: attributes);
        }).ToList<DeclarationNode>();

        // [JsonConverter(typeof(JsonStringEnumConverter))] на самом типе — System.Text.Json по
        // умолчанию сериализует enum как число; без этого атрибута строковые значения из API
        // (например, "in_progress") не проходят round-trip через JsonSerializer.Serialize/Deserialize.
        IReadOnlyList<AttributeNode>? enumAttributes = null;
        if (isStringEnum)
        {
            var converterType = _options.StrictStringEnums
                ? (TypeNode)new GenericTypeNode(new IdentifierNode("ValioStrictStringEnumConverter"),
                    [BuildSimpleType(enumModel.Name)])
                : BuildSimpleType("JsonStringEnumConverter");
            var jsonConverterAttribute = new AttributeNode(
                new IdentifierNode("JsonConverter"),
                new ExpressionNode[] { new TypeOfExpressionNode(converterType) }.ToImmutableList());
            enumAttributes = _options.GenerateDataContractAttributes
                ? [jsonConverterAttribute, new AttributeNode(new IdentifierNode("DataContract"))]
                : [jsonConverterAttribute];
        }

        return new EnumDeclarationNode(
            name: name,
            accessModifier: AccessModifier.Public,
            underlyingType: underlyingType,
            members: members.ToImmutableList(),
            documentation: comment,
            attributes: enumAttributes);
    }

    /// <summary>Formats an enum identifier consistently for declarations and model default expressions.</summary>
    /// <param name="member">The source member with its language-independent identifier.</param>
    /// <returns>The C# member identifier for the active profile.</returns>
    private string GetEnumMemberName(IrEnumValue member) => _options.PascalCaseEnumMembers
        ? _namingConverter.SanitizeIdentifier(_namingConverter.ToPascalCase(member.Name))
        : member.Name;
    
    // Приватные вспомогательные методы для IR
    
    /// <summary>Value types that need no reference initializer for nullable analysis.</summary>
    private static readonly HashSet<string> KnownValueTypeNames = new(StringComparer.Ordinal)
    {
        "int", "uint", "long", "ulong", "short", "ushort", "byte", "sbyte",
        "double", "float", "decimal", "bool", "char",
        "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan", "Guid", "void"
    };

    /// <summary>
    /// Является ли IR-тип ссылкой на enum документа (напрямую или под nullable/optional-обёрткой).
    /// Enum в C# — value-type, поэтому необязательное enum-свойство обязано быть <c>T?</c>.
    /// </summary>
    /// <param name="type">IR-тип свойства.</param>
    /// <returns><see langword="true"/>, если тип разворачивается в <see cref="IrModelReference"/> на enum.</returns>
    private bool IsEnumReference(IrType type)
    {
        return type switch
        {
            IrModelReference reference => EnumNames.Contains(reference.ModelName),
            IrNullableType nullable => IsEnumReference(nullable.InnerType),
            IrOptionalType optional => IsEnumReference(optional.InnerType),
            _ => false
        };
    }

    /// <summary>Determines when a generated model needs an initializer under nullable reference checking.</summary>
    /// <param name="type">The property type after schema mapping, including nullable wrappers.</param>
    /// <returns>True for non-nullable reference properties that would otherwise trigger CS8618.</returns>
    private bool RequiresNonNullableReferenceInitializer(TypeNode type)
    {
        return type switch
        {
            NullableTypeNode => false,
            GenericTypeNode { Name.Name: "ValioJsonPrimitive" } => false,
            SimpleTypeNode simple => !KnownValueTypeNames.Contains(simple.Name.Name),
            _ => true // Arrays, dictionaries and generic collection types are reference types.
        };
    }

    /// <summary>Finds namespaces required by effective model properties and generated members.</summary>
    /// <param name="model">The model whose inheritance plan contributes emitted properties.</param>
    /// <returns>The distinct namespace names required by the generated source.</returns>
    private IReadOnlyList<string> ExtractDependencies(IrModel model)
    {
        model = new IrModel(model) { Properties = IrInheritancePlan.Resolve(model, ModelsByName).EffectiveProperties };
        // Не добавляем зависимости для типов моделей, так как они генерируются в том же namespace
        // Используем только системные типы и типы из других namespace'ов, если они нужны
        var dependencies = new HashSet<string>();
        
        if (model.Properties.Any(property => RequiresJsonPropertyName(property) || AcceptsNumericString(property) ||
            CSharpIrTypeMapper.IsJsonPrimitive(UnwrapNullableOrOptional(property.Type)) ||
            _options.DetailedValidation && PropertyConstraints(property)?.HasDefault == true))
            dependencies.Add("System.Text.Json.Serialization");
        
        // Добавляем using для атрибутов валидации, если они используются
        if (_options.GenerateValidationAttributes)
        {
            var hasValidationAttributes = model.Properties.Any(p => p.IsRequired || PropertyConstraints(p) is not null);
            
            if (hasValidationAttributes)
            {
                dependencies.Add("System.ComponentModel.DataAnnotations");
            }
        }
        
        if (_options.GenerateEqualityMembers)
            dependencies.Add("System");
        foreach (var property in model.Properties)
            ExtractDependenciesFromType(property.Type, dependencies);

        return dependencies.Order(StringComparer.Ordinal).ToList();
    }
    
    /// <summary>Adds system namespaces from structural types without importing model identifiers.</summary>
    /// <param name="type">The normalized type to traverse.</param>
    /// <param name="dependencies">The namespace set being populated.</param>
    private void ExtractDependenciesFromType(IrType type, HashSet<string> dependencies)
    {
        switch (type)
        {
            case IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Date or IrPrimitiveKind.DateTime or IrPrimitiveKind.Time or IrPrimitiveKind.Uuid }:
                dependencies.Add("System");
                break;
            case IrArrayType arrayType:
                ExtractDependenciesFromType(arrayType.ElementType, dependencies);
                break;
            case IrDictionaryType dictType:
                dependencies.Add("System.Collections.Generic");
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
    /// Разворачивает Nullable/Optional обёртки, чтобы добраться до содержательного IrType
    /// (например, чтобы понять, что query-параметр — массив, даже если он объявлен как nullable-массив).
    /// </summary>
    private static IrType UnwrapNullableOrOptional(IrType type)
    {
        while (true)
        {
            switch (type)
            {
                case IrNullableType nullable:
                    type = nullable.InnerType;
                    continue;
                case IrOptionalType optional:
                    type = optional.InnerType;
                    continue;
                default:
                    return type;
            }
        }
    }

    /// <summary>Expands each original path placeholder once per occurrence, retaining the gateway base path.</summary>
    /// <param name="operation">The operation with its original template and collision-free source names.</param>
    /// <returns>Literal path fragments and individually escaped values in wire order.</returns>
    /// <exception cref="InvalidOperationException">The template is malformed or disagrees with its parameters.</exception>
    /// <exception cref="NotSupportedException">The declared path style cannot represent the argument.</exception>
    private static IEnumerable<ExpressionNode> BuildHttpPath(IrOperation operation)
    {
        var path = operation.Path.TrimStart('/');
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; start < path.Length;)
        {
            var open = path.IndexOfAny(['{', '}'], start);
            if (open < 0)
            {
                yield return new LiteralExpressionNode(path[start..], LiteralKind.String);
                break;
            }
            if (open > start)
                yield return new LiteralExpressionNode(path[start..open], LiteralKind.String);
            var close = path.IndexOfAny(['{', '}'], open + 1);
            if (path[open] != '{' || close <= open + 1 || path[close] != '}')
                throw new InvalidOperationException($"C# operation '{operation.MethodName}' has a malformed path template.");

            var name = path[(open + 1)..close];
            var parameter = operation.PathParameters.FirstOrDefault(item => item.OriginalName == name)
                ?? throw new InvalidOperationException($"C# operation '{operation.MethodName}' has no path parameter for '{{{name}}}'.");
            used.Add(name);
            var prefix = parameter.Style switch
            {
                null or IrParameterStyle.Simple => "",
                IrParameterStyle.Label => ".",
                IrParameterStyle.Matrix => $";{Uri.EscapeDataString(name)}=",
                _ => throw new NotSupportedException($"C# path parameter '{name}' requires simple, label or matrix style.")
            };
            if (prefix.Length != 0)
                yield return new LiteralExpressionNode(prefix, LiteralKind.String);
            var argument = new IdentifierExpressionNode(new IdentifierNode(parameter.Name));
            var delimiter = parameter.Explode == true && prefix.Length != 0 ? prefix : ",";
            yield return UnwrapNullableOrOptional(parameter.Type) is IrArrayType
                ? BuildJoinedParameterExpression(argument, delimiter, escape: true)
                : BuildQueryValueExpression(argument);
            start = close + 1;
        }
        foreach (var parameter in operation.PathParameters)
            if (!used.Contains(parameter.OriginalName))
                throw new InvalidOperationException($"C# operation '{operation.MethodName}' has no placeholder for path parameter '{parameter.OriginalName}'.");
    }

    /// <summary>Builds escaped URL scalar text with invariant formatting and enum wire values.</summary>
    /// <param name="valueExpr">The source value expression.</param>
    /// <returns>An expression producing one percent-encoded URL component.</returns>
    private static ExpressionNode BuildQueryValueExpression(ExpressionNode valueExpr)
    {
        ExpressionNode text = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("HttpWireValueFormatter")),
                member: new IdentifierNode("Format")),
            arguments: new[] { valueExpr }.ToImmutableList());
        return new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("Uri")),
                member: new IdentifierNode("EscapeDataString")),
            arguments: new[] { text }.ToImmutableList());
    }

    /// <summary>Joins a collection using invariant HTTP scalars with optional per-item URL encoding.</summary>
    /// <param name="value">The generated collection expression.</param>
    /// <param name="delimiter">The separator placed between the formatted values.</param>
    /// <param name="escape">Whether to percent-encode each item before inserting separators.</param>
    /// <returns>The generated collection formatting call.</returns>
    private static ExpressionNode BuildJoinedParameterExpression(ExpressionNode value, string delimiter, bool escape) =>
        new CallExpressionNode(
            new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("HttpWireValueFormatter")),
                new IdentifierNode("JoinValues")),
            [value, new LiteralExpressionNode(delimiter, LiteralKind.String), new LiteralExpressionNode(escape, LiteralKind.Boolean)]);

    /// <summary>Resolves supported query-array separators and distinguishes expanded form arrays.</summary>
    /// <param name="parameter">The query parameter with optional OpenAPI serialization metadata.</param>
    /// <returns>Null for repeated form entries, otherwise the separator for one query value.</returns>
    /// <exception cref="NotSupportedException">The array uses a style that cannot be sent as a flat query string.</exception>
    private static string? GetQueryArrayDelimiter(IrParameter parameter) =>
        (parameter.Style ?? IrParameterStyle.Form, parameter.Explode) switch
        {
            (IrParameterStyle.Form, false) => ",",
            (IrParameterStyle.Form, _) => null,
            (IrParameterStyle.SpaceDelimited, not true) => "%20",
            (IrParameterStyle.PipeDelimited, not true) => "%7C",
            _ => throw new NotSupportedException($"C# query array '{parameter.OriginalName}' uses an unsupported style or explode value.")
        };

    /// <summary>Executes statements only when an optional input or activity is present.</summary>
    /// <param name="paramName">The identifier tested for null.</param>
    /// <param name="statements">The guarded statements.</param>
    /// <returns>The conditional statement.</returns>
    private static IfStatementNode BuildNotNullGuard(string paramName, params StatementNode[] statements)
    {
        var notNullCheck = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode(paramName)),
            @operator: BinaryOperator.NotEqual,
            right: new LiteralExpressionNode("null", LiteralKind.Null));

        return new IfStatementNode(
            condition: notNullCheck,
            thenBlock: new BlockNode(statements.ToImmutableList()));
    }
    
    /// <summary>Resolves a schema default to a scalar literal, a constructor or a declared enum member.</summary>
    /// <param name="property">The property whose schema declares the default.</param>
    /// <returns>The typed default expression, or null when no valid default exists.</returns>
    private ExpressionNode? BuildPropertyDefault(IrProperty property)
    {
        var type = UnwrapNullableOrOptional(property.Type);
        var constraints = PropertyConstraints(property);
        if (constraints?.DefaultValue is not { } rawDefault)
            return null;
        if (type is IrModelReference reference &&
            EnumsByName.TryGetValue(reference.ModelName, out var enumModel))
        {
            var target = NormalizeRawValue(rawDefault);
            var member = enumModel.Values.FirstOrDefault(value =>
                enumModel.BaseType == IrEnumBaseType.String
                    ? string.Equals(Convert.ToString(NormalizeRawValue(value.Value), CultureInfo.InvariantCulture),
                        Convert.ToString(target, CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    : target is not null && NormalizeRawValue(value.Value) is { } enumValue &&
                        ToInvariantIntegerText(enumValue) is { } integer && integer == ToInvariantIntegerText(target));
            var enumTypeName = _options.ExternalTypes.GetValueOrDefault(reference.ModelName)
                ?? (string.IsNullOrEmpty(_modelNamespace)
                    ? $"global::{reference.ModelName}"
                    : $"global::{_modelNamespace}.{reference.ModelName}");
            return member is null ? null : new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode(enumTypeName)), new IdentifierNode(GetEnumMemberName(member)));
        }

        if (type is not IrPrimitiveType primitive)
            return null;
        if (primitive.PrimitiveKind is IrPrimitiveKind.Uuid or IrPrimitiveKind.Date or IrPrimitiveKind.Time or IrPrimitiveKind.DateTime)
            return BuildConstructedDefault(primitive.PrimitiveKind, NormalizeRawValue(rawDefault) as string);
        return BuildTypedLiteral(rawDefault, primitive.PrimitiveKind, primitive.Format, constraints);
    }

    /// <summary>Validates structured wire defaults at generation time and emits culture-independent constructors.</summary>
    /// <param name="kind">The declared scalar kind.</param>
    /// <param name="text">The original string token, without JSON quoting.</param>
    /// <returns>A typed initializer retaining all seven tick digits, or null for a malformed or lossy value.</returns>
    private ExpressionNode? BuildConstructedDefault(IrPrimitiveKind kind, string? text)
    {
        if (string.IsNullOrEmpty(text) || text.AsSpan().Trim().Length != text.Length)
            return null;

        var culture = CultureInfo.InvariantCulture;
        if (kind == IrPrimitiveKind.Uuid && Guid.TryParseExact(text, "D", out var guid))
            return ConstructScalar("Guid", new LiteralExpressionNode(guid.ToString("D"), LiteralKind.String));
        if (kind == IrPrimitiveKind.Date && DateOnly.TryParseExact(text, "yyyy-MM-dd", culture, DateTimeStyles.None, out var date))
            return ConstructScalar("DateOnly", new LiteralExpressionNode(date.Year, LiteralKind.Number),
                new LiteralExpressionNode(date.Month, LiteralKind.Number), new LiteralExpressionNode(date.Day, LiteralKind.Number));
        if (kind == IrPrimitiveKind.Time && !text.EndsWith('.') &&
            TimeOnly.TryParseExact(text, ["HH:mm:ss", "HH:mm:ss.FFFFFFF"], culture, DateTimeStyles.None, out var time))
            return ConstructScalar("TimeOnly", TickLiteral(time.Ticks));

        if (kind != IrPrimitiveKind.DateTime || text.Length < 20)
            return null;
        var utc = text[^1] is 'Z' or 'z';
        var offsetStart = text.Length - (utc ? 1 : 6);
        if (offsetStart < 19 || text[offsetStart - 1] == '.' || text[10] is not ('T' or 't') ||
            (!utc && (text[offsetStart] is not ('+' or '-') || text[^3] != ':')))
            return null;
        var normalized = text.ToUpperInvariant();
        if (!DateTimeOffset.TryParseExact(normalized,
                ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                 "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
                culture, DateTimeStyles.AssumeUniversal, out var stamp))
            return null;

        return _options.UseDateTimeOffset
            ? ConstructScalar("DateTimeOffset", TickLiteral(stamp.Ticks), ConstructScalar("TimeSpan", TickLiteral(stamp.Offset.Ticks)))
            : ConstructScalar("DateTime", TickLiteral(stamp.UtcTicks), new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("global::System.DateTimeKind")), new IdentifierNode("Utc")));
    }

    /// <summary>Qualifies constructor targets so model member names cannot shadow framework types.</summary>
    /// <param name="name">The framework type selected by the generator.</param>
    /// <param name="arguments">Validated typed constructor arguments.</param>
    /// <returns>The object creation expression.</returns>
    private static CallExpressionNode ConstructScalar(string name, params ExpressionNode[] arguments) =>
        new(new IdentifierExpressionNode(new IdentifierNode("global::System." + name)), arguments, isNewExpression: true);

    /// <summary>Emits ticks directly without truncating fractional seconds to milliseconds.</summary>
    /// <param name="ticks">The exact number of 100-nanosecond intervals.</param>
    /// <returns>The signed long literal.</returns>
    private static LiteralExpressionNode TickLiteral(long ticks) =>
        new(ticks.ToString(CultureInfo.InvariantCulture) + "L", LiteralKind.Number);

    /// <summary>Builds a schema-typed literal only when its value fits the emitted C# type.</summary>
    /// <param name="value">The boxed primitive or JSON value extracted from the schema.</param>
    /// <param name="targetKind">The declared schema primitive kind.</param>
    /// <param name="format">The explicit schema format, if it distinguishes C# numeric types.</param>
    /// <param name="constraints">Numeric limits on the schema that supplied the default, if any.</param>
    /// <returns>A valid C# literal, or null when the value cannot be represented faithfully.</returns>
    private static LiteralExpressionNode? BuildTypedLiteral(object? value, IrPrimitiveKind targetKind,
        string? format = null, IrPropertyConstraints? constraints = null)
    {
        value = NormalizeRawValue(value);
        if (value == null)
            return null;

        switch (targetKind)
        {
            case IrPrimitiveKind.Integer:
            case IrPrimitiveKind.Long:
            {
                var (_, minimum, maximum, suffix) = CSharpIrTypeMapper.IntegerType(targetKind, format);
                var text = ToInvariantIntegerText(value, minimum, maximum, constraints);
                return text != null ? new LiteralExpressionNode(text + suffix, LiteralKind.Number) : null;
            }
            case IrPrimitiveKind.Number when format == "decimal":
            {
                return ExactDecimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var number)
                    && AcceptsNumber(number, constraints)
                    ? new LiteralExpressionNode(number.ToString(CultureInfo.InvariantCulture) + "m", LiteralKind.Number)
                    : null;
            }
            case IrPrimitiveKind.Number:
            {
                var text = format == "float"
                    ? ToFloatingLiteral<float>(value, constraints, "f")
                    : ToFloatingLiteral<double>(value, constraints, "d");
                return text != null ? new LiteralExpressionNode(text, LiteralKind.Number) : null;
            }
            case IrPrimitiveKind.Boolean:
            {
                var text = ToInvariantBoolText(value);
                return text != null ? new LiteralExpressionNode(text, LiteralKind.Boolean) : null;
            }
            case IrPrimitiveKind.String:
                return new LiteralExpressionNode(value.ToString() ?? string.Empty, LiteralKind.String);
            default:
                return null;
        }
    }

    /// <summary>Unwraps defaults and enum members without converting a JSON number through a floating-point type.</summary>
    /// <param name="value">A boxed scalar, JSON element or JSON node from the IR.</param>
    /// <returns>The scalar value, original number token, or null for a missing value.</returns>
    private static object? NormalizeRawValue(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonElement element:
                return element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString(),
                    JsonValueKind.Number => element.GetRawText(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => element.ToString()
                };
            case JsonValue jsonValue:
                return NormalizeRawValue(TryGetJsonValue(jsonValue));
            case JsonNode jsonNode:
                return jsonNode.ToString();
            default:
                return value;
        }
    }

    /// <summary>Reads either a CLR scalar or the backing JSON element of a parsed value.</summary>
    /// <param name="jsonValue">The scalar JSON node.</param>
    /// <returns>The boxed value, falling back to its text when unboxing is unavailable.</returns>
    private static object? TryGetJsonValue(JsonValue jsonValue)
    {
        try
        {
            return jsonValue.GetValue<object>();
        }
        catch
        {
            return jsonValue.ToString();
        }
    }

    /// <summary>Formats an exact integer without rounding, overflow, or floating-point precision loss.</summary>
    /// <param name="value">The boxed numeric value or invariant schema text.</param>
    /// <param name="minimum">The smallest permitted CLR integer, defaulting to the signed enum domain.</param>
    /// <param name="maximum">The largest permitted CLR integer, defaulting to the signed enum domain.</param>
    /// <param name="constraints">Additional bounds on a property default.</param>
    /// <returns>Integer digits without a suffix, or null for fractional and out-of-range inputs.</returns>
    private static string? ToInvariantIntegerText(object value, decimal minimum = long.MinValue,
        decimal maximum = long.MaxValue, IrPropertyConstraints? constraints = null)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (!ExactDecimal.TryParse(text, out var number) || decimal.Truncate(number) != number ||
            number < minimum || number > maximum || !AcceptsNumber(number, constraints))
            return null;

        return number.ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>Checks exact bounds and divisibility before emitting a numeric initializer.</summary>
    /// <param name="number">The exact schema number.</param>
    /// <param name="limits">The optional constraints for its property.</param>
    /// <returns>True when the number satisfies every specified numeric constraint.</returns>
    private static bool AcceptsNumber(decimal number, IrPropertyConstraints? limits) =>
        limits is null || !(number < limits.Min || number > limits.Max ||
            number <= limits.ExclusiveMin || number >= limits.ExclusiveMax) &&
            (limits.MultipleOf is not { } step || (step > 0 && number % step == 0));

    /// <summary>Builds a finite literal only when the target type preserves the original JSON number on the wire.</summary>
    /// <typeparam name="T">The chosen IEEE floating-point type.</typeparam>
    /// <param name="value">The boxed numeric value or invariant schema text.</param>
    /// <param name="constraints">The numeric constraints of the schema supplying the default.</param>
    /// <param name="suffix">The matching C# literal suffix.</param>
    /// <returns>The round-trip literal, or null for invalid tokens, overflow, underflow or precision loss.</returns>
    private static string? ToFloatingLiteral<T>(object value, IrPropertyConstraints? constraints, string suffix)
        where T : struct, System.Numerics.IFloatingPointIeee754<T>
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (text is null || !T.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !T.IsFinite(number))
            return null;

        var literal = number.ToString("R", CultureInfo.InvariantCulture);
        try
        {
            using var source = JsonDocument.Parse(text);
            using var output = JsonDocument.Parse(literal);
            if (!JsonElement.DeepEquals(source.RootElement, output.RootElement))
                return null;
        }
        catch (JsonException)
        {
            return null;
        }

        if (constraints is null)
            return literal + suffix;
        if (ExactDecimal.TryParse(text, out var exact))
            return AcceptsNumber(exact, constraints) ? literal + suffix : null;

        // The IEEE exponent range includes subnormals and large values outside the decimal domain.
        if (constraints.Min is { } min && number < T.CreateChecked(min) ||
            constraints.Max is { } max && number > T.CreateChecked(max) ||
            constraints.ExclusiveMin is { } lower && number <= T.CreateChecked(lower) ||
            constraints.ExclusiveMax is { } upper && number >= T.CreateChecked(upper) ||
            constraints.MultipleOf is not null)
            return null;
        return literal + suffix;
    }

    /// <summary>Accepts native booleans and their textual representations.</summary>
    /// <param name="value">The normalized schema default.</param>
    /// <returns>The lowercase C# literal or null for an invalid value.</returns>
    private static string? ToInvariantBoolText(object value)
    {
        return value switch
        {
            bool b => b ? "true" : "false",
            string s when bool.TryParse(s.Trim(), out var parsed) => parsed ? "true" : "false",
            _ => null
        };
    }


    /// <summary>
    /// Builds a complete client method for an HTTP operation.
    /// </summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <returns>A method declaration containing documentation and an executable body.</returns>
    public MethodDeclarationNode BuildMethod(IrOperation operation)
    {
        return BuildMethod(operation, includeBody: true, useInheritDoc: false);
    }

    /// <summary>Builds a client method while allowing interface and implementation projections to share one path.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="includeBody">Whether to emit the executable HTTP body.</param>
    /// <param name="useInheritDoc">Whether the interface supplies the method documentation.</param>
    /// <param name="withResponse">Whether to emit the response-aware overload.</param>
    /// <returns>The projected method declaration.</returns>
    private MethodDeclarationNode BuildMethod(IrOperation operation, bool includeBody, bool useInheritDoc, bool withResponse = false)
    {
        operation = ResolveMethodParameterCollisions(operation);
        var response = SelectSuccessResponse(GetSuccessResponses(operation));
        return new MethodDeclarationNode(
            name: new IdentifierNode(withResponse ? MetadataMethodName(operation) : operation.MethodName),
            returnType: withResponse ? BuildMetadataReturnType(response) : BuildOperationReturnType(response),
            parameters: BuildMethodParameters(operation),
            body: includeBody ? BuildMethodBody(operation, withResponse) : null,
            accessModifier: AccessModifier.Public,
            isAsync: true,
            documentation: useInheritDoc ? null : BuildOperationSummary(operation),
            isInterfaceMethod: !includeBody,
            useInheritDoc: useInheritDoc)
        {
            RemarksDocumentation = useInheritDoc ? null : GetOperationRemarks(operation),
            ReturnsDocumentation = useInheritDoc ? null : withResponse ? MetadataReturnDocumentation : GetOperationReturns(response)
        };
    }

    /// <summary>Builds the summary from the operation summary or its most specific available description.</summary>
    /// <param name="operation">The operation documented by the generated method.</param>
    /// <returns>OpenAPI documentation, falling back to the verb and route.</returns>
    private static CommentNode BuildOperationSummary(IrOperation operation)
    {
        var text = !string.IsNullOrWhiteSpace(operation.Summary) ? operation.Summary
            : !string.IsNullOrWhiteSpace(operation.Description) ? operation.Description
            : $"Sends {operation.HttpMethod} {operation.Path}.";
        return new CommentNode(text, CommentKind.Xml);
    }

    /// <summary>Preserves the description when the operation supplies a distinct summary.</summary>
    /// <param name="operation">The operation carrying the source documentation.</param>
    /// <returns>The supplementary description, if present and distinct.</returns>
    private static string? GetOperationRemarks(IrOperation operation) =>
        !string.IsNullOrWhiteSpace(operation.Summary) && operation.Description != operation.Summary
            ? operation.Description : null;

    /// <summary>Documents the successful response selected for the generated return type.</summary>
    /// <param name="response">The selected success response, if available.</param>
    /// <returns>The schema's response description or the result's transport meaning.</returns>
    private static string GetOperationReturns(IrResponse? response) => IsStreamingResponse(response)
        ? "The HTTP response, including error statuses, with an unread body. The caller owns and must dispose the response. Pass a cancellation token to content reads."
        : !string.IsNullOrWhiteSpace(response?.Description) ? response.Description
        : response?.Type is null ? "A task that completes when the request succeeds." : "The successful response body.";

    /// <summary>Builds a documented interface method without an implementation body.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <returns>The interface declaration for the HTTP operation.</returns>
    private MethodDeclarationNode BuildInterfaceMethod(IrOperation operation) =>
        BuildMethod(operation, includeBody: false, useInheritDoc: false);

    /// <summary>Builds source for the document whose indexes were supplied at construction.</summary>
    /// <param name="document">The normalized document to generate.</param>
    /// <param name="namespace">The optional generated namespace.</param>
    /// <returns>The generated source compilation units.</returns>
    /// <exception cref="ArgumentException">The document differs from the constructor context.</exception>
    public IReadOnlyList<CompilationUnitNode> BuildCompilationUnits(IrDocument document, string? @namespace = null)
    {
        if (!ReferenceEquals(document, DocumentContext.Document))
            throw new ArgumentException("The document must match the context supplied to this builder.", nameof(document));

        return BuildCompilationUnitsInternal(document, @namespace);
    }
    
    /// <summary>Builds each model once in the shared dependency order before enums and clients.</summary>
    /// <param name="document">The document already checked against the constructor context.</param>
    /// <param name="namespace">The namespace of generated declarations.</param>
    /// <returns>The complete ordered compilation units.</returns>
    private IReadOnlyList<CompilationUnitNode> BuildCompilationUnitsInternal(IrDocument document, string? @namespace = null)
    {
        var compilationUnits = new List<CompilationUnitNode>();
        
        foreach (var model in DocumentContext.ModelsInDependencyOrder)
            compilationUnits.Add(BuildCompilationUnit(model, @namespace));

        // Генерируем enum'ы
        foreach (var enumModel in document.Enums)
        {
            compilationUnits.Add(BuildCompilationUnit(enumModel, @namespace));
        }
        
        // Генерируем IHttpClientMetrics и HttpClientMetrics один раз, если включены метрики и есть хотя бы один клиент
        if (_options.GenerateMetrics && document.Clients.Count > 0)
        {
            compilationUnits.Add(BuildCompilationUnitForIHttpClientMetrics(@namespace));
            compilationUnits.Add(BuildCompilationUnitForHttpClientMetrics(@namespace));
        }
        
        // Генерируем клиенты
        foreach (var client in document.Clients)
        {
            // Если интерфейсы в отдельном файле, генерируем их отдельно
            if (_options.GenerateInterfaces && _options.InterfaceFileStrategy == InterfaceFileStrategy.SeparateFile)
            {
                compilationUnits.Add(BuildCompilationUnitForInterface(client, @namespace));
            }
            
            compilationUnits.Add(BuildCompilationUnit(client, @namespace));
            
            // Если включен OpenTelemetry (traces или metrics), генерируем декоратор
            if (_options.GenerateTraces || _options.GenerateMetrics)
            {
                compilationUnits.Add(BuildCompilationUnitForDecorator(client, @namespace));
            }
        }
        
        // Генерируем ApiException один раз, если есть хотя бы один клиент
        if (document.Clients.Count > 0)
        {
            compilationUnits.Add(BuildCompilationUnitApiException(@namespace));
        }
        
        return compilationUnits;
    }
    
    /// <summary>Reserves schema names for DTOs and assigns a distinct CLR name to a conflicting client.</summary>
    /// <param name="client">The original client, also used to name its output file.</param>
    /// <returns>The name shared by the client, interface, decorator and DI registration.</returns>
    internal string ResolveClientName(IrClient client)
    {
        var candidate = client.Name;
        var suffix = 1;
        while (DocumentContext.KnownTypeNames.Contains(candidate) ||
            _options.GenerateInterfaces && DocumentContext.KnownTypeNames.Contains("I" + candidate) ||
            (_options.GenerateTraces || _options.GenerateMetrics) &&
                DocumentContext.KnownTypeNames.Contains(candidate + "TelemetryDecorator") ||
            candidate != client.Name && DocumentContext.Document.Clients.Any(other => other.Name == candidate))
        {
            candidate = client.Name + "Client" + (suffix == 1 ? "" : suffix.ToString(CultureInfo.InvariantCulture));
            suffix++;
        }
        return candidate;
    }

    /// <summary>Resolves the client type before prefixing operations that would hide it or an enabled client property.</summary>
    /// <param name="client">The normalized HTTP client.</param>
    /// <returns>The original client or a copy with distinct CLR names and unchanged operation identifiers.</returns>
    private IrClient ResolveMemberNameCollisions(IrClient client)
    {
        var className = ResolveClientName(client);
        if (className != client.Name)
            client = new IrClient(client) { Name = className };

        var reserved = new HashSet<string>(StringComparer.Ordinal) { client.Name };
        if (_options.DetailedValidation)
            reserved.Add("ValidationOptions");
        if (_options.TransportDiagnostics)
            reserved.Add("OnValioDiagnostic");
        if (!client.Operations.Any(operation => reserved.Contains(operation.MethodName)))
            return client;

        var used = client.Operations.Select(operation => operation.MethodName).ToHashSet(StringComparer.Ordinal);
        used.UnionWith(reserved);
        var operations = client.Operations.Select(operation =>
        {
            if (!reserved.Contains(operation.MethodName))
                return operation;
            var candidate = ToPascalCase(operation.HttpMethod) + operation.MethodName;
            while (!used.Add(candidate))
                candidate += "_";
            return new IrOperation(operation) { MethodName = candidate, OriginalMethodName = operation.OriginalMethodName };
        }).ToList();

        return new IrClient(client) { Operations = operations };
    }

    /// <summary>Приводит слово к PascalCase: <c>post</c> -> <c>Post</c>.</summary>
    /// <param name="value">Исходное слово.</param>
    /// <returns>Слово с заглавной первой буквой.</returns>
    private static string ToPascalCase(string value)
        => string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();

    /// <summary>Builds an injectable HTTP client and its optional colocated interface.</summary>
    /// <param name="client">The normalized client operations.</param>
    /// <param name="namespace">The namespace name, or null/empty for the global namespace.</param>
    /// <returns>The client compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnit(IrClient client, string? @namespace = null)
    {
        client = ResolveMemberNameCollisions(client);

        var usings = BuildUsingDirectives(ExtractDependencies(client));
        var declarations = new List<DeclarationNode>();
        
        // Если нужно генерировать интерфейсы и они в том же файле
        if (_options.GenerateInterfaces && _options.InterfaceFileStrategy == InterfaceFileStrategy.SameFile)
        {
            var interfaceNode = BuildClientInterface(client);
            declarations.Add(interfaceNode);
        }
        
        var classNode = BuildClientClass(client);
        declarations.Add(classNode);
        
        return CreateCompilationUnit(usings, declarations, @namespace);
    }
    
    /// <summary>Builds a standalone interface for the generated HTTP client.</summary>
    /// <param name="client">The normalized client operations.</param>
    /// <param name="namespace">The namespace name, or null/empty for the global namespace.</param>
    /// <returns>The interface compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnitForInterface(IrClient client, string? @namespace = null)
    {
        client = ResolveMemberNameCollisions(client);

        var usings = BuildUsingDirectives(ExtractDependencies(client));
        var interfaceNode = BuildClientInterface(client);
        return CreateCompilationUnit(usings, [interfaceNode], @namespace);
    }
    
    /// <summary>Builds the shared asynchronous metrics contract.</summary>
    /// <param name="namespace">The generated namespace.</param>
    /// <returns>The metrics interface compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnitForIHttpClientMetrics(string? @namespace = null)
    {
        var dependencies = new HashSet<string> { "System", "System.Threading.Tasks" };
        var usings = BuildUsingDirectives(dependencies.ToList());
        var metricsInterface = BuildIHttpClientMetricsInterface();
        return CreateCompilationUnit(usings, [metricsInterface], @namespace);
    }
    
    /// <summary>Builds shared metrics with the namespaces required by Meter and its instruments.</summary>
    /// <param name="namespace">The generated namespace.</param>
    /// <returns>The metrics implementation compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnitForHttpClientMetrics(string? @namespace = null)
    {
        var dependencies = new HashSet<string> { "System", "System.Collections.Generic", "System.Diagnostics.Metrics", "System.Threading.Tasks" };
        var usings = BuildUsingDirectives(dependencies.ToList());
        var metricsClass = BuildHttpClientMetricsClass();
        return CreateCompilationUnit(usings, [metricsClass], @namespace);
    }
    
    /// <summary>Builds the tracing and metrics decorator for a generated client.</summary>
    /// <param name="client">The operations wrapped by the decorator.</param>
    /// <param name="namespace">The namespace name, or null/empty for the global namespace.</param>
    /// <returns>The telemetry decorator compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnitForDecorator(IrClient client, string? @namespace = null)
    {
        client = ResolveMemberNameCollisions(client);

        var dependencies = ExtractDependencies(client).ToList();
        // Добавляем зависимости для OpenTelemetry
        dependencies.Add("System.Diagnostics");
        
        var usings = BuildUsingDirectives(dependencies);
        var decoratorNode = BuildOpenTelemetryDecorator(client);
        return CreateCompilationUnit(usings, [decoratorNode], @namespace);
    }
    
    /// <summary>Builds a decorator whose metrics dependency uses the public metrics contract.</summary>
    /// <param name="client">The client operations wrapped by telemetry.</param>
    /// <returns>The telemetry decorator class.</returns>
    private ClassDeclarationNode BuildOpenTelemetryDecorator(IrClient client)
    {
        var decoratorName = new IdentifierNode($"{client.Name}TelemetryDecorator");
        var baseClientName = new IdentifierNode(client.Name);
        var interfaceName = _options.GenerateInterfaces 
            ? new IdentifierNode($"I{client.Name}")
            : null;
        
        var members = new List<DeclarationNode>();
        
        // Поле для базового клиента
        var baseClientField = new FieldDeclarationNode(
            name: new IdentifierNode("_baseClient"),
            type: interfaceName != null 
                ? new SimpleTypeNode(interfaceName, isPrimitive: false)
                : new SimpleTypeNode(baseClientName, isPrimitive: false),
            accessModifier: AccessModifier.Private,
            isReadOnly: true,
            defaultValue: null);
        members.Add(baseClientField);
        
        // Поле для ActivitySource
        var activitySourceField = new FieldDeclarationNode(
            name: new IdentifierNode("_activitySource"),
            type: new SimpleTypeNode(new IdentifierNode("ActivitySource"), isPrimitive: false),
            accessModifier: AccessModifier.Private,
            isReadOnly: true,
            defaultValue: null);
        members.Add(activitySourceField);
        
        // Поле для метрик (если включены)
        if (_options.GenerateMetrics)
        {
            var metricsField = new FieldDeclarationNode(
                name: new IdentifierNode("_metrics"),
                type: new SimpleTypeNode(new IdentifierNode("IHttpClientMetrics"), isPrimitive: false),
                accessModifier: AccessModifier.Private,
                isReadOnly: true,
                defaultValue: null);
            members.Add(metricsField);
        }
        
        // Конструктор
        var constructorParams = new List<ParameterDeclarationNode>
        {
            new ParameterDeclarationNode(
                name: new IdentifierNode("baseClient"),
                type: interfaceName != null 
                    ? new SimpleTypeNode(interfaceName, isPrimitive: false)
                    : new SimpleTypeNode(baseClientName, isPrimitive: false),
                isRequired: true),
            new ParameterDeclarationNode(
                name: new IdentifierNode("activitySource"),
                type: new SimpleTypeNode(new IdentifierNode("ActivitySource"), isPrimitive: false),
                isRequired: true)
        };
        
        // Добавляем параметры для метрик, если включены
        if (_options.GenerateMetrics)
        {
            constructorParams.Add(new ParameterDeclarationNode(
                name: new IdentifierNode("metrics"),
                type: new SimpleTypeNode(new IdentifierNode("IHttpClientMetrics"), isPrimitive: false),
                isRequired: true));
        }
        
        var constructorBodyStatements = new List<StatementNode>();
        // _baseClient = baseClient;
        var baseClientAssignment = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("_baseClient")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("baseClient")));
        constructorBodyStatements.Add(new ExpressionStatementNode(baseClientAssignment));
        
        // _activitySource = activitySource;
        var activitySourceAssignment = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("_activitySource")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("activitySource")));
        constructorBodyStatements.Add(new ExpressionStatementNode(activitySourceAssignment));
        
        // Инициализация метрик, если включены
        if (_options.GenerateMetrics)
        {
            // _metrics = metrics;
            var metricsAssignment = new BinaryExpressionNode(
                left: new IdentifierExpressionNode(new IdentifierNode("_metrics")),
                @operator: BinaryOperator.Assign,
                right: new IdentifierExpressionNode(new IdentifierNode("metrics")));
            constructorBodyStatements.Add(new ExpressionStatementNode(metricsAssignment));
        }
        
        var constructorBody = new BlockNode(constructorBodyStatements.ToImmutableList());
        var constructor = new ConstructorDeclarationNode(
            name: decoratorName,
            parameters: constructorParams.ToImmutableList(),
            body: constructorBody,
            accessModifier: AccessModifier.Public);
        members.Add(constructor);
        
        // Базовые типы (интерфейс если есть, иначе пусто)
        var baseTypes = new List<TypeNode>();
        if (interfaceName != null)
        {
            baseTypes.Add(new SimpleTypeNode(interfaceName, isPrimitive: false));
        }
        
        // Методы декоратора (оборачивают вызовы базового клиента в Activity)
        var decoratorMethods = client.Operations
            .Select(op => BuildDecoratorMethod(op, client.Name))
            .ToList<DeclarationNode>();
        decoratorMethods.AddRange(MetadataOperations(client).Select(op => BuildDecoratorMethod(op, client.Name, withResponse: true)));
        members.AddRange(decoratorMethods);
        
        return new ClassDeclarationNode(
            name: decoratorName,
            accessModifier: AccessModifier.Public,
            isSealed: true,
            isStatic: false,
            isPartial: false,
            baseTypes: baseTypes.ToImmutableList(),
            members: members.ToImmutableList());
    }
    
    /// <summary>Wraps an operation with optional tracing and metrics for typed or bodyless tasks.</summary>
    /// <param name="operation">The operation with the original HTTP contract.</param>
    /// <param name="clientName">The client identity used by telemetry tags.</param>
    /// <param name="withResponse">Whether the decorated method preserves response metadata.</param>
    /// <returns>A decorator method matching the generated client signature.</returns>
    private MethodDeclarationNode BuildDecoratorMethod(IrOperation operation, string clientName, bool withResponse = false)
    {
        operation = ResolveMethodParameterCollisions(operation);
        var name = new IdentifierNode(withResponse ? MetadataMethodName(operation) : operation.MethodName);
        var response = SelectSuccessResponse(GetSuccessResponses(operation));
        var returnType = withResponse ? BuildMetadataReturnType(response) : BuildOperationReturnType(response);
        var resultType = ExtractReturnTypeGenericArgument(returnType);
        var parameters = BuildMethodParameters(operation);
        var usedNames = parameters.Select(parameter => parameter.Name.Name).ToHashSet(StringComparer.Ordinal);
        var activityName = "activity";
        while (!usedNames.Add(activityName)) activityName += "_";
        var exceptionName = "exception";
        while (!usedNames.Add(exceptionName)) exceptionName += "_";
        var activity = new IdentifierExpressionNode(new IdentifierNode(activityName));
        var exception = new IdentifierExpressionNode(new IdentifierNode(exceptionName));
        var statements = new List<StatementNode>();
        if (_options.GenerateTraces)
        {
            var traceName = string.IsNullOrWhiteSpace(_options.ServiceName)
                ? $"{clientName}.{operation.MethodName}"
                : $"{_options.ServiceName}.{clientName}.{operation.MethodName}";
            var startActivity = new CallExpressionNode(
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this._activitySource")), new IdentifierNode("StartActivity")),
                new ExpressionNode[] { new LiteralExpressionNode(traceName, LiteralKind.String) });
            statements.Add(new VariableDeclarationStatementNode(
                new IdentifierNode(activityName), new NullableTypeNode(BuildSimpleType("Activity")), startActivity));
        }

        ExpressionNode invocation = new CallExpressionNode(
            new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this._baseClient")), name),
            parameters.Select(parameter => new IdentifierExpressionNode(parameter.Name)).ToImmutableList<ExpressionNode>());
        if (_options.GenerateMetrics)
        {
            var callback = new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("async")),
                isLambda: true, lambdaBody: new AwaitExpressionNode(invocation));
            invocation = new CallExpressionNode(
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this._metrics")), new IdentifierNode("Measure")),
                new ExpressionNode[] { new LiteralExpressionNode(clientName, LiteralKind.String), new LiteralExpressionNode(operation.MethodName, LiteralKind.String), callback },
                genericTypeArgument: resultType);
        }
        var awaitedInvocation = new AwaitExpressionNode(invocation);
        var tryStatements = resultType is null
            ? new StatementNode[] { new ExpressionStatementNode(awaitedInvocation) }
            : new StatementNode[] { new ReturnStatementNode(awaitedInvocation) };
        var catchStatements = new List<StatementNode>();
        var finallyStatements = new List<StatementNode>();
        if (_options.GenerateTraces)
        {
            var status = new CallExpressionNode(new MemberAccessExpressionNode(activity, new IdentifierNode("SetStatus")),
                new ExpressionNode[]
                {
                    new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("ActivityStatusCode")), new IdentifierNode("Error")),
                    new MemberAccessExpressionNode(exception, new IdentifierNode("Message"))
                });
            var tag = new CallExpressionNode(new MemberAccessExpressionNode(activity, new IdentifierNode("SetTag")),
                new ExpressionNode[] { new LiteralExpressionNode("exception.stacktrace", LiteralKind.String),
                    new CallExpressionNode(new MemberAccessExpressionNode(exception, new IdentifierNode("ToString"))) });
            catchStatements.Add(BuildNotNullGuard(activityName, new ExpressionStatementNode(status), new ExpressionStatementNode(tag)));
            finallyStatements.Add(BuildNotNullGuard(activityName,
                new ExpressionStatementNode(new CallExpressionNode(new MemberAccessExpressionNode(activity, new IdentifierNode("Dispose"))))));
        }
        catchStatements.Add(new ThrowStatementNode(null));
        statements.Add(new TryCatchStatementNode(
            new BlockNode(tryStatements.ToImmutableList()),
            new[] { new CatchClauseNode(new BlockNode(catchStatements.ToImmutableList()), BuildSimpleType("Exception"),
                _options.GenerateTraces ? new IdentifierNode(exceptionName) : null) }.ToImmutableList(),
            new BlockNode(finallyStatements.ToImmutableList())));
        return new MethodDeclarationNode(name, returnType, parameters, new BlockNode(statements.ToImmutableList()),
            isAsync: true, accessModifier: AccessModifier.Public,
            documentation: _options.GenerateInterfaces ? null : BuildOperationSummary(operation),
            useInheritDoc: _options.GenerateInterfaces)
        {
            RemarksDocumentation = _options.GenerateInterfaces ? null : GetOperationRemarks(operation),
            ReturnsDocumentation = _options.GenerateInterfaces ? null : withResponse ? MetadataReturnDocumentation : GetOperationReturns(response)
        };
    }

    // Приватные вспомогательные методы для IR операций
    
    /// <summary>Allocates schema parameters around generated request and cancellation arguments.</summary>
    /// <param name="operation">The operation whose source parameter names are made unique.</param>
    /// <returns>The operation with unchanged wire names and collision-free source identifiers.</returns>
    private IrOperation ResolveMethodParameterCollisions(IrOperation operation)
    {
        var usedNames = new HashSet<string>(["request", "cancellationToken"], StringComparer.Ordinal);
        if (_options.DetailedValidation)
            usedNames.Add(RuleClass(operation));
        IrParameter Resolve(IrParameter parameter)
        {
            var name = CSharpIdentifier.Escape(parameter.Name);
            while (!usedNames.Add(name.TrimStart('@')))
                name += "_";
            return new IrParameter(parameter) { Name = name, OriginalName = parameter.OriginalName };
        }

        return new IrOperation(operation)
        {
            PathParameters = operation.PathParameters.Select(Resolve).ToArray(),
            QueryParameters = operation.QueryParameters.Select(Resolve).ToArray(),
            HeaderParameters = operation.HeaderParameters
                .Where(header => header.IsRequired || !_options.TransportManagedHeaders.Contains(header.OriginalName, StringComparer.OrdinalIgnoreCase))
                .Select(Resolve).ToArray()
        };
    }

    /// <summary>Builds method parameters without duplicating nullable wrappers.</summary>
    /// <param name="operation">The normalized HTTP operation.</param>
    /// <returns>The ordered parameters and cancellation token.</returns>
    private IReadOnlyList<ParameterDeclarationNode> BuildMethodParameters(IrOperation operation)
    {
        var parameters = new List<ParameterDeclarationNode>();
        
        // Path parameters
        foreach (var param in operation.PathParameters)
        {
            var type = BuildType(param.Type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode(param.Name),
                type: type,
                isRequired: true,
                documentation: BuildParameterDocumentation(param.Description, $"Path parameter {param.OriginalName}.")));
        }

        // Query parameters
        foreach (var param in operation.QueryParameters)
        {
            var type = BuildType(param.Type);
            // В C# опциональные параметры делаются через nullable или default значения
            var nullableType = param.IsRequired || type is NullableTypeNode ? type : new NullableTypeNode(type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode(param.Name),
                type: nullableType,
                isRequired: param.IsRequired,
                documentation: BuildParameterDocumentation(param.Description, $"Query parameter {param.OriginalName}.")));
        }

        // Header parameters
        foreach (var param in operation.HeaderParameters)
        {
            var type = BuildType(param.Type);
            var nullableType = param.IsRequired || type is NullableTypeNode ? type : new NullableTypeNode(type);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode(param.Name),
                type: nullableType,
                isRequired: param.IsRequired,
                documentation: BuildParameterDocumentation(param.Description, $"HTTP header {param.OriginalName}.")));
        }

        // Request body
        if (operation.RequestBody != null)
        {
            var bodyType = BuildType(operation.RequestBody.Type);
            // Логика проверки required свойств теперь на уровне IR
            // IrRequestBody.IsRequired уже учитывает наличие required свойств в модели
            var nullableType = operation.RequestBody.IsRequired || bodyType is NullableTypeNode
                ? bodyType
                : new NullableTypeNode(bodyType);
            parameters.Add(new ParameterDeclarationNode(
                name: new IdentifierNode("request"),
                type: nullableType,
                isRequired: operation.RequestBody.IsRequired,
                documentation: BuildParameterDocumentation(operation.RequestBody.Description, "The request body.")));
        }
        
        // CancellationToken с default value
        var cancellationTokenType = new SimpleTypeNode(new IdentifierNode("CancellationToken"), isPrimitive: false);
        var defaultCancellationToken = new DefaultExpressionNode();
        parameters.Add(new ParameterDeclarationNode(
            name: new IdentifierNode("cancellationToken"),
            type: cancellationTokenType,
            isRequired: false,
            defaultValue: defaultCancellationToken,
            documentation: new CommentNode("A token to cancel the HTTP request.", CommentKind.Xml)));

        return parameters.ToImmutableList();
    }

    /// <summary>Documents a parameter using its description or its role on the wire.</summary>
    /// <param name="description">The OpenAPI description.</param>
    /// <param name="fallback">The parameter role if the schema omits its description.</param>
    /// <returns>Documentation for the actual emitted argument.</returns>
    private static CommentNode BuildParameterDocumentation(string? description, string fallback) =>
        new(string.IsNullOrWhiteSpace(description) ? fallback : description, CommentKind.Xml);
    
    /// <summary>Builds an HTTP implementation with allocated locals and typed transport boundaries.</summary>
    /// <param name="operation">The operation with unique C# parameter names.</param>
    /// <param name="withResponse">Whether to keep the actual status and response headers.</param>
    /// <returns>The complete asynchronous request implementation.</returns>
    /// <exception cref="NotSupportedException">The declared header style, body schema or media type cannot be represented by this client.</exception>
    private BlockNode? BuildMethodBody(IrOperation operation, bool withResponse)
    {
        // Reserve wire parameters before allocating body locals. Otherwise a parameter named url
        // could collide with the local holding the resolved URI and produce an invalid method.
        var parameterNames = operation.PathParameters
            .Concat(operation.QueryParameters)
            .Concat(operation.HeaderParameters)
            .Select(parameter => parameter.Name.TrimStart('@'))
            .ToHashSet(StringComparer.Ordinal);

        parameterNames.UnionWith(["request", "cancellationToken"]);
        var localNames = new Dictionary<string, string>(StringComparer.Ordinal);
        string Local(string name)
        {
            if (localNames.TryGetValue(name, out var existing))
                return existing;
            var candidate = name;
            while (!parameterNames.Add(candidate))
                candidate += "_";
            localNames[name] = candidate;
            return candidate;
        }

        var statements = new List<StatementNode>
        {
            new ExpressionStatementNode(new CallExpressionNode(
                target: new MemberAccessExpressionNode(
                    @object: new IdentifierExpressionNode(new IdentifierNode("cancellationToken")),
                    member: new IdentifierNode("ThrowIfCancellationRequested"))))
        };

        statements.AddRange(_options.DetailedValidation
            ? BuildDetailedInputChecks(operation, Local)
            : BuildInputChecks(operation));
        if (_options.TransportDiagnostics)
            statements.Add(new ExpressionStatementNode(DiagnosticCall(Local, "Serializing")));
        var successResponses = GetSuccessResponses(operation);
        var successResponse = SelectSuccessResponse(successResponses);
        var streamResponse = !withResponse && IsStreamingResponse(successResponse);
        var successType = successResponse?.Type is { } responseType ? BuildType(responseType) : null;

        // Подсчитываем capacity для StringBuilder
        var estimatedCapacity = EstimateStringBuilderCapacity(operation);
        
        // 1. Строим URL через StringBuilder с предварительно рассчитанной capacity
        var capacityLiteral = new LiteralExpressionNode(estimatedCapacity.ToString(CultureInfo.InvariantCulture), LiteralKind.Number);
        var urlBuilderVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("urlBuilder")),
            type: new SimpleTypeNode(new IdentifierNode("StringBuilder"), isPrimitive: false),
            initializer: new CallExpressionNode(
                target: new IdentifierExpressionNode(new IdentifierNode("StringBuilder")),
                arguments: new ExpressionNode[] { capacityLiteral }.ToImmutableList(),
                isNewExpression: true));
        statements.Add(urlBuilderVar);
        
        var appendMethod = new MemberAccessExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode(Local("urlBuilder"))), new IdentifierNode("Append"));
        foreach (var component in BuildHttpPath(operation))
            statements.Add(new ExpressionStatementNode(new CallExpressionNode(appendMethod, [component])));

        // Preserve original query names and the declared array expansion.
        if (operation.QueryParameters.Count > 0)
        {
            var queryPartsType = new GenericTypeNode(
                new IdentifierNode("List"),
                new TypeNode[] { new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true) }.ToImmutableList());
            var queryPartsDecl = new VariableDeclarationStatementNode(
                name: new IdentifierNode(Local("queryParts")),
                type: queryPartsType,
                initializer: new CallExpressionNode(
                    target: new IdentifierExpressionNode(new IdentifierNode("List")),
                    arguments: ImmutableList<ExpressionNode>.Empty,
                    isNewExpression: true,
                    genericTypeArgument: new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true)));
            statements.Add(queryPartsDecl);

            var queryPartsAdd = new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode(Local("queryParts"))),
                member: new IdentifierNode("Add"));

            foreach (var queryParam in operation.QueryParameters)
            {
                var unwrappedType = UnwrapNullableOrOptional(queryParam.Type);
                var arrayDelimiter = unwrappedType is IrArrayType ? GetQueryArrayDelimiter(queryParam) : null;

                if (unwrappedType is IrArrayType && arrayDelimiter is null)
                {
                    var itemVar = new IdentifierNode(Local("item"));
                    var itemExpr = new IdentifierExpressionNode(itemVar);

                    var itemPair = new BinaryExpressionNode(
                        // Ключ в URL — исходное «проводное» имя параметра (Paging.Offset), не sanitized
                        // идентификатор метода (Paging_Offset): иначе ASP.NET model binding не находит его.
                        left: new LiteralExpressionNode($"{Uri.EscapeDataString(queryParam.OriginalName)}=", LiteralKind.String),
                        @operator: BinaryOperator.Add,
                        right: BuildQueryValueExpression(itemExpr));

                    var addItemStatement = new ExpressionStatementNode(new CallExpressionNode(
                        target: queryPartsAdd,
                        arguments: new[] { (ExpressionNode)itemPair }.ToImmutableList()));

                    var foreachStatement = new ForEachStatementNode(
                        variable: itemVar,
                        collection: new IdentifierExpressionNode(new IdentifierNode(queryParam.Name)),
                        body: new BlockNode(new StatementNode[] { addItemStatement }.ToImmutableList()));

                    statements.Add(queryParam.IsRequired && queryParam.Type is not (IrNullableType or IrOptionalType)
                        ? foreachStatement
                        : BuildNotNullGuard(queryParam.Name, foreachStatement));
                }
                else
                {
                    var paramExpr = new IdentifierExpressionNode(new IdentifierNode(queryParam.Name));

                    var pair = new BinaryExpressionNode(
                        // Ключ в URL — исходное «проводное» имя параметра (Paging.Offset), не sanitized
                        // идентификатор метода (Paging_Offset): иначе ASP.NET model binding не находит его.
                        left: new LiteralExpressionNode($"{Uri.EscapeDataString(queryParam.OriginalName)}=", LiteralKind.String),
                        @operator: BinaryOperator.Add,
                        right: arrayDelimiter is null
                            ? BuildQueryValueExpression(paramExpr)
                            : BuildJoinedParameterExpression(paramExpr, arrayDelimiter, escape: true));

                    var addStatement = new ExpressionStatementNode(new CallExpressionNode(
                        target: queryPartsAdd,
                        arguments: new[] { (ExpressionNode)pair }.ToImmutableList()));

                    statements.Add(queryParam.IsRequired
                        ? addStatement
                        : BuildNotNullGuard(queryParam.Name, addStatement));
                }
            }

            var queryPartsCountCheck = new BinaryExpressionNode(
                left: new MemberAccessExpressionNode(
                    @object: new IdentifierExpressionNode(new IdentifierNode(Local("queryParts"))),
                    member: new IdentifierNode("Count")),
                @operator: BinaryOperator.GreaterThan,
                right: new LiteralExpressionNode("0", LiteralKind.Number));

            var appendQuestionMark = new ExpressionStatementNode(new CallExpressionNode(
                target: appendMethod,
                arguments: new ExpressionNode[] { new LiteralExpressionNode("?", LiteralKind.String) }.ToImmutableList()));

            var joinCall = new CallExpressionNode(
                target: new MemberAccessExpressionNode(
                    @object: new IdentifierExpressionNode(new IdentifierNode("string")),
                    member: new IdentifierNode("Join")),
                arguments: new ExpressionNode[]
                {
                    new LiteralExpressionNode("&", LiteralKind.String),
                    new IdentifierExpressionNode(new IdentifierNode(Local("queryParts")))
                }.ToImmutableList());

            var appendJoined = new ExpressionStatementNode(new CallExpressionNode(
                target: appendMethod,
                arguments: new[] { (ExpressionNode)joinCall }.ToImmutableList()));

            statements.Add(new IfStatementNode(
                condition: queryPartsCountCheck,
                thenBlock: new BlockNode(new StatementNode[] { appendQuestionMark, appendJoined }.ToImmutableList())));
        }
        
        // Получаем финальный URL: urlBuilder.ToString()
        var urlBuilderToString = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("urlBuilder"))),
            member: new IdentifierNode("ToString"));
        var urlStringVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("url")),
            type: new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
            initializer: new CallExpressionNode(
                target: urlBuilderToString,
                arguments: ImmutableList<ExpressionNode>.Empty));
        statements.Add(urlStringVar);
        
        // 2-5. Создаем HttpRequestMessage и отправляем запрос через HttpClient.SendAsync с using
        // Используем HttpMethod.Get, HttpMethod.Post и т.д. вместо new HttpMethod("GET")
        var httpMethodName = GetHttpMethodPropertyName(operation.HttpMethod);
        var httpMethodStaticProperty = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode("HttpMethod")),
            member: new IdentifierNode(httpMethodName));
        
        var requestMessageType = new IdentifierExpressionNode(new IdentifierNode("HttpRequestMessage"));
        var urlExpr = new IdentifierExpressionNode(new IdentifierNode(Local("url")));
        ExpressionNode requestTarget = operation.PathParameters.Count == 0 ? urlExpr :
            new CallExpressionNode(new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("HttpWireValueFormatter")), new IdentifierNode("CheckPath")),
                [urlExpr]);
        var requestMessageCtorArgs = new ExpressionNode[] { httpMethodStaticProperty, requestTarget };
        var requestMessageCtor = new CallExpressionNode(
            target: requestMessageType,
            arguments: requestMessageCtorArgs.ToImmutableList(),
            isNewExpression: true);
        
        var requestMessageVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("requestMessage")),
            type: new SimpleTypeNode(new IdentifierNode("HttpRequestMessage"), isPrimitive: false),
            initializer: requestMessageCtor);
        
        // Создаем блок для using statement requestMessage
        var requestMessageUsingBodyStatements = new List<StatementNode>();
        
        // Advertise the selected response representations and documented JSON errors for streaming calls.
        var requestMessageHeaders = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("requestMessage"))),
            member: new IdentifierNode("Headers"));
        var acceptHeader = new MemberAccessExpressionNode(
            @object: requestMessageHeaders,
            member: new IdentifierNode("Accept"));
        var acceptAdd = new MemberAccessExpressionNode(
            @object: acceptHeader,
            member: new IdentifierNode("Add"));
        var successMedia = successResponses.Where(response => response.Type is not null)
            .SelectMany(response => response.ContentTypes.DefaultIfEmpty("application/json"));
        var metadataMedia = withResponse || streamResponse ? MetadataRepresentations(operation)
            .Where(representation => representation.Type is not null)
            .Select(representation => representation.MediaType!)
            : [];
        var responseMedia = withResponse
            ? metadataMedia.Concat(successResponses.Where(IsStreamingResponse).SelectMany(response => response.ContentTypes))
            : successMedia.Concat(metadataMedia);
        responseMedia = responseMedia.Distinct(StringComparer.OrdinalIgnoreCase).DefaultIfEmpty("application/json");
        foreach (var media in responseMedia)
        {
            var acceptMedia = new CallExpressionNode(
                target: new IdentifierExpressionNode(new IdentifierNode("MediaTypeWithQualityHeaderValue")),
                arguments: new ExpressionNode[] { new LiteralExpressionNode(media, LiteralKind.String) }.ToImmutableList(),
                isNewExpression: true);
            requestMessageUsingBodyStatements.Add(new ExpressionStatementNode(new CallExpressionNode(
                target: acceptAdd,
                arguments: new[] { acceptMedia }.ToImmutableList())));
        }

        foreach (var parameter in operation.HeaderParameters)
        {
            var addHeader = new MemberAccessExpressionNode(
                @object: requestMessageHeaders,
                member: new IdentifierNode("TryAddWithoutValidation"));
            var headerParameter = new IdentifierExpressionNode(new IdentifierNode(parameter.Name));
            ExpressionNode value = new CallExpressionNode(
                target: new MemberAccessExpressionNode(
                    @object: new IdentifierExpressionNode(new IdentifierNode("HttpWireValueFormatter")),
                    member: new IdentifierNode("Format")),
                arguments: new ExpressionNode[] { headerParameter }.ToImmutableList());
            if (UnwrapNullableOrOptional(parameter.Type) is IrArrayType)
            {
                if (parameter.Style is not (null or IrParameterStyle.Simple))
                    throw new NotSupportedException($"C# header array '{parameter.OriginalName}' requires simple style.");

                value = BuildJoinedParameterExpression(headerParameter, ",", escape: false);
            }
            var addHeaderCall = new CallExpressionNode(
                target: addHeader,
                arguments: [new LiteralExpressionNode(parameter.OriginalName, LiteralKind.String), value]);
            var failure = _options.DetailedValidation
                ? new ThrowStatementNode(ValidationCall(Local, "InvalidHeader", [ValidationString(parameter.OriginalName)]))
                : new ThrowStatementNode(new CallExpressionNode(
                    new IdentifierExpressionNode(new IdentifierNode("ArgumentException")),
                    [new LiteralExpressionNode("HTTP request header could not be added.", LiteralKind.String),
                        new LiteralExpressionNode(parameter.Name, LiteralKind.String)], isNewExpression: true));
            var add = new IfStatementNode(
                new BinaryExpressionNode(addHeaderCall, BinaryOperator.Equal, new LiteralExpressionNode("false", LiteralKind.Boolean)),
                new BlockNode([failure]));
            requestMessageUsingBodyStatements.Add(parameter.IsRequired ? add : BuildNotNullGuard(parameter.Name, add));
        }

        // Add the request content using the media type declared by the operation.
        if (operation.RequestBody != null)
        {
            var requestContentStatements = new List<StatementNode>();
            var requestBodyParam = new IdentifierExpressionNode(new IdentifierNode("request"));
            var requestMessageContent = new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode(Local("requestMessage"))),
                member: new IdentifierNode("Content"));

            if (operation.RequestBody.IsMultipartFormData || operation.RequestBody.IsFormUrlEncoded)
            {
                var multipart = operation.RequestBody.IsMultipartFormData;
                var factory = new MemberAccessExpressionNode(
                    new IdentifierExpressionNode(new IdentifierNode(multipart ? "MultipartFormDataContentFactory" : "HttpWireValueFormatter")),
                    new IdentifierNode(multipart ? "Create" : "Form"));
                var content = new CallExpressionNode(factory, [requestBodyParam]);
                requestContentStatements.Add(new ExpressionStatementNode(
                    new BinaryExpressionNode(requestMessageContent, BinaryOperator.Assign, content)));
            }
            else if (operation.RequestBody.ContentType is { } rawType &&
                     rawType.Split(';', 2)[0].Trim().ToLowerInvariant() is "text/plain" or "application/octet-stream")
            {
                var media = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(rawType);
                var binary = string.Equals(media.MediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase);
                var type = UnwrapNullableOrOptional(operation.RequestBody.Type);
                var supported = binary
                    ? type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray }
                    : IsEnumReference(type) || type is IrPrimitiveType
                        { PrimitiveKind: not (IrPrimitiveKind.File or IrPrimitiveKind.Void or IrPrimitiveKind.Any or IrPrimitiveKind.Null) };
                if (!supported)
                    throw new NotSupportedException($"C# operation '{operation.MethodName}' has an incompatible request schema for '{rawType}'.");

                if (operation.RequestBody.IsRequired && BuildType(operation.RequestBody.Type) is NullableTypeNode)
                    requestContentStatements.Add(new ExpressionStatementNode(new CallExpressionNode(
                        new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("ArgumentNullException")),
                            new IdentifierNode("ThrowIfNull")), [requestBodyParam])));
                ExpressionNode content;
                if (binary)
                {
                    content = new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("ByteArrayContent")),
                        [requestBodyParam], isNewExpression: true);
                }
                else
                {
                    var format = new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("HttpWireValueFormatter")),
                        new IdentifierNode("Format"));
                    var encoding = new IdentifierExpressionNode(new IdentifierNode("Encoding"));
                    ExpressionNode charset = media.CharSet is { } name
                        ? new CallExpressionNode(new MemberAccessExpressionNode(encoding, new IdentifierNode("GetEncoding")),
                            [new LiteralExpressionNode(name.Trim('"'), LiteralKind.String)])
                        : new MemberAccessExpressionNode(encoding, new IdentifierNode("UTF8"));
                    content = new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode("StringContent")),
                        [new CallExpressionNode(format, [requestBodyParam]), charset, new LiteralExpressionNode("text/plain", LiteralKind.String)],
                        isNewExpression: true);
                }
                requestContentStatements.Add(new ExpressionStatementNode(
                    new BinaryExpressionNode(requestMessageContent, BinaryOperator.Assign, content)));
                if (binary || media.Parameters.Count > 0)
                {
                    var headers = new MemberAccessExpressionNode(requestMessageContent, new IdentifierNode("Headers"));
                    var header = new MemberAccessExpressionNode(headers, new IdentifierNode("ContentType"));
                    var parse = new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("MediaTypeHeaderValue")),
                        new IdentifierNode("Parse"));
                    requestContentStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(header, BinaryOperator.Assign,
                        new CallExpressionNode(parse, [new LiteralExpressionNode(rawType, LiteralKind.String)]))));
                }
            }
            else
            {
                var contentType = operation.RequestBody.ContentType;
                if (contentType is not null && !IsJsonMediaType(contentType))
                    throw new NotSupportedException($"C# operation '{operation.MethodName}' has unsupported request media type '{contentType}'.");

                ExpressionNode mediaType = string.IsNullOrEmpty(contentType) ||
                    contentType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                    ? new CastExpressionNode(
                        new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("MediaTypeHeaderValue"), isPrimitive: false)),
                        new LiteralExpressionNode(null, LiteralKind.Null))
                    : new CallExpressionNode(
                        new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("MediaTypeHeaderValue")),
                            new IdentifierNode("Parse")),
                        [new LiteralExpressionNode(contentType, LiteralKind.String)]);

                // JsonContent defers serialization until the token-aware HTTP content write.
                var jsonContent = new CallExpressionNode(
                    target: new MemberAccessExpressionNode(
                        @object: new IdentifierExpressionNode(new IdentifierNode("JsonContent")),
                        member: new IdentifierNode("Create")),
                    arguments: new ExpressionNode[]
                    {
                        requestBodyParam,
                        mediaType,
                        new MemberAccessExpressionNode(
                            new IdentifierExpressionNode(new IdentifierNode("JsonSerializerOptions")),
                            new IdentifierNode("Default"))
                    }.ToImmutableList());
                var contentAssign = new BinaryExpressionNode(
                    left: requestMessageContent,
                    @operator: BinaryOperator.Assign,
                    right: jsonContent);
                requestContentStatements.Add(new ExpressionStatementNode(contentAssign));
            }
            if (operation.RequestBody.IsRequired)
                requestMessageUsingBodyStatements.AddRange(requestContentStatements);
            else
                requestMessageUsingBodyStatements.Add(new IfStatementNode(
                    new BinaryExpressionNode(requestBodyParam, BinaryOperator.NotEqual, new LiteralExpressionNode(null, LiteralKind.Null)),
                    new BlockNode(requestContentStatements.ToImmutableList())));
        }

        if (_options.TransportDiagnostics)
            requestMessageUsingBodyStatements.Add(new ExpressionStatementNode(DiagnosticCall(Local, "Sending",
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this")), new IdentifierNode("_httpClient")),
                new IdentifierExpressionNode(new IdentifierNode(Local("requestMessage"))))));

        if (withResponse)
        {
            requestMessageUsingBodyStatements.AddRange(BuildMetadataSend(operation, successResponse, Local));
            return WithTransportDiagnostics(operation, Local, BuildRequestBlock(statements, requestMessageVar, requestMessageUsingBodyStatements));
        }

        if (streamResponse)
        {
            var send = new CallExpressionNode(
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("this._httpClient")), new IdentifierNode("SendAsync")),
                [
                    new IdentifierExpressionNode(new IdentifierNode(Local("requestMessage"))),
                    new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("HttpCompletionOption")), new IdentifierNode("ResponseHeadersRead")),
                    new IdentifierExpressionNode(new IdentifierNode("cancellationToken")),
                ]);
            ExpressionNode streamed = new AwaitExpressionNode(send);
            if (_options.TransportDiagnostics)
                streamed = DiagnosticCall(Local, "Received", streamed);
            requestMessageUsingBodyStatements.Add(new ReturnStatementNode(ValidateResponseHeaders(operation)
                ? ValidationCall(Local, "CheckedResponse", [streamed]) : streamed));
            return WithTransportDiagnostics(operation, Local, BuildRequestBlock(statements, requestMessageVar, requestMessageUsingBodyStatements));
        }

        // Извлекаем данные из requestMessage для ApiException (до отправки запроса, чтобы были доступны в блоках обработки ошибок)
        var requestUriAccess = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("requestMessage"))),
            member: new IdentifierNode("RequestUri"));
        var requestUriVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("requestUri")),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("Uri"), isPrimitive: false)),
            initializer: requestUriAccess);
        requestMessageUsingBodyStatements.Add(requestUriVar);
        
        var requestMethodAccess = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("requestMessage"))),
            member: new IdentifierNode("Method"));
        var requestMethodVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("httpMethod")),
            type: new SimpleTypeNode(new IdentifierNode("HttpMethod"), isPrimitive: false),
            initializer: requestMethodAccess);
        requestMessageUsingBodyStatements.Add(requestMethodVar);
        
        // 5. Отправляем запрос через HttpClient.SendAsync
        var httpClientField = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode("this")),
            member: new IdentifierNode("_httpClient"));
        var sendAsyncMethod = new MemberAccessExpressionNode(
            @object: httpClientField,
            member: new IdentifierNode("SendAsync"));
        var cancellationTokenParam = new IdentifierExpressionNode(new IdentifierNode("cancellationToken"));
        var requestMessageExpr = new IdentifierExpressionNode(new IdentifierNode(Local("requestMessage")));
        var sendAsyncCall = new CallExpressionNode(
            target: sendAsyncMethod,
            arguments: new[] { requestMessageExpr, cancellationTokenParam }.ToImmutableList());
        ExpressionNode awaitSend = new AwaitExpressionNode(sendAsyncCall);
        if (_options.TransportDiagnostics)
            awaitSend = DiagnosticCall(Local, "Received", awaitSend);
        
        // Создаем блок для вложенного using statement (responseMessage внутри requestMessage)
        // Сначала создаем переменную responseMessage
        var responseMessageVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("responseMessage")),
            type: new SimpleTypeNode(new IdentifierNode("HttpResponseMessage"), isPrimitive: false),
            initializer: ValidateResponseHeaders(operation) ? ValidationCall(Local, "CheckedResponse", [awaitSend]) : awaitSend);
        
        var responseMessageUsingBodyStatements = new List<StatementNode>();
        
        // ReadAsStringAsync (переименовано content -> responseContent)
        var responseMessageContentAccess = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("responseMessage"))),
            member: new IdentifierNode("Content"));
        var readAsString = new MemberAccessExpressionNode(
            @object: responseMessageContentAccess,
            member: new IdentifierNode("ReadAsStringAsync"));
        var cancellationTokenParamForRead = new IdentifierExpressionNode(new IdentifierNode("cancellationToken"));
        var readAsStringCall = new CallExpressionNode(
            target: readAsString,
            arguments: new[] { cancellationTokenParamForRead }.ToImmutableList());
        var awaitRead = new AwaitExpressionNode(readAsStringCall);
        
        var responseContentVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("responseContent")),
            type: new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
            initializer: awaitRead);
        responseMessageUsingBodyStatements.Add(responseContentVar);
        if (_options.TransportDiagnostics)
            responseMessageUsingBodyStatements.Add(new ExpressionStatementNode(DiagnosticCall(Local, "Processing")));
        
        // Извлекаем данные из responseMessage для ApiException
        var statusCodeAccess = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("responseMessage"))),
            member: new IdentifierNode("StatusCode"));
        var statusCodeVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("statusCode")),
            type: new SimpleTypeNode(new IdentifierNode("HttpStatusCode"), isPrimitive: false),
            initializer: statusCodeAccess);
        responseMessageUsingBodyStatements.Add(statusCodeVar);
        
        var reasonPhraseAccess = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("responseMessage"))),
            member: new IdentifierNode("ReasonPhrase"));
        var reasonPhraseVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("reasonPhrase")),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true)),
            initializer: reasonPhraseAccess);
        responseMessageUsingBodyStatements.Add(reasonPhraseVar);
        
        var versionAccess = new MemberAccessExpressionNode(
            @object: new IdentifierExpressionNode(new IdentifierNode(Local("responseMessage"))),
            member: new IdentifierNode("Version"));
        var versionVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("version")),
            type: new SimpleTypeNode(new IdentifierNode("Version"), isPrimitive: false),
            initializer: versionAccess);
        responseMessageUsingBodyStatements.Add(versionVar);
        
        // Используем CastExpressionNode вместо metadata
        var statusCodeExpr = new IdentifierExpressionNode(new IdentifierNode(Local("statusCode")));
        var intType = new SimpleTypeNode(new IdentifierNode("int"), isPrimitive: true);
        var castExpr = new CastExpressionNode(
            targetType: intType,
            expression: statusCodeExpr);
        var intStatusCodeVar = new VariableDeclarationStatementNode(
            name: new IdentifierNode(Local("statusCodeInt")),
            type: intType,
            initializer: castExpr);
        responseMessageUsingBodyStatements.Add(intStatusCodeVar);
        
        var isSuccess = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode(Local("statusCodeInt"))),
            @operator: BinaryOperator.GreaterThanOrEqual,
            right: new LiteralExpressionNode("200", LiteralKind.Number));
        var isSuccessAnd = new BinaryExpressionNode(
            left: isSuccess,
            @operator: BinaryOperator.LogicalAnd,
            right: new BinaryExpressionNode(
                left: new IdentifierExpressionNode(new IdentifierNode(Local("statusCodeInt"))),
                @operator: BinaryOperator.LessThan,
                right: new LiteralExpressionNode("300", LiteralKind.Number)));
        
        // If statement для обработки success/error
        var ifStatements = new List<StatementNode>();
        var elseStatements = new List<StatementNode>();

        // A bodyless status takes precedence over a text or JSON decoder selected for a different success.
        if (successType is not null && BuildBodylessSuccessCondition(successResponses, intStatusCodeVar.Name) is { } bodyless)
            ifStatements.Add(new IfStatementNode(bodyless, new BlockNode([
                new ReturnStatementNode(new DefaultExpressionNode(suppressNullableWarning: true))
            ])));
        if (_options.TransportDiagnostics && successType != null)
            ifStatements.Add(new ExpressionStatementNode(DiagnosticCall(Local, "Validating")));
        
        // Keep text scalar decoding and JSON validation on the same typed path.
        var hasText = MetadataRepresentations(operation).Any(entry => entry.Type is not null &&
            (entry.Status == -2 || entry.Status is >= 200 and < 300) && entry.MediaType == "text/plain");
        if (hasText && successResponse?.Type is { } scalar)
        {
            var content = new IdentifierExpressionNode(new IdentifierNode(Local("responseContent")));
            var normalize = new CallExpressionNode(new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("HttpWireValueFormatter")), new IdentifierNode("NormalizeResponse")),
                [content, new IdentifierExpressionNode(new IdentifierNode(Local("responseMessage"))), ValidationType(scalar)]);
            ifStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(content, BinaryOperator.Assign, normalize)));
        }
        if (_options.DetailedValidation && successResponse?.Type is { } detailedType)
        {
            var status = new IdentifierExpressionNode(new IdentifierNode(Local("statusCodeInt")));
            var required = BuildRequiredSuccessBodyCondition(successResponses, status);
            ifStatements.Add(new ReturnStatementNode(ValidationCall(Local, "Read", [
                new IdentifierExpressionNode(new IdentifierNode(Local("responseContent"))),
                status,
                required ?? new LiteralExpressionNode(false, LiteralKind.Boolean),
                new IdentifierExpressionNode(new IdentifierNode("cancellationToken")),
                RuleReference(operation, "SuccessBody")
            ], detailedType is IrOptionalType && successType is not NullableTypeNode
                ? new NullableTypeNode(successType!)
                : successType)));
        }
        else if (successType != null)
        {
            var emptySuccessStatements = new List<StatementNode>();
            var statusCodeInt = new IdentifierExpressionNode(new IdentifierNode(Local("statusCodeInt")));
            var requiredBodyStatus = BuildRequiredSuccessBodyCondition(successResponses, statusCodeInt);
            if (requiredBodyStatus is not null)
            {
                var missingBody = _options.RequireSuccessResponseBody
                    ? "Successful response body is required"
                    : "Accepted response body is required";
                emptySuccessStatements.Add(new IfStatementNode(
                    condition: requiredBodyStatus,
                    thenBlock: new BlockNode([BuildInvalidSuccessBodyThrow(Local, missingBody)]),
                    elseBlock: null));
            }

            // A declared bodyless response can share the endpoint with a typed success.
            emptySuccessStatements.Add(new ReturnStatementNode(new DefaultExpressionNode(suppressNullableWarning: true)));
            ifStatements.Add(new IfStatementNode(
                condition: BuildResponseContentIsEmptyExpression(Local("responseContent")),
                thenBlock: new BlockNode(emptySuccessStatements.ToImmutableList()),
                elseBlock: null));

            var deserializeAccess = new MemberAccessExpressionNode(
                @object: responseMessageContentAccess,
                member: new IdentifierNode("ReadFromJsonAsync"));
            var serializerOptions = new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("JsonSerializerOptions")),
                new IdentifierNode("Default"));
            var deserializeCall = new CallExpressionNode(
                target: deserializeAccess,
                arguments: new ExpressionNode[] { serializerOptions, cancellationTokenParam }.ToImmutableList(),
                genericTypeArgument: successType);
            
            var nullableSuccessType = successType is NullableTypeNode ? successType : new NullableTypeNode(successType);
            var responseVar = new VariableDeclarationStatementNode(
                name: new IdentifierNode(Local("response")),
                type: nullableSuccessType,
                initializer: hasText
                    ? new CallExpressionNode(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("JsonSerializer")),
                            new IdentifierNode("Deserialize")),
                        [new IdentifierExpressionNode(new IdentifierNode(Local("responseContent"))), serializerOptions],
                        genericTypeArgument: successType)
                    : new AwaitExpressionNode(deserializeCall));

            var readBodyStatements = new List<StatementNode>();
            if (_options.TransportDiagnostics)
                readBodyStatements.Add(new ExpressionStatementNode(DiagnosticCall(Local, "Decoding")));
            readBodyStatements.Add(responseVar);
            if (_options.TransportDiagnostics)
                readBodyStatements.Add(new ExpressionStatementNode(DiagnosticCall(Local, "Validating")));
            var responseExpr = new IdentifierExpressionNode(new IdentifierNode(Local("response")));
            var schemaType = successResponse?.Type is IrOptionalType optional ? optional.InnerType : successResponse?.Type;
            if (schemaType is not (IrNullableType or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null }))
            {
                readBodyStatements.Add(new IfStatementNode(
                    condition: new BinaryExpressionNode(responseExpr, BinaryOperator.Equal,
                        new LiteralExpressionNode("null", LiteralKind.Null)),
                    thenBlock: new BlockNode([BuildInvalidSuccessBodyThrow(Local, "Response deserialization returned null")])));
            }
            var properties = GetInspectableProperties(schemaType);
            readBodyStatements.AddRange(BuildResponseChecks(properties, schemaType, Local));
            readBodyStatements.Add(new ReturnStatementNode(new CastExpressionNode(successType, responseExpr)));
            ifStatements.Add(new TryCatchStatementNode(
                new BlockNode(readBodyStatements.ToImmutableList()),
                [BuildInvalidJsonCatch(properties, Local)]));
        }
        else
        {
            var nullReturn = new ReturnStatementNode(null);
            ifStatements.Add(nullReturn);
        }
        
        // Пустое тело на не-2xx статусе (напр. незадекларированный в swagger 401 гейта с пустым body):
        // десериализовать нечего — сразу кидаем ApiException с сырым (пустым) телом и статусом, а не
        // JsonException из-за парсинга пустой строки в error type.
        elseStatements.Add(new IfStatementNode(
            condition: BuildResponseContentIsEmptyExpression(Local("responseContent")),
            thenBlock: new BlockNode(new StatementNode[]
            {
                new ThrowStatementNode(BuildApiExceptionCall(
                    requestUri: new IdentifierExpressionNode(new IdentifierNode(Local("requestUri"))),
                    httpMethod: new IdentifierExpressionNode(new IdentifierNode(Local("httpMethod"))),
                    statusCode: new CastExpressionNode(
                        targetType: new SimpleTypeNode(new IdentifierNode("HttpStatusCode"), isPrimitive: false),
                        expression: new IdentifierExpressionNode(new IdentifierNode(Local("statusCodeInt")))),
                    reasonPhrase: new IdentifierExpressionNode(new IdentifierNode(Local("reasonPhrase"))),
                    version: new IdentifierExpressionNode(new IdentifierNode(Local("version"))),
                    content: new IdentifierExpressionNode(new IdentifierNode(Local("responseContent"))),
                    message: new LiteralExpressionNode("Unexpected status code", LiteralKind.String),
                    innerException: null))
            }.ToImmutableList()),
            elseBlock: null));

        // Error payloads can be JSON, text, or HTML. Preserve their raw content and HTTP status.
        elseStatements.Add(new ThrowStatementNode(BuildApiExceptionCall(
            requestUri: new IdentifierExpressionNode(new IdentifierNode(Local("requestUri"))),
            httpMethod: new IdentifierExpressionNode(new IdentifierNode(Local("httpMethod"))),
            statusCode: new IdentifierExpressionNode(new IdentifierNode(Local("statusCode"))),
            reasonPhrase: new IdentifierExpressionNode(new IdentifierNode(Local("reasonPhrase"))),
            version: new IdentifierExpressionNode(new IdentifierNode(Local("version"))),
            content: new IdentifierExpressionNode(new IdentifierNode(Local("responseContent"))),
            message: new LiteralExpressionNode("Unexpected status code", LiteralKind.String),
            innerException: null)));

        var thenBlock = new BlockNode(ifStatements.ToImmutableList());
        var elseBlock = _options.DetailedValidation
            ? new BlockNode([new ThrowStatementNode(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("ApiException")),
                [statusCodeExpr, ValidationString("Unexpected status code")], isNewExpression: true))])
            : new BlockNode(elseStatements.ToImmutableList());
        var ifStatement = new IfStatementNode(
            condition: isSuccessAnd,
            thenBlock: thenBlock,
            elseBlock: elseBlock);
        responseMessageUsingBodyStatements.Add(ifStatement);
        
        // Создаем using statement для responseMessage
        var responseMessageUsingBlock = new BlockNode(responseMessageUsingBodyStatements.ToImmutableList());
        // Используем metadata для указания, что это using с переменной
        var responseMessageUsingResource = new CallExpressionNode(
            target: new IdentifierExpressionNode(new IdentifierNode(Local("responseMessage"))),
            arguments: ImmutableList<ExpressionNode>.Empty,
            isUsingVariable: true,
            variableDeclaration: responseMessageVar);
        var responseMessageUsing = new UsingStatementNode(
            resource: responseMessageUsingResource,
            body: responseMessageUsingBlock);
        
        // Добавляем using для responseMessage в requestMessageUsingBodyStatements (который уже содержит объявления requestUri и httpMethod)
        requestMessageUsingBodyStatements.Add(responseMessageUsing);
        
        return WithTransportDiagnostics(operation, Local, BuildRequestBlock(statements, requestMessageVar, requestMessageUsingBodyStatements));
    }

    /// <summary>Completes request generation with a scope that disposes request content for both response modes.</summary>
    /// <param name="statements">The statements that construct the request URL.</param>
    /// <param name="requestMessageVar">The generated request message declaration.</param>
    /// <param name="requestMessageUsingBodyStatements">Statements that configure the request and await its response.</param>
    /// <returns>The complete method body.</returns>
    private static BlockNode BuildRequestBlock(List<StatementNode> statements,
        VariableDeclarationStatementNode requestMessageVar, List<StatementNode> requestMessageUsingBodyStatements)
    {
        var requestMessageUsingBlock = new BlockNode(requestMessageUsingBodyStatements.ToImmutableList());
        var requestMessageUsingResource = new CallExpressionNode(
            target: new IdentifierExpressionNode(requestMessageVar.Name),
            arguments: ImmutableList<ExpressionNode>.Empty,
            isUsingVariable: true,
            variableDeclaration: requestMessageVar);
        var requestMessageUsing = new UsingStatementNode(
            resource: requestMessageUsingResource,
            body: requestMessageUsingBlock);
        
        statements.Add(requestMessageUsing);
        
        return new BlockNode(statements.ToImmutableList());
    }
    
    /// <summary>
    /// Оценивает необходимую capacity для StringBuilder на основе длины URL и параметров
    /// </summary>
    private int EstimateStringBuilderCapacity(IrOperation operation)
    {
        var capacity = operation.Path.Length;
        
        // Добавляем место для path parameters
        foreach (var pathParam in operation.PathParameters)
        {
            var paramType = BuildType(pathParam.Type);
            if (paramType is SimpleTypeNode simple)
            {
                // Оценка длины для разных типов
                capacity += simple.Name.Name switch
                {
                    "int" => 8, // Максимальная длина int: -2147483648
                    "long" => 16, // Максимальная длина long: -9223372036854775808
                    "string" => 32, // Средняя оценка для строки
                    "bool" => 5, // "true" или "false"
                    "float" => 10,
                    "double" => 15,
                    "decimal" => 20,
                    _ => 16 // Дефолтная оценка
                };
            }
            else
            {
                capacity += 16; // Дефолтная оценка для сложных типов
            }
        }
        
        // Добавляем место для query parameters
        if (operation.QueryParameters.Count > 0)
        {
            capacity += 1; // "?"
            foreach (var queryParam in operation.QueryParameters)
            {
                capacity += queryParam.Name.Length + 1; // "name="
                var paramType = BuildType(queryParam.Type);
                if (paramType is SimpleTypeNode simple)
                {
                    capacity += simple.Name.Name switch
                    {
                        "int" => 8,
                        "long" => 16,
                        "string" => 32,
                        "bool" => 5,
                        "float" => 10,
                        "double" => 15,
                        "decimal" => 20,
                        _ => 16
                    };
                }
                else
                {
                    capacity += 16;
                }
                capacity += 1; // "&" между параметрами
            }
        }
        
        // Добавляем запас 20% для безопасности
        return (int)(capacity * 1.2);
    }
    
    /// <summary>
    /// Преобразует HTTP метод в имя статического свойства HttpMethod (Get, Post, Put и т.д.)
    /// </summary>
    private string GetHttpMethodPropertyName(string httpMethod)
    {
        return httpMethod.ToUpperInvariant() switch
        {
            "GET" => "Get",
            "POST" => "Post",
            "PUT" => "Put",
            "DELETE" => "Delete",
            "PATCH" => "Patch",
            "HEAD" => "Head",
            "OPTIONS" => "Options",
            "TRACE" => "Trace",
            _ => throw new NotSupportedException($"HTTP method {httpMethod} is not supported")
        };
    }
    
    /// <summary>
    /// Строит выражение <c>string.IsNullOrWhiteSpace(responseContent)</c> — общий guard пустого тела
    /// ответа (см. success/error-ветки <see cref="BuildMethodBody"/>).
    /// </summary>
    /// <param name="contentName">The allocated local containing the response text.</param>
    /// <returns>A check for an absent or whitespace-only response body.</returns>
    private static ExpressionNode BuildResponseContentIsEmptyExpression(string contentName)
    {
        return new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("string")),
                member: new IdentifierNode("IsNullOrWhiteSpace")),
            arguments: new ExpressionNode[]
            {
                new IdentifierExpressionNode(new IdentifierNode(contentName))
            }.ToImmutableList());
    }

    /// <summary>Skips decoding on bodyless successes before a text decoder can turn zero bytes into an empty string.</summary>
    /// <param name="responses">The success declarations of an operation with at least one typed body.</param>
    /// <param name="statusCode">The generated identifier for the numeric HTTP status.</param>
    /// <returns>The bodyless status predicate, or null when every declared success has a representation.</returns>
    private static ExpressionNode? BuildBodylessSuccessCondition(IReadOnlyList<IrResponse> responses, IdentifierNode statusCode)
    {
        var family = responses.FirstOrDefault(response => response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        var emptyFamily = family is { Type: null };
        var statuses = responses.Where(response => response != family && (response.Type is not null) == emptyFamily)
            .Select(response => response.StatusCode);
        if (family?.Type is not null)
            statuses = statuses.Concat(["204", "205"]);

        ExpressionNode? condition = null;
        foreach (var code in statuses.Distinct(StringComparer.Ordinal))
        {
            var matches = new BinaryExpressionNode(new IdentifierExpressionNode(statusCode),
                emptyFamily ? BinaryOperator.NotEqual : BinaryOperator.Equal, new LiteralExpressionNode(code, LiteralKind.Number));
            condition = condition is null ? matches :
                new BinaryExpressionNode(condition, emptyFamily ? BinaryOperator.LogicalAnd : BinaryOperator.LogicalOr, matches);
        }
        return condition;
    }

    /// <summary>Matches successful statuses with body contracts while respecting exact bodyless overrides.</summary>
    /// <param name="responses">The responses projected for the ordinary client.</param>
    /// <param name="statusCode">The generated local that holds the numeric HTTP status.</param>
    /// <returns>A condition evaluated inside the existing success branch, or null when no body is required.</returns>
    private ExpressionNode? BuildRequiredSuccessBodyCondition(IReadOnlyList<IrResponse> responses, ExpressionNode statusCode)
    {
        var wildcard = responses.FirstOrDefault(response => response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        if (!_options.RequireSuccessResponseBody)
        {
            // Typed acceptance receipts always require a body, including in permissive mode.
            var accepted = responses.FirstOrDefault(response => response.StatusCode == "202") ?? wildcard;
            return RequiresBody(accepted) ? Compare("202", BinaryOperator.Equal) : null;
        }

        var explicitStatuses = responses.Where(response =>
            !response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
        if (RequiresBody(wildcard))
        {
            var bodyless = explicitStatuses.Where(response => !RequiresBody(response))
                .Select(response => response.StatusCode).Concat(["204", "205"]).Distinct(StringComparer.Ordinal);
            return bodyless.Select(status => Compare(status, BinaryOperator.NotEqual))
                .Aggregate((left, right) => new BinaryExpressionNode(left, BinaryOperator.LogicalAnd, right));
        }

        ExpressionNode? required = null;
        foreach (var response in explicitStatuses.Where(RequiresBody))
        {
            var matches = Compare(response.StatusCode, BinaryOperator.Equal);
            required = required is null ? matches : new BinaryExpressionNode(required, BinaryOperator.LogicalOr, matches);
        }
        return required;

        ExpressionNode Compare(string status, BinaryOperator comparison) =>
            new BinaryExpressionNode(statusCode, comparison, new LiteralExpressionNode(status, LiteralKind.Number));
    }

    /// <summary>Determines whether an observed response must carry bytes under its selected declaration.</summary>
    /// <param name="response">An exact or family response declaration.</param>
    /// <returns>True when the contract declares a body, including a JSON value that may be null.</returns>
    private static bool RequiresBody(IrResponse? response) => response?.Type is not null and not IrOptionalType;

    /// <summary>Reports a successful response with invalid content without copying its payload into the error message.</summary>
    /// <param name="local">The method's allocated local names.</param>
    /// <param name="message">The constant error message for callers.</param>
    /// <param name="cause">The native parser error retained locally when diagnostics are enabled.</param>
    /// <returns>An API exception that preserves HTTP status and operation context.</returns>
    private ThrowStatementNode BuildInvalidSuccessBodyThrow(Func<string, string> local, string message, ExpressionNode? cause = null) => new(BuildApiExceptionCall(
        requestUri: new IdentifierExpressionNode(new IdentifierNode(local("requestUri"))),
        httpMethod: new IdentifierExpressionNode(new IdentifierNode(local("httpMethod"))),
        statusCode: new IdentifierExpressionNode(new IdentifierNode(local("statusCode"))),
        reasonPhrase: new IdentifierExpressionNode(new IdentifierNode(local("reasonPhrase"))),
        version: new IdentifierExpressionNode(new IdentifierNode(local("version"))),
        content: new LiteralExpressionNode("null", LiteralKind.Null),
        message: new LiteralExpressionNode(message, LiteralKind.String),
        innerException: cause));

    /// <summary>Resolves the JSON or streaming representations that share the generated C# response signature.</summary>
    /// <param name="operation">The operation whose successful responses are exposed by the client.</param>
    /// <returns>Successful statuses with their selected body types and media names.</returns>
    /// <exception cref="NotSupportedException">A typed status has no supported representation or has incompatible body types.</exception>
    private IReadOnlyList<IrResponse> GetSuccessResponses(IrOperation operation)
    {
        var result = new List<IrResponse>();
        foreach (var response in operation.Responses)
        {
            if (!response.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase) &&
                !(int.TryParse(response.StatusCode, out var code) && code is >= 200 and < 300))
            {
                continue;
            }

            if (operation.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || response.StatusCode is "204" or "205")
            {
                result.Add(new IrResponse(response) { Type = null, ContentTypes = [] });
                continue;
            }

            if (response.MediaTypes.Count == 0 || response.MediaTypes.All(media => media.Type is null))
            {
                result.Add(response);
                continue;
            }

            var typed = response.MediaTypes.Where(media => media.Type is not null).ToArray();
            var json = typed.Where(media => IsJsonMediaType(media.Name)).ToArray();
            if (json.Length == 0)
            {
                var text = typed.FirstOrDefault(media => NormalizeMetadataMediaType(media.Name) == "text/plain" &&
                    SupportedResponseType(media.Name, media.Type) is not null);
                if (text is not null)
                {
                    if (typed.Any(media => !AreCompatibleSuccessTypes(text.Type!, media.Type, text.InlineSchema, media.InlineSchema)))
                        throw new NotSupportedException($"C# operation '{operation.MethodName}' has incompatible media schemas for HTTP {response.StatusCode}. An explicit result union is required.");
                    result.Add(new IrResponse(response) { Type = text.Type, ContentTypes = ["text/plain"] });
                    continue;
                }
                if (typed.Any(media => !IsBinaryResponseType(media.Type)))
                    throw new NotSupportedException($"C# operation '{operation.MethodName}' has no supported JSON, scalar text or binary response for HTTP {response.StatusCode}.");

                result.Add(new IrResponse(response)
                {
                    Type = typed[0].Type,
                    ContentTypes = typed.Select(media => media.Name.Split(';', 2)[0].Trim()).ToArray()
                });
                continue;
            }

            var type = json[0].Type!;
            if (typed.Any(media => !AreCompatibleSuccessTypes(type, media.Type, json[0].InlineSchema, media.InlineSchema)))
            {
                throw new NotSupportedException(
                    $"C# operation '{operation.MethodName}' has incompatible media schemas for HTTP {response.StatusCode}. An explicit result union is required.");
            }

            result.Add(new IrResponse(response)
            {
                Type = type,
                ContentTypes = json.Select(media => media.Name.Split(';', 2)[0].Trim()).ToArray()
            });
        }

        return result;
    }

    /// <summary>Recognizes unencoded binary data, distinct from a JSON byte-array representation.</summary>
    /// <param name="type">The response representation's schema type.</param>
    /// <returns>Whether the schema describes raw bytes.</returns>
    private static bool IsBinaryResponseType(IrType? type) => type is not null && UnwrapNullableOrOptional(type) is
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.File or IrPrimitiveKind.ByteArray };

    /// <summary>Identifies a projected response that hands the unread HTTP body to the caller.</summary>
    /// <param name="response">The resolved response with its supported media names.</param>
    /// <returns>Whether the selected representation is raw binary over a non-JSON media type.</returns>
    private static bool IsStreamingResponse(IrResponse? response) => response is { ContentTypes.Count: > 0 }
        && IsBinaryResponseType(response.Type) && !response.ContentTypes.Any(media =>
            IsJsonMediaType(media) || NormalizeMetadataMediaType(media) == "text/plain" &&
            UnwrapNullableOrOptional(response.Type!) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.ByteArray });

    /// <summary>Recognizes a concrete JSON media type understood by the generated serializer.</summary>
    /// <param name="value">The declared media name, optionally followed by parameters.</param>
    /// <returns>Whether the media type can be used to read or send JSON.</returns>
    private static bool IsJsonMediaType(string value)
    {
        var name = value.Split(';', 2)[0].Trim();
        return !name.Contains('*') && (name.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || name.Equals("text/json", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Selects the shared body type from successful responses independently of schema order.</summary>
    /// <param name="responses">The operation's declared responses.</param>
    /// <returns>The first typed success response, or a bodyless success when no body is declared.</returns>
    /// <exception cref="NotSupportedException">Successful responses have incompatible result types.</exception>
    private static IrResponse? SelectSuccessResponse(IReadOnlyList<IrResponse> responses)
    {
        var typed = responses.Where(response => response.Type is not null).ToArray();
        var selected = typed.FirstOrDefault(response => response.StatusCode == "200") ?? typed.FirstOrDefault();
        var streaming = IsStreamingResponse(selected);
        if (selected is not null && typed.Any(response => IsStreamingResponse(response) != streaming ||
            (!streaming && !AreCompatibleSuccessTypes(selected.Type, response.Type,
                SelectedInlineResponseSchema(selected), SelectedInlineResponseSchema(response)))))
            throw new NotSupportedException("C# operations with different success body types require an explicit result union, which is not implemented.");
        return selected ?? responses.FirstOrDefault();
    }

    /// <summary>Resolves the anonymous schema of the selected JSON representation when available.</summary>
    /// <param name="response">The successful response with its selected type.</param>
    /// <returns>The original declaration used to generate the response type.</returns>
    private static OpenApiSchema? SelectedInlineResponseSchema(IrResponse response) => response.MediaTypes
        .FirstOrDefault(media => ReferenceEquals(media.Type, response.Type) && IsJsonMediaType(media.Name))?.InlineSchema;

    /// <summary>Accepts one C# body type for identical success contracts or repeated anonymous declarations.</summary>
    /// <param name="left">The first generated type.</param>
    /// <param name="right">The second generated type.</param>
    /// <param name="leftInline">The original anonymous declaration for the first type.</param>
    /// <param name="rightInline">The original anonymous declaration for the second type.</param>
    /// <returns>Whether both representations can use one CLR body without changing their schema.</returns>
    private static bool AreCompatibleSuccessTypes(IrType? left, IrType? right, OpenApiSchema? leftInline, OpenApiSchema? rightInline) =>
        IrTypeComparer.AreSemanticallyEqual(left, right, ignorePresence: false)
        || leftInline is not null && rightInline is not null && JsonNode.DeepEquals(WriteSchema(leftInline), WriteSchema(rightInline));

    /// <summary>Serializes one anonymous schema without removing requiredness, nullability, or validation keywords.</summary>
    /// <param name="schema">The original OpenAPI declaration.</param>
    /// <returns>The schema tree used for order-independent object comparison.</returns>
    private static JsonNode? WriteSchema(OpenApiSchema schema)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        schema.SerializeAsV31(new OpenApiJsonWriter(output));
        return JsonNode.Parse(output.ToString());
    }

    /// <summary>Wraps the selected operation result in the appropriate asynchronous C# return type.</summary>
    /// <param name="successResponse">The selected successful response, if available.</param>
    /// <returns>Task or Task of the selected body type.</returns>
    private TypeNode BuildOperationReturnType(IrResponse? successResponse)
    {
        if (IsStreamingResponse(successResponse))
            return new GenericTypeNode(new IdentifierNode("Task"), [BuildSimpleType("HttpResponseMessage")]);

        if (successResponse?.Type is { } type)
        {
            var responseType = BuildType(type);
            if (type is IrOptionalType && responseType is not NullableTypeNode)
                responseType = new NullableTypeNode(responseType);
            return new GenericTypeNode(
                name: new IdentifierNode("Task"),
                typeArguments: new[] { responseType }.ToImmutableList(),
                isNullable: false);
        }
        
        // Если нет успешного ответа, возвращаем Task (для async методов без возвращаемого значения)
        return new SimpleTypeNode(
            name: new IdentifierNode("Task"),
            isPrimitive: false,
            isNullable: false,
            isOptional: false);
    }
    
    /// <summary>
    /// Строит InterfaceDeclarationNode из IrClient
    /// </summary>
    private InterfaceDeclarationNode BuildClientInterface(IrClient client)
    {
        var interfaceName = new IdentifierNode($"I{client.Name}");
        // IrClient не имеет Description, используем null
        CommentNode? comment = null;
        
        // Методы интерфейса (без тела, с документацией)
        var interfaceMethods = client.Operations
            .Select(BuildInterfaceMethod)
            .ToList<DeclarationNode>();
        interfaceMethods.AddRange(MetadataOperations(client).Select(operation =>
            BuildMethod(operation, includeBody: false, useInheritDoc: false, withResponse: true)));
        
        return new InterfaceDeclarationNode(
            name: interfaceName,
            accessModifier: AccessModifier.Public,
            baseTypes: ImmutableList<TypeNode>.Empty,
            members: interfaceMethods.ToImmutableList(),
            documentation: comment);
    }
    
    /// <summary>Builds the HTTP implementation of the generated client.</summary>
    /// <param name="client">The normalized client and its operations.</param>
    /// <returns>A client with full method documentation when no interface is generated.</returns>
    /// <exception cref="InvalidOperationException">A generated operation contract conflicts with an existing member.</exception>
    /// <exception cref="NotSupportedException">The operation has an unsupported request or response representation.</exception>
    private ClassDeclarationNode BuildClientClass(IrClient client)
    {
        var name = new IdentifierNode(client.Name);
        var members = new List<DeclarationNode>();
        
        // Определяем базовые типы (интерфейсы)
        var baseTypes = new List<TypeNode>();
        if (_options.GenerateInterfaces)
        {
            var interfaceType = new SimpleTypeNode(new IdentifierNode($"I{client.Name}"), isPrimitive: false);
            baseTypes.Add(interfaceType);
        }
        
        // Добавляем поле _httpClient
        var httpClientField = new FieldDeclarationNode(
            name: new IdentifierNode("_httpClient"),
            type: new SimpleTypeNode(new IdentifierNode("HttpClient"), isPrimitive: false),
            accessModifier: AccessModifier.Private,
            isReadOnly: true,
            defaultValue: null);
        members.Add(httpClientField);

        if (_options.TransportDiagnostics)
        {
            members.Add(new PropertyDeclarationNode(new IdentifierNode("OnValioDiagnostic"),
                new NullableTypeNode(new GenericTypeNode(new IdentifierNode("Action"), [BuildSimpleType("ValioCallDiagnostic")])),
                accessor: PropertyAccessorKind.GetInit,
                documentation: new CommentNode("Observes immutable HTTP diagnostics. Observer exceptions are ignored.", CommentKind.Xml)));
        }

        if (_options.DetailedValidation)
        {
            var reserved = client.Operations.Select(operation => operation.MethodName).ToHashSet(StringComparer.Ordinal);
            reserved.Add(client.Name);
            foreach (var operation in client.Operations)
            {
                if (!reserved.Add(RuleClass(operation)))
                    throw new InvalidOperationException($"C# operation rules '{RuleClass(operation)}' conflict with a member of '{client.Name}'.");
                members.Add(OperationRules(ResolveMethodParameterCollisions(operation)));
            }
            members.Add(new PropertyDeclarationNode(new IdentifierNode("ValidationOptions"),
                new NullableTypeNode(BuildSimpleType("ApiValidationOptions")),
                accessor: PropertyAccessorKind.GetInit,
                documentation: new CommentNode("Optional allowlist of numeric and boolean diagnostic values.", CommentKind.Xml)));
        }
        
        // Добавляем конструктор
        var constructorParams = new List<ParameterDeclarationNode>
        {
            new ParameterDeclarationNode(
                name: new IdentifierNode("httpClient"),
                type: new SimpleTypeNode(new IdentifierNode("HttpClient"), isPrimitive: false),
                isRequired: true)
        };
        
        // _httpClient = httpClient;
        var assignmentExpr = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("_httpClient")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("httpClient")));
        
        var constructorBody = new BlockNode(new List<StatementNode>
        {
            new ExpressionStatementNode(assignmentExpr)
        }.ToImmutableList());
        
        var constructor = new ConstructorDeclarationNode(
            name: name,
            parameters: constructorParams.ToImmutableList(),
            body: constructorBody,
            accessModifier: AccessModifier.Public);
        members.Add(constructor);
        
        var methods = client.Operations
            .Select(operation => BuildMethod(operation, includeBody: true, useInheritDoc: _options.GenerateInterfaces))
            .ToList<DeclarationNode>();
        methods.AddRange(MetadataOperations(client).Select(operation =>
            BuildMethod(operation, includeBody: true, useInheritDoc: _options.GenerateInterfaces, withResponse: true)));

        members.AddRange(methods);
        
        return new ClassDeclarationNode(
            name: name,
            accessModifier: _options.ClientAccessModifier,
            isSealed: _options.UseSealed,
            isStatic: false,
            isPartial: false,
            baseTypes: baseTypes.ToImmutableList(),
            members: members.ToImmutableList());
    }
    
    /// <summary>Builds the shared exception retaining HTTP status and raw response content.</summary>
    /// <param name="namespace">The namespace name, or null/empty for the global namespace.</param>
    /// <returns>The API exception compilation unit.</returns>
    public CompilationUnitNode BuildCompilationUnitApiException(string? @namespace = null)
    {
        var usings = BuildUsingDirectives(new[] { "System", "System.Net", "System.Net.Http" });
        var classNode = BuildApiExceptionClass();
        return CreateCompilationUnit(usings, [classNode], @namespace);
    }
    
    /// <summary>
    /// Строит ClassDeclarationNode для ApiException
    /// </summary>
    private ClassDeclarationNode BuildApiExceptionClass()
    {
        var name = new IdentifierNode("ApiException");
        var comment = new CommentNode("Исключение, выбрасываемое при ошибках HTTP запросов", CommentKind.Xml);
        
        var members = new List<DeclarationNode>();
        
        // Свойства (get; set; для присваивания в конструкторе)
        var requestUriProperty = new PropertyDeclarationNode(
            name: new IdentifierNode("RequestUri"),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("Uri"), isPrimitive: false)),
            isRequired: false,
            accessor: PropertyAccessorKind.GetSet,
            defaultValue: null,
            documentation: new CommentNode("URI запроса", CommentKind.Xml));
        members.Add(requestUriProperty);
        
        var httpMethodProperty = new PropertyDeclarationNode(
            name: new IdentifierNode("HttpMethod"),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("HttpMethod"), isPrimitive: false)),
            isRequired: false,
            accessor: PropertyAccessorKind.GetSet,
            defaultValue: null,
            documentation: new CommentNode("HTTP метод запроса", CommentKind.Xml));
        members.Add(httpMethodProperty);
        
        var statusCodeProperty = new PropertyDeclarationNode(
            name: new IdentifierNode("StatusCode"),
            type: new SimpleTypeNode(new IdentifierNode("HttpStatusCode"), isPrimitive: false),
            // Не "required": оба конструктора ниже присваивают StatusCode в теле, а не через
            // object-initializer/[SetsRequiredMembers] — с required-модификатором это CS9035.
            // HttpStatusCode — enum (value type), поэтому и CS8618 без "required" не грозит.
            isRequired: false,
            accessor: PropertyAccessorKind.GetSet,
            defaultValue: null,
            documentation: new CommentNode("HTTP статус код ответа", CommentKind.Xml));
        members.Add(statusCodeProperty);
        
        var reasonPhraseProperty = new PropertyDeclarationNode(
            name: new IdentifierNode("ReasonPhrase"),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true)),
            isRequired: false,
            accessor: PropertyAccessorKind.GetSet,
            defaultValue: null,
            documentation: new CommentNode("Фраза причины статус кода", CommentKind.Xml));
        members.Add(reasonPhraseProperty);
        
        var versionProperty = new PropertyDeclarationNode(
            name: new IdentifierNode("Version"),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("Version"), isPrimitive: false)),
            isRequired: false,
            accessor: PropertyAccessorKind.GetSet,
            defaultValue: null,
            documentation: new CommentNode("Версия HTTP протокола", CommentKind.Xml));
        members.Add(versionProperty);
        
        var contentProperty = new PropertyDeclarationNode(
            name: new IdentifierNode("Content"),
            type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true)),
            isRequired: false,
            accessor: PropertyAccessorKind.GetSet,
            defaultValue: null,
            documentation: new CommentNode("Содержимое ответа", CommentKind.Xml));
        members.Add(contentProperty);
        
        // Конструкторы
        // Конструктор с основными параметрами
        var constructor1Params = new List<ParameterDeclarationNode>
        {
            new ParameterDeclarationNode(
                name: new IdentifierNode("statusCode"),
                type: new SimpleTypeNode(new IdentifierNode("HttpStatusCode"), isPrimitive: false),
                isRequired: true),
            new ParameterDeclarationNode(
                name: new IdentifierNode("message"),
                type: new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
                isRequired: false)
        };
        
        var constructor1Body = new BlockNode(new List<StatementNode>
        {
            new ExpressionStatementNode(new CallExpressionNode(
                target: new IdentifierExpressionNode(new IdentifierNode("base")),
                arguments: new ExpressionNode[] { new IdentifierExpressionNode(new IdentifierNode("message")) }.ToImmutableList(),
                isConstructorBaseCall: true)),
            new ExpressionStatementNode(new BinaryExpressionNode(
                left: new IdentifierExpressionNode(new IdentifierNode("StatusCode")),
                @operator: BinaryOperator.Assign,
                right: new IdentifierExpressionNode(new IdentifierNode("statusCode"))))
        }.ToImmutableList());
        
        var constructor1 = new ConstructorDeclarationNode(
            name: name,
            parameters: constructor1Params.ToImmutableList(),
            body: constructor1Body,
            accessModifier: AccessModifier.Public);
        members.Add(constructor1);
        
        // Конструктор с полным набором параметров
        var constructor2Params = new List<ParameterDeclarationNode>
        {
            new ParameterDeclarationNode(
                name: new IdentifierNode("requestUri"),
                type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("Uri"), isPrimitive: false)),
                isRequired: false),
            new ParameterDeclarationNode(
                name: new IdentifierNode("httpMethod"),
                type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("HttpMethod"), isPrimitive: false)),
                isRequired: false),
            new ParameterDeclarationNode(
                name: new IdentifierNode("statusCode"),
                type: new SimpleTypeNode(new IdentifierNode("HttpStatusCode"), isPrimitive: false),
                isRequired: true),
            new ParameterDeclarationNode(
                name: new IdentifierNode("reasonPhrase"),
                type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true)),
                isRequired: false),
            new ParameterDeclarationNode(
                name: new IdentifierNode("version"),
                type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("Version"), isPrimitive: false)),
                isRequired: false),
            new ParameterDeclarationNode(
                name: new IdentifierNode("content"),
                type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true)),
                isRequired: false),
            new ParameterDeclarationNode(
                name: new IdentifierNode("message"),
                type: new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
                isRequired: false),
            new ParameterDeclarationNode(
                name: new IdentifierNode("innerException"),
                type: new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("Exception"), isPrimitive: false)),
                isRequired: false)
        };
        
        var constructor2BodyStatements = new List<StatementNode>();
        constructor2BodyStatements.Add(new ExpressionStatementNode(new CallExpressionNode(
            target: new IdentifierExpressionNode(new IdentifierNode("base")),
            arguments: new ExpressionNode[] { 
                new IdentifierExpressionNode(new IdentifierNode("message")),
                new IdentifierExpressionNode(new IdentifierNode("innerException"))
            }.ToImmutableList(),
            isConstructorBaseCall: true)));
        constructor2BodyStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("RequestUri")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("requestUri")))));
        constructor2BodyStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("HttpMethod")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("httpMethod")))));
        constructor2BodyStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("StatusCode")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("statusCode")))));
        constructor2BodyStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("ReasonPhrase")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("reasonPhrase")))));
        constructor2BodyStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("Version")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("version")))));
        constructor2BodyStatements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("Content")),
            @operator: BinaryOperator.Assign,
            right: new IdentifierExpressionNode(new IdentifierNode("content")))));
        
        var constructor2Body = new BlockNode(constructor2BodyStatements.ToImmutableList());
        
        var constructor2 = new ConstructorDeclarationNode(
            name: name,
            parameters: constructor2Params.ToImmutableList(),
            body: constructor2Body,
            accessModifier: AccessModifier.Public);
        members.Add(constructor2);
        
        var baseTypes = new[] { new SimpleTypeNode(new IdentifierNode("ApplicationException"), isPrimitive: false) }.ToImmutableList();
        
        return new ClassDeclarationNode(
            name: name,
            accessModifier: AccessModifier.Public,
            isSealed: false,
            isStatic: false,
            isPartial: false,
            baseTypes: baseTypes,
            members: members.ToImmutableList(),
            documentation: comment);
    }
    
    /// <summary>
    /// Создает вызов конструктора ApiException с полным набором параметров
    /// </summary>
    private CallExpressionNode BuildApiExceptionCall(
        ExpressionNode requestUri,
        ExpressionNode httpMethod,
        ExpressionNode statusCode,
        ExpressionNode reasonPhrase,
        ExpressionNode version,
        ExpressionNode content,
        ExpressionNode message,
        ExpressionNode? innerException)
    {
        var apiExceptionType = new IdentifierExpressionNode(new IdentifierNode("ApiException"));
        
        var arguments = new List<ExpressionNode>
        {
            requestUri,
            httpMethod,
            statusCode,
            reasonPhrase,
            version,
            content,
            message,
            innerException ?? new LiteralExpressionNode("null", LiteralKind.Null)
        };
        
        return new CallExpressionNode(
            target: apiExceptionType,
            arguments: arguments.ToImmutableList(),
            isNewExpression: true);
    }
    
    /// <summary>Finds namespaces required by HTTP support and every parameter or response type.</summary>
    /// <param name="client">The client whose operation types are traversed.</param>
    /// <returns>The distinct namespaces for the generated client.</returns>
    private IReadOnlyList<string> ExtractDependencies(IrClient client)
    {
        var dependencies = new HashSet<string>();
        
        // Добавляем только необходимые системные using для HTTP клиентов
        // Модели (IrModelReference) не добавляются, так как они генерируются в том же namespace
        dependencies.Add("System");
        dependencies.Add("System.Collections.Generic"); // List<string> queryParts (null-safe query-string builder)
        dependencies.Add("System.Net"); // HttpStatusCode
        dependencies.Add("System.Net.Http"); // HttpClient, HttpRequestMessage, HttpResponseMessage
        dependencies.Add("System.Net.Http.Json"); // JsonContent and charset-aware asynchronous JSON reads
        dependencies.Add("System.Net.Http.Headers"); // MediaTypeWithQualityHeaderValue
        dependencies.Add("System.Text"); // StringBuilder, Encoding
        dependencies.Add("System.Text.Json"); // JsonSerializer
        dependencies.Add("System.Threading"); // CancellationToken
        dependencies.Add("System.Threading.Tasks"); // Task, Task<T>

        foreach (var operation in client.Operations)
        {
            foreach (var parameter in operation.PathParameters.Concat(operation.QueryParameters).Concat(operation.HeaderParameters))
                ExtractDependenciesFromType(parameter.Type, dependencies);
            if (operation.RequestBody is { } body)
                ExtractDependenciesFromType(body.Type, dependencies);
            foreach (var response in operation.Responses)
            {
                if (response.Type is { } type)
                    ExtractDependenciesFromType(type, dependencies);
                if (_options.GenerateResponseMetadata)
                {
                    foreach (var media in response.MediaTypes)
                    {
                        if (media.Type is { } representation)
                            ExtractDependenciesFromType(representation, dependencies);
                    }
                }
            }
        }

        return dependencies.Order(StringComparer.Ordinal).ToList();
    }
    
    /// <summary>Builds metrics overloads for callbacks with and without a response body.</summary>
    /// <returns>The asynchronous metrics interface.</returns>
    private InterfaceDeclarationNode BuildIHttpClientMetricsInterface()
    {
        var interfaceName = new IdentifierNode("IHttpClientMetrics");
        var members = new List<DeclarationNode>();
        
        // Метод Measure<T>
        members.Add(BuildMeasureMethodSignature(hasResult: true));
        members.Add(BuildMeasureMethodSignature(hasResult: false));
        
        return new InterfaceDeclarationNode(
            name: interfaceName,
            accessModifier: AccessModifier.Public,
            baseTypes: ImmutableList<TypeNode>.Empty,
            members: members.ToImmutableList());
    }
    
    /// <summary>Builds the metrics contract from the same declaration as its implementation.</summary>
    /// <param name="hasResult">Whether the measured task returns a typed value.</param>
    /// <returns>A bodyless interface signature.</returns>
    private MethodDeclarationNode BuildMeasureMethodSignature(bool hasResult)
    {
        var implementation = BuildMeasureMethod(hasResult);
        return new MethodDeclarationNode(implementation.Name, implementation.ReturnType,
            implementation.Parameters, body: null, accessModifier: AccessModifier.Public,
            isInterfaceMethod: true, genericTypeParameters: implementation.GenericTypeParameters);
    }

    /// <summary>
    /// Получает название метрики с префиксом ServiceName
    /// </summary>
    private string GetMetricName(string metricName)
    {
        var serviceName = _options.ServiceName;
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return metricName;
        }
        return $"{serviceName}.{metricName}";
    }
    
    /// <summary>Builds success, error, and duration instruments with both callback shapes.</summary>
    /// <returns>The shared metrics implementation.</returns>
    private ClassDeclarationNode BuildHttpClientMetricsClass()
    {
        var className = new IdentifierNode("HttpClientMetrics");
        var members = new List<DeclarationNode>();
        
        // Поля для счетчиков
        var successCounterField = new FieldDeclarationNode(
            name: new IdentifierNode("_successCounter"),
            type: new GenericTypeNode(
                name: new IdentifierNode("Counter"),
                typeArguments: new[] { new SimpleTypeNode(new IdentifierNode("long"), isPrimitive: true) }.ToImmutableList(),
                isNullable: false),
            accessModifier: AccessModifier.Private,
            isReadOnly: true,
            defaultValue: null);
        members.Add(successCounterField);
        
        var errorCounterField = new FieldDeclarationNode(
            name: new IdentifierNode("_errorCounter"),
            type: new GenericTypeNode(
                name: new IdentifierNode("Counter"),
                typeArguments: new[] { new SimpleTypeNode(new IdentifierNode("long"), isPrimitive: true) }.ToImmutableList(),
                isNullable: false),
            accessModifier: AccessModifier.Private,
            isReadOnly: true,
            defaultValue: null);
        members.Add(errorCounterField);
        
        var durationHistogramField = new FieldDeclarationNode(
            name: new IdentifierNode("_durationHistogram"),
            type: new GenericTypeNode(
                name: new IdentifierNode("Histogram"),
                typeArguments: new[] { new SimpleTypeNode(new IdentifierNode("double"), isPrimitive: true) }.ToImmutableList(),
                isNullable: false),
            accessModifier: AccessModifier.Private,
            isReadOnly: true,
            defaultValue: null);
        members.Add(durationHistogramField);
        
        // Конструктор
        var constructorParams = new List<ParameterDeclarationNode>
        {
            new ParameterDeclarationNode(
                name: new IdentifierNode("meter"),
                type: new SimpleTypeNode(new IdentifierNode("Meter"), isPrimitive: false),
                isRequired: true)
        };
        
        var constructorBodyStatements = new List<StatementNode>();
        
        // _successCounter = meter.CreateCounter<long>("{serviceName}.requests.success", "requests", "Total number of successful HTTP requests");
        var successMetricName = GetMetricName("requests.success");
        var successCounterCreate = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("meter")),
                member: new IdentifierNode("CreateCounter")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode(successMetricName, LiteralKind.String),
                new LiteralExpressionNode("requests", LiteralKind.String),
                new LiteralExpressionNode("Total number of successful HTTP requests", LiteralKind.String)
            }.ToImmutableList<ExpressionNode>(),
            genericTypeArgument: new SimpleTypeNode(new IdentifierNode("long"), isPrimitive: true));
        
        var successCounterAssignment = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("_successCounter")),
            @operator: BinaryOperator.Assign,
            right: successCounterCreate);
        constructorBodyStatements.Add(new ExpressionStatementNode(successCounterAssignment));
        
        // _errorCounter = meter.CreateCounter<long>("{serviceName}.requests.error", "requests", "Total number of failed HTTP requests");
        var errorMetricName = GetMetricName("requests.error");
        var errorCounterCreate = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("meter")),
                member: new IdentifierNode("CreateCounter")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode(errorMetricName, LiteralKind.String),
                new LiteralExpressionNode("requests", LiteralKind.String),
                new LiteralExpressionNode("Total number of failed HTTP requests", LiteralKind.String)
            }.ToImmutableList<ExpressionNode>(),
            genericTypeArgument: new SimpleTypeNode(new IdentifierNode("long"), isPrimitive: true));
        
        var errorCounterAssignment = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("_errorCounter")),
            @operator: BinaryOperator.Assign,
            right: errorCounterCreate);
        constructorBodyStatements.Add(new ExpressionStatementNode(errorCounterAssignment));
        
        // _durationHistogram = meter.CreateHistogram<double>("{serviceName}.request.duration", "seconds", "Duration of HTTP requests");
        var durationMetricName = GetMetricName("request.duration");
        var durationHistogramCreate = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("meter")),
                member: new IdentifierNode("CreateHistogram")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode(durationMetricName, LiteralKind.String),
                new LiteralExpressionNode("seconds", LiteralKind.String),
                new LiteralExpressionNode("Duration of HTTP requests", LiteralKind.String)
            }.ToImmutableList<ExpressionNode>(),
            genericTypeArgument: new SimpleTypeNode(new IdentifierNode("double"), isPrimitive: true));
        
        var durationHistogramAssignment = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(new IdentifierNode("_durationHistogram")),
            @operator: BinaryOperator.Assign,
            right: durationHistogramCreate);
        constructorBodyStatements.Add(new ExpressionStatementNode(durationHistogramAssignment));
        
        var constructorBody = new BlockNode(constructorBodyStatements.ToImmutableList());
        var constructor = new ConstructorDeclarationNode(
            name: className,
            parameters: constructorParams.ToImmutableList(),
            body: constructorBody,
            accessModifier: AccessModifier.Public);
        members.Add(constructor);
        
        // Метод Measure<T>
        members.Add(BuildMeasureMethod(hasResult: true));
        members.Add(BuildMeasureMethod(hasResult: false));
        
        // Базовые типы (интерфейс)
        var baseTypes = new List<TypeNode>
        {
            new SimpleTypeNode(new IdentifierNode("IHttpClientMetrics"), isPrimitive: false)
        };
        
        return new ClassDeclarationNode(
            name: className,
            accessModifier: AccessModifier.Internal,
            isSealed: true,
            isStatic: false,
            isPartial: false,
            baseTypes: baseTypes.ToImmutableList(),
            members: members.ToImmutableList());
    }
    
    /// <summary>Measures typed and bodyless tasks with identical success, error, and duration recording.</summary>
    /// <param name="hasResult">Whether the measured callback returns a typed result.</param>
    /// <returns>The asynchronous metrics implementation.</returns>
    private MethodDeclarationNode BuildMeasureMethod(bool hasResult)
    {
        var methodName = new IdentifierNode("Measure");
        TypeNode taskType = hasResult
            ? new GenericTypeNode(new IdentifierNode("Task"), new TypeNode[] { BuildSimpleType("T") })
            : BuildSimpleType("Task");
        
        // Параметры метода
        var parameters = new List<ParameterDeclarationNode>
        {
            new ParameterDeclarationNode(
                name: new IdentifierNode("clientName"),
                type: new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
                isRequired: true),
            new ParameterDeclarationNode(
                name: new IdentifierNode("methodName"),
                type: new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
                isRequired: true),
            new ParameterDeclarationNode(
                name: new IdentifierNode("func"),
                type: new GenericTypeNode(
                    name: new IdentifierNode("Func"),
                    typeArguments: new[]
                    {
                        taskType
                    }.ToImmutableList(),
                    isNullable: false),
                isRequired: true)
        };
        
        // Тело метода
        var statements = new List<StatementNode>();
        
        // var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var stopwatchVar = new IdentifierNode("stopwatch");
        var stopwatchType = new SimpleTypeNode(new IdentifierNode("System.Diagnostics.Stopwatch"), isPrimitive: false);
        var stopwatchStartNew = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("System.Diagnostics.Stopwatch")),
                member: new IdentifierNode("StartNew")),
            arguments: ImmutableList<ExpressionNode>.Empty);
        var stopwatchDeclaration = new VariableDeclarationStatementNode(
            name: stopwatchVar,
            type: stopwatchType,
            initializer: stopwatchStartNew);
        statements.Add(stopwatchDeclaration);
        
        // var isSuccess = true;
        var isSuccessVar = new IdentifierNode("isSuccess");
        var isSuccessDeclaration = new VariableDeclarationStatementNode(
            name: isSuccessVar,
            type: new SimpleTypeNode(new IdentifierNode("bool"), isPrimitive: true),
            initializer: new LiteralExpressionNode(true, LiteralKind.Boolean));
        statements.Add(isSuccessDeclaration);
        
        // try {
        var tryStatements = new List<StatementNode>();
        
        // var result = await func();
        var funcCall = new CallExpressionNode(
            target: new IdentifierExpressionNode(new IdentifierNode("func")),
            arguments: ImmutableList<ExpressionNode>.Empty);
        var awaitExpression = new AwaitExpressionNode(funcCall);
        var resultVar = new IdentifierNode("result");
        // Для generic параметра типа T используем SimpleTypeNode, а не GenericTypeNode
        var resultType = new SimpleTypeNode(
            name: new IdentifierNode("T"),
            isPrimitive: false);
        var resultDeclaration = new VariableDeclarationStatementNode(
            name: resultVar,
            type: resultType,
            initializer: awaitExpression);
        if (hasResult) tryStatements.Add(resultDeclaration);
        else tryStatements.Add(new ExpressionStatementNode(awaitExpression));
        
        // return result;
        if (hasResult) tryStatements.Add(new ReturnStatementNode(new IdentifierExpressionNode(resultVar)));
        
        var tryBlock = new BlockNode(tryStatements.ToImmutableList());
        
        // catch (Exception) {
        var catchStatements = new List<StatementNode>();
        
        // isSuccess = false;
        var isSuccessAssignment = new BinaryExpressionNode(
            left: new IdentifierExpressionNode(isSuccessVar),
            @operator: BinaryOperator.Assign,
            right: new LiteralExpressionNode(false, LiteralKind.Boolean));
        catchStatements.Add(new ExpressionStatementNode(isSuccessAssignment));
        
        // throw;
        catchStatements.Add(new ThrowStatementNode(null));
        
        var catchBlock = new BlockNode(catchStatements.ToImmutableList());
        var catchClause = new CatchClauseNode(
            body: catchBlock,
            exceptionType: new SimpleTypeNode(new IdentifierNode("Exception"), isPrimitive: false),
            exceptionVariable: null);
        
        // finally {
        var finallyStatements = new List<StatementNode>();
        
        // var duration = stopwatch.Elapsed.TotalSeconds;
        var durationVar = new IdentifierNode("duration");
        var durationType = new SimpleTypeNode(new IdentifierNode("double"), isPrimitive: true);
        var elapsedTotalSeconds = new MemberAccessExpressionNode(
            @object: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(stopwatchVar),
                member: new IdentifierNode("Elapsed")),
            member: new IdentifierNode("TotalSeconds"));
        var durationDeclaration = new VariableDeclarationStatementNode(
            name: durationVar,
            type: durationType,
            initializer: elapsedTotalSeconds);
        finallyStatements.Add(durationDeclaration);
        
        // Создаем теги для метрик
        var clientTag = new CallExpressionNode(
            target: new IdentifierExpressionNode(new IdentifierNode("KeyValuePair")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode("client", LiteralKind.String),
                new IdentifierExpressionNode(new IdentifierNode("clientName"))
            }.ToImmutableList<ExpressionNode>(),
            isNewExpression: true,
            typeArguments:
            [
                new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
                new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("object"), isPrimitive: true)),
            ]);
        
        var methodTag = new CallExpressionNode(
            target: new IdentifierExpressionNode(new IdentifierNode("KeyValuePair")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode("method", LiteralKind.String),
                new IdentifierExpressionNode(new IdentifierNode("methodName"))
            }.ToImmutableList<ExpressionNode>(),
            isNewExpression: true,
            typeArguments:
            [
                new SimpleTypeNode(new IdentifierNode("string"), isPrimitive: true),
                new NullableTypeNode(new SimpleTypeNode(new IdentifierNode("object"), isPrimitive: true)),
            ]);
        
        // _durationHistogram.Record(duration, clientTag, methodTag);
        var recordCall = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("_durationHistogram")),
                member: new IdentifierNode("Record")),
            arguments: new ExpressionNode[]
            {
                new IdentifierExpressionNode(durationVar),
                clientTag,
                methodTag
            }.ToImmutableList<ExpressionNode>());
        finallyStatements.Add(new ExpressionStatementNode(recordCall));
        
        // Используем два отдельных счетчика вместо одного с тегами
        // if (isSuccess) { _successCounter.Add(1, clientTag, methodTag); } else { _errorCounter.Add(1, clientTag, methodTag); }
        var successCounterAddCall = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("_successCounter")),
                member: new IdentifierNode("Add")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode(1L, LiteralKind.Number),
                clientTag,
                methodTag
            }.ToImmutableList<ExpressionNode>());
        
        var errorCounterAddCall = new CallExpressionNode(
            target: new MemberAccessExpressionNode(
                @object: new IdentifierExpressionNode(new IdentifierNode("_errorCounter")),
                member: new IdentifierNode("Add")),
            arguments: new ExpressionNode[]
            {
                new LiteralExpressionNode(1L, LiteralKind.Number),
                clientTag,
                methodTag
            }.ToImmutableList<ExpressionNode>());
        
        var ifSuccessBlock = new BlockNode(new[] { new ExpressionStatementNode(successCounterAddCall) }.ToImmutableList());
        var ifErrorBlock = new BlockNode(new[] { new ExpressionStatementNode(errorCounterAddCall) }.ToImmutableList());
        
        var ifSuccessStatement = new IfStatementNode(
            condition: new IdentifierExpressionNode(isSuccessVar),
            thenBlock: ifSuccessBlock,
            elseBlock: ifErrorBlock);
        finallyStatements.Add(ifSuccessStatement);
        
        var finallyBlock = new BlockNode(finallyStatements.ToImmutableList());
        
        // Создаем try-catch-finally
        var tryCatchStatement = new TryCatchStatementNode(
            tryBlock: tryBlock,
            catchClauses: new[] { catchClause }.ToImmutableList(),
            finallyBlock: finallyBlock);
        statements.Add(tryCatchStatement);
        
        var methodBody = new BlockNode(statements.ToImmutableList());
        
        return new MethodDeclarationNode(
            name: methodName,
            returnType: taskType,
            parameters: parameters.ToImmutableList(),
            body: methodBody,
            isAsync: true,
            accessModifier: AccessModifier.Public,
            genericTypeParameters: hasResult ? new[] { "T" } : null);
    }
    
    /// <summary>Extracts a typed task result, leaving bodyless Task without a generic argument.</summary>
    /// <param name="returnType">The generated asynchronous return type.</param>
    /// <returns>The task result type, or null for bodyless tasks.</returns>
    private TypeNode? ExtractReturnTypeGenericArgument(TypeNode? returnType)
    {
        if (returnType is GenericTypeNode genericType && genericType.Name.Name == "Task")
        {
            return genericType.TypeArguments.FirstOrDefault();
        }
        return null;
    }
}
