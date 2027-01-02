using System.Globalization;
using ValIO.Core.Ast.Builders;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Ast.Nodes.UE;
using ValIO.Generators.Cpp.Ast.Nodes.UE.Specifiers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Services;

namespace ValIO.Generators.Cpp.Ast.Builders;

/// <summary>Builds Unreal result headers with shared document declaration indexes.</summary>
public sealed class UEResultAstBuilder : AstBuilderBase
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
    public UEResultAstBuilder(UETypeMapper typeMapper, UENamingConvention naming, CppGenerationOptions options, IrDocumentContext documentContext) : base(documentContext)
    {
        _typeMapper = typeMapper ?? throw new ArgumentNullException(nameof(typeMapper));
        if (!ReferenceEquals(typeMapper.DocumentContext, documentContext))
            throw new ArgumentException("The mapper and builder must share a document context.", nameof(typeMapper));
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Builds the operation header using this document's enum references.</summary>
    /// <param name="operation">The operation contract to emit.</param>
    /// <param name="clientName">The owning client's generated name.</param>
    /// <returns>The generated Unreal header AST.</returns>
    /// <exception cref="NotSupportedException">A payload cannot be represented by an Unreal property.</exception>
    public CppHeaderFileNode Build(IrOperation operation, string clientName)
    {
        operation = _typeMapper.ResolveOperation(operation);
        var enumNames = EnumNames;
        var resultName = _naming.ResultStructName(operation.MethodName);
        // File name uses the ORIGINAL (pre-affix) method name so the emitted file/include doesn't change with affixes.
        var fileName = _naming.ResultFileName(operation.OriginalMethodName);
        var category = _naming.OperationTypeCategory(_options.BlueprintCategory, clientName, operation.MethodName);

        var fields = new List<UPropertyFieldNode>();

        var requiresJsonValue = false;
        fields.Add(new UPropertyFieldNode(
            name: new IdentifierNode("StatusCode"),
            type: new SimpleTypeNode(new IdentifierNode("int32"), isPrimitive: true),
            specifiers: UPropertySpecifiers.ResultField(category),
            defaultValue: new LiteralExpressionNode(0, LiteralKind.Number),
            documentation: new CommentNode("@brief HTTP status code.\n@details IsSuccess() also checks transport completion.", CommentKind.MultiLine)));

        // Raw transport metadata is available even when DTO decoding failed.
        fields.Add(new UPropertyFieldNode(
            name: new IdentifierNode("Response"),
            type: new SimpleTypeNode(new IdentifierNode("FValIOResponse")),
            specifiers: UPropertySpecifiers.ResultField(category),
            documentation: new CommentNode("@brief Raw HTTP response.\n@details Contains StatusCode, headers, body.", CommentKind.MultiLine)));

        // Every representation uses the same reflected type, presence and include rules.
        var referenced = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, type, documentation) in PayloadFields(operation))
        {
            fields.Add(new UPropertyFieldNode(
                name: new IdentifierNode(name),
                type: type is null ? new SimpleTypeNode(new("FString")) : _typeMapper.MapType(type),
                specifiers: UPropertySpecifiers.ResultField(category),
                defaultValue: type is null ? null : _typeMapper.BuildDefaultValue(type),
                documentation: new CommentNode(documentation, CommentKind.MultiLine)));
            if (type is null) continue;
            requiresJsonValue |= AddPresence(fields, category, name, type);
            CppTypeReferenceCollector.CollectOriginalNames(type, referenced);
        }

        fields.Add(new UPropertyFieldNode(
            name: new IdentifierNode("ValidationError"),
            type: new SimpleTypeNode(new IdentifierNode("FString")),
            specifiers: UPropertySpecifiers.ResultField(category),
            documentation: new CommentNode(
                "@brief Schema path and failed check, without the offending value. Empty when validation passed.",
                CommentKind.MultiLine)));

        // The runtime response owns the success predicate.
        var isSuccessMethod = new CppFreeFunctionNode(
            name: new IdentifierNode("IsSuccess"),
            returnType: new SimpleTypeNode(new IdentifierNode("bool"), isPrimitive: true),
            isDeclarationOnly: false);

        var structNode = new UStructDeclarationNode(
            name: new IdentifierNode(resultName),
            specifiers: new UStructSpecifiers { BlueprintType = true, Category = category },
            fields: fields,
            inlineMethods: new[] { isSuccessMethod },
            documentation: new CommentNode(DoxygenCommentBuilder.BuildResultStructDocumentation(operation, resultName), CommentKind.MultiLine));

        var includes = new List<CppIncludeDirectiveNode>();
        if (_options.AddUnrealEngineIncludesInHeaders)
            includes.Add(new("CoreMinimal.h"));
        includes.Add(new(_options.ValIOResponseIncludePath));
        if (requiresJsonValue)
            includes.Add(new("Serialization/ValIOJsonValue.h"));

        // Container element types and nullable wrappers need their declarations before UHT sees the field.
        foreach (var (name, original) in referenced)
        {
            var path = enumNames.Contains(name)
                ? _naming.EnumIncludePathFromEndpoint(original)
                : _naming.ModelIncludePathFromEndpoint(original);
            includes.Add(new CppIncludeDirectiveNode(path));
        }

        // UHT requires the generated header to be the final include.
        includes.Add(new CppIncludeDirectiveNode(fileName.Replace(".h", _options.GeneratedHeaderSuffix)));

        return new CppHeaderFileNode(
            fileName: fileName,
            headerComment: _options.Copyright != null ? new CommentNode(_options.Copyright, CommentKind.MultiLine) : null,
            includes: includes,
            declarations: new AstNode[] { structNode });
    }

    /// <summary>Enumerates the existing status fields and any representations requiring separate storage.</summary>
    /// <param name="operation">The operation with its projected Unreal payload schemas.</param>
    /// <returns>Each reflected field once, with a null schema for raw text without a declared type.</returns>
    private IEnumerable<(string Name, IrType? Type, string Documentation)> PayloadFields(IrOperation operation)
    {
        if (FindSuccessResponse(operation) is { } success)
            yield return ("SuccessBody", success.Type,
                $"@brief Success response body.\n@details Check IsSuccess() and the body-bearing status ({success.StatusCode}) before use.");

        foreach (var response in operation.Responses)
        {
            if (!UEResponseStatus.CanHaveBody(operation, response)) continue;
            var status = response.StatusCode;
            var target = ResponseField(operation, response);
            if (target != "SuccessBody" && (response.Type is not null || !status.StartsWith('2')))
            {
                var description = string.IsNullOrWhiteSpace(response.Description) ? "" : $" {response.Description}";
                yield return (target, response.Type,
                    $"@brief Response body for {status}.\n@details Valid when StatusCode is {status}.{description}");
            }

            if (response.MediaTypes.Count < 2) continue;
            for (var index = 0; index < response.MediaTypes.Count; index++)
            {
                var field = MediaField(response, target, index);
                if (field == target) continue;
                var media = response.MediaTypes[index];
                yield return (field, media.Type, $"@brief Response body for {status} with content type {media.Name}.");
            }
        }
    }

    /// <summary>Exposes the decoded payload state without requiring a sentinel value in the native field.</summary>
    /// <param name="fields">The result struct's reflected fields.</param>
    /// <param name="category">The Blueprint category used by the payload.</param>
    /// <param name="name">The native field holding decoded data.</param>
    /// <param name="type">The response schema including optional and nullable wrappers.</param>
    /// <returns>Whether a reflected field needs the plugin JSON value header.</returns>
    /// <exception cref="NotSupportedException">The generated presence field exceeds Unreal's naming limits.</exception>
    private static bool AddPresence(List<UPropertyFieldNode> fields, string category, string name, IrType type)
    {
        var presence = UETypeMapper.PresenceName(name, type, required: true);
        if (presence is null)
            return UETypeMapper.RequiresJsonValueHeader(type);
        fields.Add(new UPropertyFieldNode(
            name: new IdentifierNode(presence),
            type: new SimpleTypeNode(new("EValIOFieldPresence")),
            specifiers: new UPropertySpecifiers
            {
                Transient = true, BlueprintReadOnly = true, Category = category,
                Meta = new Dictionary<string, string> { ["DisplayName"] = $"{name} Presence", ["DisplayAfter"] = name }
            },
            defaultValue: new MemberAccessExpressionNode(new IdentifierExpressionNode(new("EValIOFieldPresence")),
                new("Missing"), useScopeOperator: true),
            documentation: new CommentNode($"@brief Presence of {name} after successful decoding.", CommentKind.MultiLine)));
        return true;
    }

    /// <summary>Determines whether an operation declares a successful response with a payload.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <returns>True when the generated result includes a success field.</returns>
    public bool HasSuccessBody(IrOperation operation)
    {
        return FindSuccessResponse(operation)?.Type != null;
    }

    /// <summary>Keeps the original success slot for compatible response declarations with status-specific guards.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="response">The exact or range response to decode.</param>
    /// <returns>The reflected field that can retain this status's payload and presence state.</returns>
    internal string ResponseField(IrOperation operation, IrResponse response)
    {
        if (response.StatusCode.StartsWith('2') && response.Type is { } actual &&
            FindSuccessResponse(operation)?.Type is { } primary &&
            CompatiblePayload(primary, actual))
            return "SuccessBody";
        return _naming.ResultBodyFieldName(response.StatusCode);
    }

    /// <summary>Selects the result property used by both the reflected header and the negotiated response decoder.</summary>
    /// <param name="response">The status declaration with each media type projected independently.</param>
    /// <param name="target">The primary property selected for this status.</param>
    /// <param name="index">The zero-based index of the representation in the declaration.</param>
    /// <returns>The primary property for compatible payloads, otherwise a status and media specific property.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The representation index is outside the declaration.</exception>
    internal static string MediaField(IrResponse response, string target, int index)
    {
        var media = response.MediaTypes[index];
        if (response.Type is null ? media.Type is null : media.Type is { } type && CompatiblePayload(response.Type, type))
            return target;

        // UHT compares names without case. Rank colliding MIME spellings by name, not declaration order.
        var stem = MediaStem(media.Name);
        var rank = 1;
        for (var other = 0; other < response.MediaTypes.Count; other++)
        {
            if (other == index) continue;
            var name = response.MediaTypes[other].Name;
            if (!stem.Equals(MediaStem(name), StringComparison.OrdinalIgnoreCase)) continue;
            var order = StringComparer.OrdinalIgnoreCase.Compare(name, media.Name);
            if (order == 0) order = string.CompareOrdinal(name, media.Name);
            if (order < 0 || order == 0 && other < index) rank++;
        }
        var prefix = target == "SuccessBody" ? "Body" + response.StatusCode : target;
        var field = prefix + "As" + stem;
        return rank == 1 ? field : field + "_" + rank.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Converts the parameter-free MIME type into a legal Unreal identifier component.</summary>
    /// <param name="name">The original media type including optional parameters.</param>
    /// <returns>The same component for every spelling that differs only in casing or parameters.</returns>
    private static string MediaStem(string name) =>
        UEContractRules.Identifier(name.Split(';', 2)[0].Trim().ToLowerInvariant(), "Media");

    /// <summary>Determines whether two representations can share one reflected result slot.</summary>
    /// <param name="primary">The schema used to declare the field.</param>
    /// <param name="actual">The schema selected for this status and media type.</param>
    /// <returns>True when the same value and presence layout can retain both payloads.</returns>
    internal static bool CompatiblePayload(IrType primary, IrType actual) =>
        primary.Equals(actual) || IrTypeComparer.AreSemanticallyEqual(Storage(primary.WithConstraints(null)),
            Storage(actual.WithConstraints(null)), ignorePresence: false);

    /// <summary>Normalizes only Base64 aliases while retaining the original public format metadata.</summary>
    /// <param name="schema">A projected response schema.</param>
    /// <returns>Its comparable storage type, preserving optionals, nullable wrappers and raw bytes.</returns>
    private static IrType Storage(IrType schema) => schema switch
    {
        IrPrimitiveType primitive when UETypeMapper.IsByteString(primitive) => new IrPrimitiveType(primitive) { Format = "byte" },
        IrNullableType optional => new IrNullableType(optional) { InnerType = Storage(optional.InnerType) },
        IrOptionalType optional => new IrOptionalType(optional) { InnerType = Storage(optional.InnerType) },
        IrArrayType array => new IrArrayType(array) { ElementType = Storage(array.ElementType) },
        IrDictionaryType map => new IrDictionaryType(map) { KeyType = Storage(map.KeyType), ValueType = Storage(map.ValueType) },
        _ => schema
    };

    /// <summary>Finds the response providing the existing success field's type.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <returns>The first 2xx response with a payload, or null.</returns>
    private static IrResponse? FindSuccessResponse(IrOperation operation)
    {
        return operation.Responses.FirstOrDefault(r =>
            r.StatusCode.StartsWith('2') && r.Type != null && UEResponseStatus.CanHaveBody(operation, r));
    }

    /// <summary>Collects declared non-success response bodies in schema order.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <returns>Non-2xx declarations including ranges and the default response.</returns>
    public static IReadOnlyList<IrResponse> GetNonSuccessResponses(IrOperation operation)
    {
        return operation.Responses
            .Where(r => !r.StatusCode.StartsWith('2'))
            .ToList();
    }
}
