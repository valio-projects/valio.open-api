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

        // The success payload can be absent, explicitly null or populated.
        var successResponse = FindSuccessResponse(operation);
        if (successResponse?.Type != null)
        {
            fields.Add(new UPropertyFieldNode(
                name: new IdentifierNode("SuccessBody"),
                type: _typeMapper.MapType(successResponse.Type),
                specifiers: UPropertySpecifiers.ResultField(category),
                defaultValue: _typeMapper.BuildDefaultValue(successResponse.Type),
                documentation: new CommentNode(
                    $"@brief Success response body.\n@details Check IsSuccess() and the body-bearing status ({successResponse.StatusCode}) before use.",
                    CommentKind.MultiLine)));
            requiresJsonValue |= AddPresence(fields, category, "SuccessBody", successResponse.Type);
        }

        // Distinct success payloads and every declared error use their own reflected slots.
        var otherResponses = operation.Responses.Where(response => !response.StatusCode.StartsWith('2') ||
            response.Type != null && ResponseField(operation, response) != "SuccessBody").ToArray();
        foreach (var r in otherResponses)
        {
            var fieldName = _naming.ResultBodyFieldName(r.StatusCode);
            var bodyType = r.Type != null ? _typeMapper.MapType(r.Type) : new SimpleTypeNode(new IdentifierNode("FString"));
            fields.Add(new UPropertyFieldNode(
                name: new IdentifierNode(fieldName),
                type: bodyType,
                specifiers: UPropertySpecifiers.ResultField(category),
                defaultValue: r.Type is null ? null : _typeMapper.BuildDefaultValue(r.Type),
                documentation: new CommentNode(
                    $"@brief Response body for {r.StatusCode}.\n@details Valid when StatusCode is {r.StatusCode}.{(string.IsNullOrWhiteSpace(r.Description) ? "" : $" {r.Description}")}",
                    CommentKind.MultiLine)));
            if (r.Type is { } type)
                requiresJsonValue |= AddPresence(fields, category, fieldName, type);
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
        var referenced = new Dictionary<string, string>(StringComparer.Ordinal);
        if (successResponse?.Type is { } successType)
            CppTypeReferenceCollector.CollectOriginalNames(successType, referenced);
        foreach (var response in otherResponses)
            if (response.Type is { } otherType)
                CppTypeReferenceCollector.CollectOriginalNames(otherType, referenced);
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

    /// <summary>Determines whether two representations can share one reflected result slot.</summary>
    /// <param name="primary">The schema used to declare the field.</param>
    /// <param name="actual">The schema selected for this status and media type.</param>
    /// <returns>True when the same value and presence layout can retain both payloads.</returns>
    internal static bool CompatiblePayload(IrType primary, IrType actual) =>
        primary.Equals(actual) || IrTypeComparer.AreSemanticallyEqual(primary.WithConstraints(null),
            actual.WithConstraints(null), ignorePresence: false);

    /// <summary>Finds the response providing the existing success field's type.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <returns>The first 2xx response with a payload, or null.</returns>
    private static IrResponse? FindSuccessResponse(IrOperation operation)
    {
        return operation.Responses.FirstOrDefault(r =>
            r.StatusCode.StartsWith('2') && r.Type != null);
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
