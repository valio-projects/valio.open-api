using System.Text;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Constraints;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Cpp.Ast.Nodes.UE;
using ValIO.Generators.Cpp.Ast.Nodes.UE.Specifiers;

namespace ValIO.Generators.Cpp.Services;

/// <summary>
/// Maps schema types to Unreal fields and describes the presence state kept alongside their values.
/// </summary>
public sealed partial class UETypeMapper
{
    /// <summary>Declares both the reflected JSON value and its Blueprint presence enum.</summary>
    public const string JsonValueHeader = "Serialization/ValIOJsonValue.h";

    /// <summary>Converts generated declaration names to Unreal identifiers.</summary>
    private readonly UENamingConvention _naming;

    /// <summary>Requires naming rules and finalized document indexes before mapping types.</summary>
    /// <param name="naming">The Unreal naming rules.</param>
    /// <param name="documentContext">The indexes used to classify enum references.</param>
    /// <exception cref="ArgumentNullException">Either dependency is null.</exception>
    /// <exception cref="NotSupportedException">A named alias recursively expands into itself.</exception>
    public UETypeMapper(UENamingConvention naming, IrDocumentContext documentContext)
    {
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
        DocumentContext = documentContext ?? throw new ArgumentNullException(nameof(documentContext));
        foreach (var declaration in documentContext.Document.Enums)
            IndexEnum(declaration);
        foreach (var model in documentContext.Document.Models.Where(IsValueDeclaration))
            ResolveDeclaration(model, new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>Gets the document indexes retained for this mapper's lifetime.</summary>
    /// <value>The mandatory immutable declaration context.</value>
    public IrDocumentContext DocumentContext { get; }

    /// <summary>Unwraps presence and compositions with a single unambiguous non-null representation.</summary>
    /// <param name="type">The declared schema type.</param>
    /// <returns>The concrete value type or the original composition when its alternatives differ.</returns>
    public static IrType ValueType(IrType type)
    {
        var value = IrTypeQueries.UnwrapNullableOptional(type);
        var members = value switch
        {
            IrUnionType union => union.Types,
            IrIntersectionType intersection => intersection.Types,
            _ => null
        };
        if (members is null)
            return value;

        IrType? candidate = null;
        foreach (var member in members)
        {
            if (value is IrUnionType && member is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null })
                continue;
            var current = ValueType(member);
            if (candidate is not null && (value is IrUnionType { Kind: IrUnionKind.OneOf } ||
                !IrTypeComparer.AreSemanticallyEqual(candidate, current, ignorePresence: false)))
                return value;
            candidate = current;
        }
        return candidate ?? value;
    }

    /// <summary>Checks only the field wrappers so nullable collection items do not change the collection's contract.</summary>
    /// <param name="type">The declared schema type.</param>
    /// <returns>Whether a JSON null is a legal value of this field.</returns>
    public static bool IsNullable(IrType type) => type switch
    {
        IrNullableType or IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Null } => true,
        IrOptionalType optional => IsNullable(optional.InnerType),
        UEVariantType variant => variant.Model.Properties.Count == 0 &&
            string.IsNullOrEmpty(variant.Model.Composition?.DiscriminatorPropertyName) && IsNullable(variant.Alternatives),
        IrUnionType { Kind: IrUnionKind.OneOf } union => union.Types.Count(IsNullable) == 1,
        IrUnionType union => union.Types.Any(IsNullable),
        IrIntersectionType intersection => intersection.Types.Count > 0 && intersection.Types.All(IsNullable),
        _ => false
    };

    /// <summary>Finds optionality even when a nullable wrapper surrounds the optional type.</summary>
    /// <param name="type">The declared schema type.</param>
    /// <returns>Whether a wrapper explicitly permits omission.</returns>
    public static bool IsOptional(IrType type) => type switch
    {
        IrOptionalType => true,
        IrNullableType nullable => IsOptional(nullable.InnerType),
        _ => false
    };

    /// <summary>Checks the full unsigned 32-bit wire range before selecting a Blueprint integer type.</summary>
    /// <param name="type">The declared scalar or wrapped schema.</param>
    /// <returns>Whether native storage must be widened to int64.</returns>
    public static bool IsUInt32(IrType type) => ValueType(type) is IrPrimitiveType
        { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long, Format: "uint32" };

    /// <summary>Checks whether the JSON number may exceed the largest signed Blueprint integer.</summary>
    /// <param name="type">The declared scalar or wrapped schema.</param>
    /// <returns>Whether the exact JSON number must remain in an FValIOJsonValue.</returns>
    public static bool IsUInt64(IrType type) => ValueType(type) is IrPrimitiveType
        { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long, Format: "uint64" };

    /// <summary>Identifies values requiring the plugin's lossless JSON representation.</summary>
    /// <remarks>Unreal reflection accepts neither nested containers nor optional elements inside a container.</remarks>
    /// <param name="type">The schema at the current position.</param>
    /// <param name="element">Whether this value occupies an array element or dictionary value slot.</param>
    /// <returns>True when the mapped value itself is an FValIOJsonValue.</returns>
    public static bool UsesJsonValue(IrType type, bool element = false)
    {
        var value = ValueType(type);
        return IsUInt64(value) || value is UEEnumType or UEVariantType or IrUnionType or IrIntersectionType or
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Any or IrPrimitiveKind.Null } ||
            element && (IsNullable(type) || IsOptional(type) || value is IrArrayType or IrDictionaryType ||
                IsFileOrBinaryType(value));
    }

    /// <summary>Checks whether either the value or a reflected container item requires the plugin header.</summary>
    /// <param name="type">The outer field type.</param>
    /// <returns>Whether the value declaration names FValIOJsonValue.</returns>
    public static bool RequiresJsonValueHeader(IrType type) => ValueType(type) switch
    {
        IrArrayType array => UsesJsonValue(array.ElementType, element: true),
        IrDictionaryType map => UsesJsonValue(map.ValueType, element: true),
        _ => UsesJsonValue(type)
    };

    /// <summary>Names the companion property used by generated code and the runtime serializer.</summary>
    /// <remarks>Cooked builds can strip metadata and fold FName casing. Each DTO marker stores its exact UTF-8 key.</remarks>
    /// <param name="fieldName">The final Unreal property name, including any naming conversions.</param>
    /// <param name="type">The original wrapped schema type.</param>
    /// <param name="required">Whether the enclosing declaration requires this field.</param>
    /// <param name="wireName">The exact JSON key for a model field. Endpoint parameters supply their keys directly.</param>
    /// <returns>The reflected state member, or null for a required non-nullable static endpoint argument.</returns>
    /// <exception cref="NotSupportedException">The reflected name cannot represent the field or the exact wire key.</exception>
    public static string? PresenceName(string fieldName, IrType type, bool required, string? wireName = null)
    {
        if (string.IsNullOrEmpty(fieldName) || fieldName.Length >= 1024)
            throw new NotSupportedException("A reflected field must be nonempty and fit within the Unreal FName limit.");
        var key = wireName is null ? string.Empty : "X_" + EncodeWireName(wireName);
        var kind = (!required || IsOptional(type), IsNullable(type)) switch
        {
            (true, true) => "OptionalNullable",
            (true, false) => "Optional",
            (false, true) => "Nullable",
            _ => key.Length > 0 || UsesJsonValue(type) ? "Required" : null
        };
        var name = kind is null ? null : $"ValIO{kind}Presence{key}_{fieldName}";
        if (name is { Length: >= 1024 })
            throw new NotSupportedException($"The presence member for '{fieldName}' exceeds the Unreal FName limit.");
        return name;
    }

    /// <summary>Preserves the original wire key in a legal reflected identifier for cooked builds.</summary>
    /// <param name="name">The original OpenAPI property name.</param>
    /// <returns>Uppercase hexadecimal digits encoding the exact UTF-8 bytes.</returns>
    /// <exception cref="NotSupportedException">The key cannot round-trip through the plugin's JSON string API.</exception>
    private static string EncodeWireName(string name)
    {
        if (name.Length == 0 || name.Contains('\0'))
            throw new NotSupportedException("Empty JSON keys or keys containing NUL are not supported by the Unreal serializer.");
        try
        {
            return Convert.ToHexString(new UTF8Encoding(false, true).GetBytes(name));
        }
        catch (EncoderFallbackException error)
        {
            throw new NotSupportedException("The JSON key contains an unpaired Unicode surrogate.", error);
        }
    }

    /// <summary>Creates the Blueprint state pin shared by model properties and endpoint inputs.</summary>
    /// <param name="fieldName">The final Unreal property name.</param>
    /// <param name="type">The declared schema type.</param>
    /// <param name="required">Whether the owning schema requires this field.</param>
    /// <param name="category">The Blueprint category of the value field.</param>
    /// <param name="editAnywhere">Whether the value can be edited in a parameter details panel.</param>
    /// <param name="wireName">The original JSON name for a model field.</param>
    /// <param name="json">Whether the input can carry an explicit JSON null.</param>
    /// <param name="constraints">The declaration's initialization and validation rules.</param>
    /// <param name="parameter">The parameter carrying an independent legacy default, if applicable.</param>
    /// <returns>The reflected state member, or null when no wire key or presence state is needed.</returns>
    /// <exception cref="NotSupportedException">The runtime cannot represent the original field name.</exception>
    internal static UPropertyFieldNode? BuildPresenceField(string fieldName, IrType type, bool required,
        string category, bool editAnywhere, string? wireName = null, bool json = true,
        IrPropertyConstraints? constraints = null, IrParameter? parameter = null)
    {
        var state = PresenceName(fieldName, type, required, wireName);
        if (state is null)
            return null;

        var hidden = required && !IsOptional(type) && !IsNullable(type) && !UsesJsonValue(type);
        var defaults = DefaultRules(type, constraints);
        var omitDefault = (defaults is not null || parameter?.DefaultValue is not null) && (!required || IsOptional(type));
        var initial = omitDefault ? "Missing" :
            defaults is { IsExplicitNullDefault: true } && json && IsNullable(type) ? "Null" : "Auto";
        var details = UsesJsonValue(type)
            ? "Auto follows the JSON value's state. Value requires a concrete JSON value."
            : "Auto uses the current value. Value includes empty strings, false and zero.";
        if (IsUInt64(type))
            details += " Use Make JSON UInt64 from Decimal String to preserve every digit.";
        details += !required || IsOptional(type) ? " Missing omits the field." : " This field is required.";
        if (omitDefault)
            details += " Starts omitted. Select Value to send the field explicitly.";
        if (IsNullable(type))
            details += json ? " Null sends an explicit JSON null." : " This input cannot represent JSON null.";

        return new UPropertyFieldNode(
            name: new IdentifierNode(state),
            type: SimpleType("EValIOFieldPresence"),
            specifiers: hidden ? new UPropertySpecifiers { Transient = true } : new UPropertySpecifiers
            {
                BlueprintReadWrite = true,
                EditAnywhere = editAnywhere,
                Transient = true,
                Category = category,
                Meta = new Dictionary<string, string>
                {
                    ["DisplayName"] = $"{fieldName} Presence",
                    ["DisplayAfter"] = fieldName
                }
            },
            defaultValue: new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new("EValIOFieldPresence")), new(initial), useScopeOperator: true),
            documentation: new CommentNode($"@brief Presence of {fieldName}.\n@details {details}", CommentKind.MultiLine));
    }

    /// <summary>Rejects UHT member collisions before the same property is bound to two schema fields.</summary>
    /// <param name="names">The final member names in one reflected scope.</param>
    /// <exception cref="NotSupportedException">Two properties have the same case-insensitive Unreal name.</exception>
    internal static void EnsureUniqueFieldNames(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (!seen.Add(name))
                throw new NotSupportedException($"Multiple fields map to the Unreal property '{name}'. Use distinct schema names.");
        }
    }

    /// <summary>Maps the value part of a field to a reflected C++ type.</summary>
    /// <param name="irType">The source type, including optional and nullable wrappers.</param>
    /// <returns>A C++ declaration type. The caller emits presence separately using <see cref="PresenceName"/>.</returns>
    /// <exception cref="NotSupportedException">The schema contains an unsupported type or an invalid dictionary key.</exception>
    public TypeNode MapType(IrType irType)
    {
        return irType switch
        {
            IrPrimitiveType primitive => MapPrimitiveType(primitive),
            IrModelReference modelRef => MapModelReference(modelRef),
            IrArrayType array => MapArrayType(array),
            IrDictionaryType dict => MapDictionaryType(dict),
            IrNullableType nullable => MapNullableType(nullable),
            IrOptionalType optional => MapOptionalType(optional),
            IrUnionType union => MapUnionType(union),
            IrIntersectionType intersection => MapIntersectionType(intersection),
            UEEnumType or UEVariantType => SimpleType("FValIOJsonValue"),
            _ => throw new NotSupportedException($"Unrecognized Unreal schema type '{irType.GetType().Name}'.")
        };
    }

    /// <summary>Maps primitives while preserving the original textual wire formats for temporal values.</summary>
    /// <param name="primitive">The primitive schema.</param>
    /// <returns>The corresponding reflected scalar, byte buffer or dynamic JSON value.</returns>
    /// <exception cref="NotSupportedException">The primitive kind is unknown to this generator.</exception>
    public TypeNode MapPrimitiveType(IrPrimitiveType primitive)
    {
        if (IsUInt64(primitive))
            return SimpleType("FValIOJsonValue");
        if (IsUInt32(primitive))
            return SimpleType("int64", isPrimitive: true);
        return primitive.PrimitiveKind switch
        {
            IrPrimitiveKind.String => SimpleType("FString"),
            IrPrimitiveKind.Number => SimpleType("double", isPrimitive: true),
            IrPrimitiveKind.Integer => SimpleType("int32", isPrimitive: true),
            IrPrimitiveKind.Long => SimpleType("int64", isPrimitive: true),
            IrPrimitiveKind.Boolean => SimpleType("bool", isPrimitive: true),
            IrPrimitiveKind.DateTime => SimpleType("FString"),
            IrPrimitiveKind.Date => SimpleType("FString"),
            IrPrimitiveKind.Time => SimpleType("FString"),
            IrPrimitiveKind.Binary => GenericType("TArray", SimpleType("uint8", isPrimitive: true)),
            IrPrimitiveKind.ByteArray => GenericType("TArray", SimpleType("uint8", isPrimitive: true)),
            IrPrimitiveKind.Uuid => SimpleType("FGuid"),
            IrPrimitiveKind.File => GenericType("TArray", SimpleType("uint8", isPrimitive: true)),
            IrPrimitiveKind.Any or IrPrimitiveKind.Null => SimpleType("FValIOJsonValue"),
            IrPrimitiveKind.Void => SimpleType("void", isPrimitive: true),
            _ => throw new NotSupportedException($"Unrecognized Unreal primitive '{primitive.PrimitiveKind}'.")
        };
    }

    /// <summary>Maps a declaration reference to the document's model or enum type.</summary>
    /// <param name="modelRef">The exact generated declaration reference.</param>
    /// <returns>The reflected storage type of a struct, enum, named scalar or variant.</returns>
    public TypeNode MapModelReference(IrModelReference modelRef)
    {
        if (_valueSchemas.TryGetValue(modelRef.ModelName, out var value))
            return MapType(value);
        var isEnum = DocumentContext.EnumNames.Contains(modelRef.ModelName);
        var typeName = isEnum ? _naming.EnumName(modelRef.ModelName) : _naming.StructName(modelRef.ModelName);
        return SimpleType(typeName);
    }

    /// <summary>Determines whether the document declares an enum with the supplied name.</summary>
    /// <param name="modelName">The exact generated declaration name.</param>
    /// <returns>True when the ordinal name identifies an enum.</returns>
    public bool IsEnumReference(string modelName)
    {
        return DocumentContext.EnumNames.Contains(modelName);
    }

    /// <summary>Maps a collection item without producing an unsupported UPROPERTY container shape.</summary>
    /// <param name="type">The element or dictionary value schema.</param>
    /// <returns>A reflected item type retaining dynamic and null values.</returns>
    private TypeNode MapElement(IrType type)
    {
        var element = ResolveType(type, null, allowNativeEnums: true);
        return UsesJsonValue(element, element: true) ? SimpleType("FValIOJsonValue") : MapType(element);
    }

    /// <summary>Maps a schema array to a reflected TArray.</summary>
    /// <param name="array">The array contract.</param>
    /// <returns>The array with a UHT-compatible item type.</returns>
    public TypeNode MapArrayType(IrArrayType array)
    {
        var elementType = MapElement(array.ElementType);
        return GenericType("TArray", elementType);
    }

    /// <summary>Maps a schema dictionary to a reflected TMap.</summary>
    /// <param name="dict">The dictionary contract.</param>
    /// <returns>The dictionary with a UHT-compatible value type.</returns>
    /// <exception cref="NotSupportedException">The dictionary key cannot be reflected as a hashable scalar.</exception>
    public TypeNode MapDictionaryType(IrDictionaryType dict)
    {
        var schema = ResolveType(dict.KeyType);
        var key = ValueType(schema);
        if (UsesJsonValue(schema, element: true) || key is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Void } ||
            key is IrModelReference reference && !IsEnumReference(reference.ModelName))
            throw new NotSupportedException("Unreal TMap keys require a non-nullable scalar or enum.");
        var keyType = MapType(schema);
        var valueType = MapElement(dict.ValueType);
        return new GenericTypeNode(
            new IdentifierNode("TMap"),
            new TypeNode[] { keyType, valueType });
    }

    /// <summary>Maps nullable storage separately from the companion that carries its null state.</summary>
    /// <param name="nullable">The wrapped schema.</param>
    /// <returns>The reflected type of its concrete value.</returns>
    public TypeNode MapNullableType(IrNullableType nullable)
    {
        return MapType(nullable.InnerType);
    }

    /// <summary>Maps optional storage separately from the companion that carries its omission state.</summary>
    /// <param name="optional">The wrapped schema.</param>
    /// <returns>The reflected type of its concrete value.</returns>
    public TypeNode MapOptionalType(IrOptionalType optional)
    {
        return MapType(optional.InnerType);
    }

    /// <summary>Retains the concrete value type of a nullable union and all JSON variants of an ambiguous union.</summary>
    /// <param name="union">The inclusive or exclusive schema alternatives.</param>
    /// <returns>The sole concrete type or a lossless dynamic value.</returns>
    public TypeNode MapUnionType(IrUnionType union)
    {
        var value = ValueType(union);
        return ReferenceEquals(union, value) ? SimpleType("FValIOJsonValue") : MapType(value);
    }

    /// <summary>Preserves all fields of a raw intersection without projecting it onto the first branch.</summary>
    /// <param name="intersection">The inline allOf type. Named models retain their inheritance plan.</param>
    /// <returns>The sole concrete type or a lossless dynamic value.</returns>
    public TypeNode MapIntersectionType(IrIntersectionType intersection)
    {
        var value = ValueType(intersection);
        return ReferenceEquals(intersection, value) ? SimpleType("FValIOJsonValue") : MapType(value);
    }

    /// <summary>Initializes reflected primitive storage even for optional and concrete composition fields.</summary>
    /// <param name="irType">The declared schema type.</param>
    /// <returns>The scalar initializer or null when the type supplies its own initialization.</returns>
    public ExpressionNode? BuildDefaultValue(IrType irType)
    {
        return ValueType(ResolveType(irType, null, allowNativeEnums: true)) switch
        {
            IrPrimitiveType primitive when IsUInt64(primitive) => null,
            IrModelReference reference when DocumentContext.EnumsByName.TryGetValue(reference.ModelName, out var declaration)
                && declaration.Values.Count > 0 => new MemberAccessExpressionNode(
                    new IdentifierExpressionNode(new(_naming.EnumName(reference.ModelName))),
                    new(_naming.PropertyName(declaration.Values[0].Name)), useScopeOperator: true),
            IrPrimitiveType p => p.PrimitiveKind switch
            {
                IrPrimitiveKind.Number => new LiteralExpressionNode("0.0", LiteralKind.Number),
                IrPrimitiveKind.Integer => new LiteralExpressionNode(0, LiteralKind.Number),
                IrPrimitiveKind.Long => new LiteralExpressionNode(0, LiteralKind.Number),
                IrPrimitiveKind.Boolean => new LiteralExpressionNode(false, LiteralKind.Boolean),
                _ => null
            },
            _ => null
        };
    }

    /// <summary>
    /// Получает формат printf спецификатора для UE типа (для FString::Printf)
    /// </summary>
    public string GetPrintfSpecifier(IrType irType)
    {
        return irType switch
        {
            IrPrimitiveType p => p.PrimitiveKind switch
            {
                IrPrimitiveKind.String => "%s",
                IrPrimitiveKind.Uuid => "%s",
                IrPrimitiveKind.Integer => "%d",
                IrPrimitiveKind.Long => "%lld",
                IrPrimitiveKind.Number => "%f",
                IrPrimitiveKind.Boolean => "%s",
                _ => "%s"
            },
            IrModelReference => "%s",
            _ => "%s"
        };
    }

    /// <summary>
    /// Определяет нужен ли оператор разыменования (*) при передаче в FString::Printf
    /// </summary>
    public bool NeedsDereference(IrType irType)
    {
        return irType switch
        {
            IrPrimitiveType p => p.PrimitiveKind is IrPrimitiveKind.String,
            IrModelReference => true,
            _ => false
        };
    }

    /// <summary>
    /// Является ли IR тип файловым/бинарным (TArray&lt;uint8&gt; в UE).
    /// Используется для генерации AddFile в multipart/form-data.
    /// Делегирует общей реализации Core (IrTypeQueries.IsFileOrBinary).
    /// </summary>
    public static bool IsFileOrBinaryType(IrType irType) => IrTypeQueries.IsFileOrBinary(irType);

    /// <summary>
    /// Является ли тип FGuid (требует промежуточную переменную с DigitsWithHyphens).
    /// </summary>
    public bool IsGuidType(IrType irType)
    {
        return irType is IrPrimitiveType p && p.PrimitiveKind == IrPrimitiveKind.Uuid;
    }

    /// <summary>
    /// Создаёт SimpleTypeNode
    /// </summary>
    private static SimpleTypeNode SimpleType(string name, bool isPrimitive = false)
    {
        return new SimpleTypeNode(new IdentifierNode(name), isPrimitive: isPrimitive);
    }

    /// <summary>
    /// Создаёт GenericTypeNode с одним аргументом типа
    /// </summary>
    private static GenericTypeNode GenericType(string name, TypeNode typeArg)
    {
        return new GenericTypeNode(new IdentifierNode(name), new TypeNode[] { typeArg });
    }
}
