using ValIO.Core.Ast.Builders;
using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Ast.Nodes.UE;
using ValIO.Generators.Cpp.Ast.Nodes.UE.Specifiers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Services;

namespace ValIO.Generators.Cpp.Ast.Builders;

/// <summary>Builds Unreal endpoint artifacts with shared document declaration indexes.</summary>
public sealed class UEApiAstBuilder : AstBuilderBase
{
    /// <summary>Maps types using the shared document context.</summary>
    private readonly UETypeMapper _typeMapper;
    /// <summary>Supplies Unreal identifier and path naming.</summary>
    private readonly UENamingConvention _naming;
    /// <summary>Supplies the selected Unreal generation options.</summary>
    private readonly CppGenerationOptions _options;
    /// <summary>Classifies typed operation response contracts.</summary>
    private readonly UEResultAstBuilder _resultBuilder;

    /// <summary>Identifies the option that enables static labels for the Unreal HTTP runtime.</summary>
    /// <value>The enabled option name, or <see langword="null"/> when the runtime should receive no labels.</value>
    private string? TraceMetadataOption => _options.TransportDiagnostics ? "transportDiagnostics"
        : _options.EmitHttpTelemetry ? "emitHttpTelemetry" : null;

    /// <summary>Requires one document context shared with the type mapper.</summary>
    /// <param name="typeMapper">The document-aware Unreal type mapper.</param>
    /// <param name="naming">The Unreal identifier and file naming rules.</param>
    /// <param name="options">The Unreal generation options.</param>
    /// <param name="resultBuilder">The result builder used for response classification.</param>
    /// <param name="documentContext">The mandatory finalized document indexes.</param>
    /// <exception cref="ArgumentNullException">A dependency is null.</exception>
    /// <exception cref="ArgumentException">The mapper belongs to a different document context.</exception>
    public UEApiAstBuilder(
        UETypeMapper typeMapper,
        UENamingConvention naming,
        CppGenerationOptions options,
        UEResultAstBuilder resultBuilder,
        IrDocumentContext documentContext) : base(documentContext)
    {
        _typeMapper = typeMapper ?? throw new ArgumentNullException(nameof(typeMapper));
        if (!ReferenceEquals(typeMapper.DocumentContext, documentContext))
            throw new ArgumentException("The mapper and builder must share a document context.", nameof(typeMapper));
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _resultBuilder = resultBuilder ?? throw new ArgumentNullException(nameof(resultBuilder));
    }

    /// <summary>Builds an endpoint header and source using the shared model lookup.</summary>
    /// <param name="client">The owning client contract.</param>
    /// <param name="operation">The endpoint operation contract.</param>
    /// <returns>The endpoint declaration and implementation ASTs.</returns>
    /// <exception cref="InvalidOperationException">An enabled trace label is unsafe for the Unreal runtime.</exception>
    /// <exception cref="NotSupportedException">The operation uses an unsupported request representation.</exception>
    public (CppHeaderFileNode Header, CppSourceFileNode Source) BuildEndpoint(
        IrClient client,
        IrOperation operation)
    {
        operation = _typeMapper.ResolveOperation(operation);
        if (TraceMetadataOption is { } traceOption)
            UETraceMetadata.Validate(operation, traceOption);

        var validation = new UEValidationAstBuilder(_typeMapper, _naming,
            _naming.OperationLibraryClassName(client.Name, operation.MethodName));
        var checks = validation.RequestChecks(operation, HasMultipleParamGroups(operation)).ToArray();
        var header = BuildEndpointHeader(client, operation, checks.Length != 0);
        var source = BuildEndpointSource(client, operation, validation, checks);
        return (header, source);
    }

    /// <summary>Declares the endpoint library and typed Blueprint action.</summary>
    /// <param name="client">The owning client.</param>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="validates">Whether the operation needs a shared validation helper.</param>
    /// <returns>The reflected endpoint header.</returns>
    private CppHeaderFileNode BuildEndpointHeader(IrClient client, IrOperation operation, bool validates)
    {
        // File name uses the ORIGINAL (pre-affix) method name so the emitted file/include doesn't change with affixes.
        var headerFileName = _naming.EndpointHeaderFileName(operation.OriginalMethodName);
        var declarations = new List<AstNode>
        {
            BuildDelegateDeclaration(operation),
            BuildOperationLibraryClass(client.Name, operation, validates),
            BuildAsyncActionClass(client.Name, operation)
        };

        var includes = BuildEndpointHeaderIncludes(operation, headerFileName);
        var forwardDecls = BuildForwardDeclarations();
        var usingAliases = BuildUsingAliases();

        return new CppHeaderFileNode(
            fileName: headerFileName,
            headerComment: _options.Copyright != null ? new CommentNode(_options.Copyright, CommentKind.MultiLine) : null,
            includes: includes,
            forwardDeclarations: forwardDecls,
            usingAliases: usingAliases,
            declarations: declarations);
    }

    /// <summary>Collects native includes and method definitions for a single endpoint.</summary>
    /// <param name="client">The client that owns the endpoint.</param>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="validation">The operation's shared JSON branch validators.</param>
    /// <param name="checks">The ordered input guards.</param>
    /// <returns>The implementation file for the generated endpoint.</returns>
    /// <exception cref="NotSupportedException">The operation uses an unsupported request representation.</exception>
    private CppSourceFileNode BuildEndpointSource(
        IrClient client,
        IrOperation operation,
        UEValidationAstBuilder validation, IReadOnlyList<StatementNode> checks)
    {
        // File name + include path use the ORIGINAL (pre-affix) method name so emitted files/includes don't change with affixes.
        var sourceFileName = _naming.EndpointSourceFileName(operation.OriginalMethodName);
        // The source includes the public header by its module-relative path.
        var headerIncludePath = _naming.EndpointHeaderIncludePath(operation.OriginalMethodName);

        var includes = new List<CppIncludeDirectiveNode>
        {
            new(headerIncludePath),
            new(_options.ValIOClientIncludePath),
            new(_options.ValIORequestBuilderIncludePath),
            new("Blueprint/UValIORequestBuilder.h"),
            new(_options.ValIOMultipartFormDataIncludePath),
            new(_options.ValIOTypesIncludePath),
            new(_options.ValIOResponseIncludePath),
            new("Serialization/ValIOJsonSerializer.h"),
            new("Serialization/ValIOQueryStringBuilder.h"),
            new("Serialization/ValIOTemporal.h"),
            new("UObject/UnrealType.h"),
            new("Async/Async.h"),
            new("Misc/Base64.h"),
            new("Misc/Guid.h")
        };

        var libraryMembers = BuildOperationLibraryImplementations(client.Name, operation, validation, checks);
        if (operation.Responses.Any(response => response.Headers.Any(header => header.Type is not null) ||
            response.ContentTypes.Any(UETypeMapper.IsTextMedia) ||
            response.MediaTypes.Any(type => UETypeMapper.IsTextMedia(type.Name))))
        {
            includes.Add(new("Dom/JsonObject.h"));
            includes.Add(new("Dom/JsonValue.h"));
        }
        if (operation.Responses.Any(response => response.Headers.Any(header => header.ContentType is not null)))
            includes.Add(new(UETypeMapper.JsonValueHeader));
        if (_typeMapper.Rules.Header is { } rules)
            includes.Add(new(rules));
        if (validation.UsesSharedDecoders)
            includes.Add(new(_typeMapper.Rules.DecoderHeader));
        if (validation.UsesPattern)
        {
            includes.Add(new("Internationalization/Internationalization.h"));
            includes.Add(new("Internationalization/Regex.h"));
        }
        var asyncMembers = BuildAsyncActionImplementations(client.Name, operation);

        var sections = new List<CppSourceSection>
        {
            new("Response decoders and schema alternatives", wrapInAnonymousNamespace: true, validation.Matchers),
            new("Operation Library", wrapInAnonymousNamespace: false, libraryMembers),
            new("Blueprint async actions", wrapInAnonymousNamespace: false, asyncMembers)
        };

        return new CppSourceFileNode(
            fileName: sourceFileName,
            headerComment: _options.Copyright != null ? new CommentNode(_options.Copyright, CommentKind.MultiLine) : null,
            includes: includes,
            sections: sections);
    }

    // ===== Include building =====

    private List<CppIncludeDirectiveNode> BuildEndpointHeaderIncludes(IrOperation operation, string headerFileName)
    {
        var includes = new List<CppIncludeDirectiveNode>();

        if (_options.AddUnrealEngineIncludesInHeaders)
        {
            includes.Add(new("CoreMinimal.h"));
            includes.Add(new("Async/Future.h"));
            includes.Add(new(_options.ValIOResponseIncludePath));
        }

        includes.Add(new(_options.BaseAsyncActionIncludePath));
        // Result/Params include paths use the ORIGINAL (pre-affix) method name so emitted includes don't change with affixes.
        includes.Add(new(_naming.ResultIncludePath(operation.OriginalMethodName)));
        includes.Add(new(_naming.ParamsIncludePath(operation.OriginalMethodName)));
        includes.Add(new(headerFileName.Replace(".h", _options.GeneratedHeaderSuffix)));

        return includes;
    }

    /// <summary>
    /// UE-макрос TEXT("...") — явная обёртка вызовом макроса: литерал String рендерится
    /// как обычная кавыченная строка, без платформенных обёрток рендера.
    /// </summary>
    private static CallExpressionNode UeText(string value) =>
        new CallExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode("TEXT")),
            [new LiteralExpressionNode(value, LiteralKind.String)]);

    private static List<CppForwardDeclarationNode> BuildForwardDeclarations()
    {
        return new List<CppForwardDeclarationNode>
        {
            new(CppForwardDeclarationKind.Class, new IdentifierNode("FValIOClient")),
            new(CppForwardDeclarationKind.Struct, new IdentifierNode("FValIOResponse")),
            new(CppForwardDeclarationKind.Class, new IdentifierNode("UValIORequestBuilder"))
        };
    }

    private static List<CppUsingAliasNode> BuildUsingAliases()
    {
        return new List<CppUsingAliasNode>
        {
            new(
                new IdentifierNode("FValIOClientRef"),
                new GenericTypeNode(
                    new IdentifierNode("TSharedRef"),
                    new TypeNode[] { new SimpleTypeNode(new IdentifierNode("FValIOClient")) }))
        };
    }

    /// <summary>
    /// Строит DECLARE_DYNAMIC_MULTICAST_DELEGATE_OneParam для операции
    /// </summary>
    private UDelegateDeclarationNode BuildDelegateDeclaration(IrOperation operation)
    {
        var delegateName = _naming.DelegateName(operation.MethodName);
        var resultTypeName = _naming.ResultStructName(operation.MethodName);

        return new UDelegateDeclarationNode(
            delegateName: new IdentifierNode(delegateName),
            parameters: new[]
            {
                new UDelegateParameter(
                    new SimpleTypeNode(new IdentifierNode(resultTypeName)),
                    new IdentifierNode("Result"))
            });
    }

    /// <summary>Declares the operation library with a stable two-argument native send entry point.</summary>
    /// <param name="clientName">The client that owns the library.</param>
    /// <param name="operation">The normalized operation contract.</param>
    /// <param name="validates">Whether the shared validation entry points are required.</param>
    /// <returns>The reflected function library with its native request helpers.</returns>
    private UClassDeclarationNode BuildOperationLibraryClass(string clientName, IrOperation operation, bool validates)
    {
        var className = _naming.OperationLibraryClassName(clientName, operation.MethodName);
        var resultTypeName = _naming.ResultStructName(operation.MethodName);
        var paramsTypeName = _naming.ParamsStructName(operation.MethodName);
        var pathMethodName = _naming.PathMethodName(operation.MethodName);
        var category = _naming.OperationTypeCategory(_options.BlueprintCategory, clientName, operation.MethodName);

        var publicMembers = new List<AstNode>();
        var hasPathParams = operation.PathParameters.Count > 0;
        var (pathParamTypeName, pathParamName) = GetBuildPathUrlParamInfo(operation);

        // BuildPathUrl(Params | RouteParams)? -> FString (без параметра, если нет path params)
        var pathBuilderParams = hasPathParams
            ? new[] { new CppParameterNode(new IdentifierNode(pathParamName!), new SimpleTypeNode(new IdentifierNode(pathParamTypeName!)), isConst: true, isReference: true) }
            : Array.Empty<CppParameterNode>();
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode(pathMethodName),
            returnType: new SimpleTypeNode(new IdentifierNode("FString")),
            parameters: pathBuilderParams,
            specifiers: UFunctionSpecifiers.PathBuilder($"{category}|Path", FormatDisplayName(pathMethodName)),
            isStatic: true,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildBuildPathUrlDocumentation(operation, pathParamTypeName), CommentKind.MultiLine)));

        // Parse(Response) -> FResult
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("Parse"),
            returnType: new SimpleTypeNode(new IdentifierNode(resultTypeName)),
            parameters: new[]
            {
                new CppParameterNode(
                    new IdentifierNode("Response"),
                    new SimpleTypeNode(new IdentifierNode("FValIOResponse")),
                    isConst: true, isReference: true)
            },
            specifiers: new UFunctionSpecifiers { BlueprintPure = true, Category = $"{category}|Parse" },
            isStatic: true,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildParseDocumentation(operation, resultTypeName), CommentKind.MultiLine)));

        // Native Build validates before returning a builder to the caller.
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("Build"),
            returnType: new SimpleTypeNode(new IdentifierNode("FValIORequestBuilder")),
            parameters: new[]
            {
                new CppParameterNode(new IdentifierNode("Params"), new SimpleTypeNode(new IdentifierNode(paramsTypeName)), isConst: true, isReference: true)
            },
            specifiers: new UFunctionSpecifiers(),
            isStatic: true,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildBuildDocumentation(operation, paramsTypeName), CommentKind.MultiLine)));

        // BuildRequestBuilder(Params) -> UValIORequestBuilder* (Blueprint)
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("BuildRequestBuilder"),
            returnType: new CppQualifiedTypeNode(new SimpleTypeNode(new IdentifierNode("UValIORequestBuilder")), isPointer: true),
            parameters: new[]
            {
                new CppParameterNode(new IdentifierNode("Params"), new SimpleTypeNode(new IdentifierNode(paramsTypeName)), isConst: true, isReference: true)
            },
            specifiers: UFunctionSpecifiers.BuildRequestBuilder($"{category}|Build", "Build Request Builder"),
            isStatic: true,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildBuildRequestBuilderDocumentation(operation, paramsTypeName), CommentKind.MultiLine)));

        // A default argument would change the function pointer type used by native callers.
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("Send"),
            returnType: new GenericTypeNode(new IdentifierNode("TFuture"), new TypeNode[] { new SimpleTypeNode(new IdentifierNode(resultTypeName)) }),
            parameters: SendParameters(paramsTypeName, false),
            specifiers: new UFunctionSpecifiers(),
            isStatic: true,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildSendDocumentation(operation, resultTypeName, paramsTypeName, className), CommentKind.MultiLine)));

        publicMembers.Add(new UFunctionDeclarationNode(
            name: new("SendWithRequestId"),
            returnType: new GenericTypeNode(new("TFuture"), [new SimpleTypeNode(new(resultTypeName))]),
            parameters: SendParameters(paramsTypeName, true, declaration: true),
            isStatic: true,
            documentation: new CommentNode("@brief Sends with the Blueprint action's request ID, cancellation handle and state observer.", CommentKind.MultiLine)));

        var helpers = new List<AstNode>();
        if (validates)
        {
            helpers.Add(new UFunctionDeclarationNode(new("Validate"), DiagnosticType(),
                parameters: [ParamsArgument(paramsTypeName)], isStatic: true));
            helpers.Add(new UFunctionDeclarationNode(new("SetRequestMetadata"),
                parameters: [MetadataArgument()], isStatic: true));
        }
        return new UClassDeclarationNode(
            name: new IdentifierNode(className),
            specifiers: UClassSpecifiers.PathsLibrary(category),
            apiMacro: _options.ModuleApiMacro,
            baseTypes: new TypeNode[] { new SimpleTypeNode(new IdentifierNode("UBlueprintFunctionLibrary")) },
            publicMembers: publicMembers,
            protectedMembers: helpers,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildLibraryClassDocumentation(operation, clientName), CommentKind.MultiLine));
    }

    /// <summary>
    /// Builds the Blueprint async action and lets the runtime handle expired world contexts.
    /// </summary>
    /// <param name="clientName">The client that owns the generated operation.</param>
    /// <param name="operation">The operation to expose to Blueprint.</param>
    /// <returns>The asynchronous action declaration.</returns>
    private UClassDeclarationNode BuildAsyncActionClass(string clientName, IrOperation operation)
    {
        var className = _naming.AsyncActionClassName(clientName, operation.MethodName);
        var delegateName = _naming.DelegateName(operation.MethodName);
        var resultTypeName = _naming.ResultStructName(operation.MethodName);
        var paramsTypeName = _naming.ParamsStructName(operation.MethodName);
        var category = _naming.OperationTypeCategory(_options.BlueprintCategory, clientName, operation.MethodName);

        var publicMembers = new List<AstNode>();
        var protectedMembers = new List<AstNode>();

        // UPROPERTY(BlueprintAssignable) delegate OnCompleted
        publicMembers.Add(new UPropertyFieldNode(
            name: new IdentifierNode("OnCompleted"),
            type: new SimpleTypeNode(new IdentifierNode(delegateName)),
            specifiers: UPropertySpecifiers.AssignableDelegate("On Completed")));

        // UPROPERTY(BlueprintReadOnly) LastResult
        publicMembers.Add(new UPropertyFieldNode(
            name: new IdentifierNode("LastResult"),
            type: new SimpleTypeNode(new IdentifierNode(resultTypeName)),
            specifiers: UPropertySpecifiers.ResultField(category)));

        // UFUNCTION(BlueprintCallable) static factory method
        var factoryParams = new List<CppParameterNode>
        {
            new(new IdentifierNode("WorldContextObject"),
                new SimpleTypeNode(new IdentifierNode("UObject")),
                isPointer: true),
            new(new IdentifierNode("ClientName"),
                new SimpleTypeNode(new IdentifierNode("FString")),
                isConst: true, isReference: true),
            new(new IdentifierNode("Params"),
                new SimpleTypeNode(new IdentifierNode(paramsTypeName)),
                isConst: true, isReference: true)
        };

        var displayName = FormatDisplayName(operation.MethodName);
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode(operation.MethodName),
            returnType: new CppQualifiedTypeNode(new SimpleTypeNode(new IdentifierNode(className)), isPointer: true),
            parameters: factoryParams,
            specifiers: UFunctionSpecifiers.AsyncFactory(category, displayName),
            isStatic: true,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildAsyncFactoryDocumentation(operation, paramsTypeName), CommentKind.MultiLine)));

        // virtual void Activate() override;
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("Activate"),
            returnType: new SimpleTypeNode(new IdentifierNode("void"), isPrimitive: true),
            isVirtual: true, isOverride: true));

        // void Complete(const Result& Result);
        publicMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("Complete"),
            returnType: new SimpleTypeNode(new IdentifierNode("void"), isPrimitive: true),
            parameters: new[]
            {
                new CppParameterNode(
                    new IdentifierNode("Result"),
                    new SimpleTypeNode(new IdentifierNode(resultTypeName)),
                    isConst: true, isReference: true)
            }));

        // protected: GetWorldContext, GetClientName (override from UValIOAsyncActionBase)
        var stateIdent = new IdentifierExpressionNode(new IdentifierNode("State"));
        var worldContextGet = new CallExpressionNode(
            new MemberAccessExpressionNode(
                new MemberAccessExpressionNode(stateIdent, new IdentifierNode("WorldContext")),
                new IdentifierNode("Get")),
            ImmutableList<ExpressionNode>.Empty);
        var getWorldContextBody = new BlockNode(new StatementNode[]
        {
            new ReturnStatementNode(worldContextGet)
        });
        protectedMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("GetWorldContext"),
            returnType: new CppQualifiedTypeNode(new SimpleTypeNode(new IdentifierNode("UObject")), isPointer: true),
            isVirtual: true, isOverride: true, isConst: true,
            body: getWorldContextBody));

        var clientNameAccess = new MemberAccessExpressionNode(stateIdent, new IdentifierNode("ClientName"));
        protectedMembers.Add(new UFunctionDeclarationNode(
            name: new IdentifierNode("GetClientName"),
            returnType: new SimpleTypeNode(new IdentifierNode("FString")),
            isVirtual: true, isOverride: true, isConst: true,
            body: new BlockNode(new StatementNode[] { new ReturnStatementNode(clientNameAccess) })));

        // The base can complete locally before the operation lambda runs, including cancellation before activation.
        protectedMembers.Add(new UFunctionDeclarationNode(
            name: new("GetLocalRequestMeta"),
            returnType: new SimpleTypeNode(new("FValIORequestMeta")),
            isVirtual: true, isOverride: true, isConst: true,
            body: new BlockNode([
                .. UEValidationAstBuilder.LocalRequestMeta(operation.MethodName, new CallExpressionNode(Id("GetRequestId"))),
                new ReturnStatementNode(Id("Meta"))
            ])));

        // public: State field
        var stateType = new GenericTypeNode(
            new IdentifierNode("FValIOAsyncState"),
            new TypeNode[] { new SimpleTypeNode(new IdentifierNode(paramsTypeName)) });

        publicMembers.Add(new UPropertyFieldNode(
            name: new IdentifierNode("State"),
            type: stateType,
            documentation: new CommentNode("@brief Internal state for NewAsyncObject.\n@details Used by UValIOAsyncActionBase::NewAsyncObject.", CommentKind.MultiLine),
            skipUProperty: true));

        return new UClassDeclarationNode(
            name: new IdentifierNode(className),
            specifiers: UClassSpecifiers.AsyncAction(category),
            apiMacro: _options.ModuleApiMacro,
            baseTypes: new TypeNode[] { new SimpleTypeNode(new IdentifierNode(_options.BaseAsyncActionClassName)) },
            publicMembers: publicMembers,
            protectedMembers: protectedMembers,
            documentation: new CommentNode(DoxygenCommentBuilder.BuildAsyncClassDocumentation(operation, clientName), CommentKind.MultiLine));
    }

    // ===== Source (.cpp) building methods =====

    /// <summary>Builds native helpers shared by standalone and Blueprint call sites.</summary>
    /// <param name="clientName">The client that owns the library.</param>
    /// <param name="operation">The operation to implement.</param>
    /// <param name="validation">The operation's shared JSON branch validators.</param>
    /// <param name="checks">The ordered input guards.</param>
    /// <returns>Implementations in declaration order.</returns>
    /// <exception cref="NotSupportedException">The operation uses an unsupported request representation.</exception>
    private List<AstNode> BuildOperationLibraryImplementations(
        string clientName,
        IrOperation operation,
        UEValidationAstBuilder validation, IReadOnlyList<StatementNode> checks)
    {
        var libraryClassName = _naming.OperationLibraryClassName(clientName, operation.MethodName);
        var pathMethodName = _naming.PathMethodName(operation.MethodName);
        var resultTypeName = _naming.ResultStructName(operation.MethodName);
        var paramsTypeName = _naming.ParamsStructName(operation.MethodName);
        var implementations = new List<AstNode>();

        // Path implementation
        implementations.Add(BuildPathMethodImplementationForLibrary(libraryClassName, operation));

        // Parse implementation
        implementations.Add(BuildParseMethodImplementation(libraryClassName, operation, validation));

        var validates = checks.Count != 0;
        if (validates)
        {
            implementations.Add(new CppAsyncFactoryImplementationNode(new(libraryClassName), new("Validate"), DiagnosticType(),
                [ParamsArgument(paramsTypeName)], UEConditionLocals.Rewrite(new BlockNode([
                    .. checks, new ReturnStatementNode(new LiteralExpressionNode(null, LiteralKind.Null))
                ]))));
            implementations.Add(new CppAsyncFactoryImplementationNode(new(libraryClassName), new("SetRequestMetadata"),
                new SimpleTypeNode(new("void"), isPrimitive: true), [MetadataArgument()], new BlockNode(RequestMetadata(operation))));
        }
        implementations.Add(BuildBuildMethodImplementation(libraryClassName, pathMethodName, operation, ModelsByName, validates));

        // BuildRequestBuilder implementation
        implementations.Add(BuildBuildRequestBuilderMethodImplementation(libraryClassName, paramsTypeName));

        implementations.Add(new CppAsyncFactoryImplementationNode(
            className: new(libraryClassName), methodName: new("Send"),
            returnType: new GenericTypeNode(new("TFuture"), [new SimpleTypeNode(new(resultTypeName))]),
            parameters: SendParameters(paramsTypeName, false),
            body: new BlockNode([new ReturnStatementNode(new CallExpressionNode(Id("SendWithRequestId"),
                [Id("Client"), Id("Params"), new CallExpressionNode(Id("FGuid")), new LiteralExpressionNode(null, LiteralKind.Null)]))])));
        implementations.Add(BuildSendMethodImplementation(libraryClassName, resultTypeName, paramsTypeName));

        return implementations;
    }

    /// <summary>
    /// Строит реализацию метода Path для OperationLibrary
    /// </summary>
    private CppPathBuilderImplementationNode BuildPathMethodImplementationForLibrary(string libraryClassName, IrOperation operation)
    {
        var pathMethodName = _naming.PathMethodName(operation.MethodName);
        var (parameters, body) = BuildPathMethodParametersAndBody(operation);
        return new CppPathBuilderImplementationNode(
            className: new IdentifierNode(libraryClassName),
            methodName: new IdentifierNode(pathMethodName),
            parameters: parameters,
            body: body);
    }

    /// <summary>Builds a route from trusted path punctuation and individually escaped wire values.</summary>
    /// <param name="operation">The unexpanded OpenAPI route with its declared parameters.</param>
    /// <returns>The flat or grouped argument and the expressions that assemble the request path.</returns>
    /// <exception cref="NotSupportedException">The operation uses an unsupported route parameter shape.</exception>
    private (List<CppParameterNode> Parameters, BlockNode Body) BuildPathMethodParametersAndBody(IrOperation operation)
    {
        var (typeName, parameterName) = GetBuildPathUrlParamInfo(operation);
        var parameters = new List<CppParameterNode>();
        if (typeName is not null && parameterName is not null)
            parameters.Add(new(new(parameterName), new SimpleTypeNode(new(typeName)), isConst: true, isReference: true));

        var statements = new List<StatementNode>();
        var segments = new Dictionary<string, ExpressionNode>(StringComparer.Ordinal);
        var route = OpenApiPathExpressionBuilder.Build(operation, parameter =>
        {
            if (segments.TryGetValue(parameter.OriginalName, out var existing))
                return existing;

            var field = new MemberAccessExpressionNode(Id(parameterName!), new(_naming.FieldName(parameter.Name)));
            var segment = Id("Segment" + segments.Count);
            var prefix = parameter.Style switch
            {
                null or IrParameterStyle.Simple => string.Empty,
                IrParameterStyle.Label => ".",
                IrParameterStyle.Matrix => ";" + Uri.EscapeDataString(parameter.OriginalName) + "=",
                _ => throw new NotSupportedException("Unreal path parameters require simple, label or matrix style.")
            };
            var separator = parameter.Explode == true && prefix.Length > 0 ? prefix : ",";
            ExpressionNode text = UETypeMapper.ValueType(parameter.Type) is IrArrayType array
                ? Join(CollectStrings(statements, array, field, "Parts" + segments.Count, encode: true, escapeDots: separator == "."), separator)
                : EncodeComponent(WireText(parameter.Type, field));
            if (prefix.Length > 0)
                text = new BinaryExpressionNode(new CallExpressionNode(Id("FString"), [UeText(prefix)]), BinaryOperator.Add, text);
            statements.Add(new VariableDeclarationStatementNode(segment.Identifier,
                new CppQualifiedTypeNode(new SimpleTypeNode(new("FString")), isConst: true), text));
            segments.Add(parameter.OriginalName, segment);
            return segment;
        });

        ExpressionNode? url = null;
        foreach (var part in route.Parts)
        {
            var next = part is LiteralExpressionNode { Value: string literal }
                ? UeText(EscapePathLiteral(literal)) : part;
            url = url is null ? new CallExpressionNode(Id("FString"), [next])
                : new BinaryExpressionNode(url, BinaryOperator.Add, next);
        }
        statements.Add(new ReturnStatementNode(url ?? new CallExpressionNode(Id("FString"))));
        return (parameters, new BlockNode(statements));
    }

    /// <summary>Preserves RFC 3986 path punctuation and encoded octets while escaping raw UTF-8 bytes.</summary>
    /// <param name="literal">The static part of a path, excluding substituted arguments.</param>
    /// <returns>A path fragment ready for concatenation without a printf format string.</returns>
    /// <exception cref="NotSupportedException">The path contains an unmatched or undeclared placeholder.</exception>
    private static string EscapePathLiteral(string literal)
    {
        if (literal.Contains('{') || literal.Contains('}'))
            throw new NotSupportedException("Unreal path templates require a declaration for each placeholder.");
        var result = new System.Text.StringBuilder(literal.Length);
        var bytes = System.Text.Encoding.UTF8.GetBytes(literal);
        for (var i = 0; i < bytes.Length; i++)
        {
            var ch = (char)bytes[i];
            if (ch == '%' && i + 2 < bytes.Length && char.IsAsciiHexDigit((char)bytes[i + 1])
                && char.IsAsciiHexDigit((char)bytes[i + 2]))
            {
                result.Append(ch).Append((char)bytes[i + 1]).Append((char)bytes[i + 2]);
                i += 2;
            }
            else if (char.IsAsciiLetterOrDigit(ch) || "/-._~!$&'()*+,;=:@".Contains(ch))
                result.Append(ch);
            else
                result.Append('%').Append(bytes[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return result.ToString();
    }

    /// <summary>Encodes exactly one raw wire value, leaving template separators intact.</summary>
    /// <param name="value">The unescaped scalar in its HTTP representation.</param>
    /// <returns>The runtime UTF-8 percent-encoding call.</returns>
    private static CallExpressionNode EncodeComponent(ExpressionNode value) => new CallExpressionNode(
        new MemberAccessExpressionNode(Id("FValIOQueryStringBuilder"), new("EncodeComponent"), useScopeOperator: true), [value]);

    /// <summary>Maps a reflected enum to its declared wire literals before validation or HTTP encoding.</summary>
    /// <param name="declaration">The schema containing the wire values.</param>
    /// <param name="value">The reflected argument.</param>
    /// <param name="naming">The generated member naming convention.</param>
    /// <param name="literal">The desired string or numeric representation of an entry.</param>
    /// <param name="fallback">The fallback for an invalid native ordinal, which fails validation before dispatch.</param>
    /// <returns>A selection expression using the reflected enum members.</returns>
    internal static ExpressionNode EnumWireValue(IrEnum declaration, ExpressionNode value, UENamingConvention naming,
        Func<IrEnumValue, ExpressionNode> literal, ExpressionNode fallback)
    {
        var result = fallback;
        foreach (var entry in declaration.Values.Reverse())
        {
            var member = new MemberAccessExpressionNode(Id(naming.EnumName(declaration.Name)),
                new(naming.PropertyName(entry.Name)), useScopeOperator: true);
            result = new ConditionalExpressionNode(new BinaryExpressionNode(value, BinaryOperator.Equal, member), literal(entry), result);
        }
        return result;
    }

    /// <summary>Preserves the original wire spelling of a scalar, including enums with non-ordinal values.</summary>
    /// <param name="schema">The declared scalar type.</param>
    /// <param name="value">The expression yielding the reflected field.</param>
    /// <param name="element">Whether the field is an item in a reflected collection.</param>
    /// <returns>An expression convertible to FString.</returns>
    /// <exception cref="NotSupportedException">A compound value has no supported HTTP scalar representation.</exception>
    private ExpressionNode WireText(IrType schema, ExpressionNode value, bool element = false)
    {
        if (UETypeMapper.UsesJsonValue(schema, element))
            return new CallExpressionNode(new MemberAccessExpressionNode(value, new("ToWireString")));
        var type = UETypeMapper.ValueType(schema);
        if (type is IrModelReference reference && EnumsByName.TryGetValue(reference.ModelName, out var declaration))
            return EnumWireValue(declaration, value, _naming, entry => UeText(UETypeMapper.EnumText(entry)), UeText(string.Empty));
        return type switch
        {
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.DateTime or IrPrimitiveKind.Date or IrPrimitiveKind.Time } => value,
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean } => new ConditionalExpressionNode(value, UeText("true"), UeText("false")),
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long } =>
                new CallExpressionNode(Id("LexToString"), [value]),
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Number } => new CallExpressionNode(
                new MemberAccessExpressionNode(Id("FValIOJsonSerializer"), new("FormatNumber"), useScopeOperator: true), [value]),
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Uuid } => new CallExpressionNode(
                new MemberAccessExpressionNode(value, new("ToString")),
                [new MemberAccessExpressionNode(Id("EGuidFormats"), new("DigitsWithHyphens"), useScopeOperator: true)]),
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.ByteArray } => EncodeBytes(value),
            _ => throw new NotSupportedException("Unreal requires a scalar HTTP parameter or form field. Use multipart for files.")
        };
    }

    /// <summary>Encodes binary HTTP parameters for both wire validation and transmission.</summary>
    /// <param name="value">The native byte array.</param>
    /// <returns>The Base64 string that precedes location-specific escaping.</returns>
    internal static ExpressionNode EncodeBytes(ExpressionNode value) => new CallExpressionNode(
        new MemberAccessExpressionNode(Id("FBase64"), new("Encode"), useScopeOperator: true), [value]);

    /// <summary>Collects string representations in declaration order before joining or serializing an array.</summary>
    /// <param name="statements">The surrounding method statements.</param>
    /// <param name="array">The schema containing scalar elements.</param>
    /// <param name="value">The input collection.</param>
    /// <param name="localName">A unique local variable name.</param>
    /// <param name="encode">Whether route elements need encoding before the separator is inserted.</param>
    /// <param name="escapeDots">Whether an exploded label uses dots as separators between encoded values.</param>
    /// <returns>The local array reference.</returns>
    /// <exception cref="NotSupportedException">An array element is not a supported scalar.</exception>
    private IdentifierExpressionNode CollectStrings(List<StatementNode> statements, IrArrayType array, ExpressionNode value,
        string localName, bool encode = false, bool escapeDots = false)
    {
        var items = Id(localName);
        statements.Add(new VariableDeclarationStatementNode(items.Identifier,
            new GenericTypeNode(new("TArray"), [new SimpleTypeNode(new("FString"))])));
        var text = WireText(array.ElementType, Id("Item"), element: true);
        if (encode)
            text = EncodeComponent(text);
        if (escapeDots)
            text = new CallExpressionNode(new MemberAccessExpressionNode(text, new("Replace")), [UeText("."), UeText("%2E")]);
        statements.Add(new ForEachStatementNode(new("Item"), value, new BlockNode([
            new ExpressionStatementNode(new CallExpressionNode(new MemberAccessExpressionNode(items, new("Add")), [text]))
        ])));
        return items;
    }

    /// <summary>Joins the elements of an OpenAPI parameter after formatting each wire value.</summary>
    /// <param name="items">The prepared string array.</param>
    /// <param name="separator">The style-specific delimiter that remains outside the escaped values.</param>
    /// <returns>The joined wire representation.</returns>
    private static CallExpressionNode Join(ExpressionNode items, string separator = ",") => new CallExpressionNode(
        new MemberAccessExpressionNode(Id("FString"), new("Join"), useScopeOperator: true), [items, UeText(separator)]);

    /// <summary>Builds the native result parser that delegates schema checks to this endpoint's validators.</summary>
    /// <param name="libraryClassName">The owning library.</param>
    /// <param name="operation">The declared operation contract.</param>
    /// <param name="validation">The shared JSON branch validators.</param>
    /// <returns>The native parser implementation.</returns>
    private CppAsyncFactoryImplementationNode BuildParseMethodImplementation(string libraryClassName, IrOperation operation,
        UEValidationAstBuilder validation)
    {
        var parseBody = BuildParseFunction(operation, validation).Body;
        var parameters = new List<CppParameterNode>
        {
            new(new IdentifierNode("Response"),
                new SimpleTypeNode(new IdentifierNode("FValIOResponse")),
                isConst: true, isReference: true)
        };
        return new CppAsyncFactoryImplementationNode(
            className: new IdentifierNode(libraryClassName),
            methodName: new IdentifierNode("Parse"),
            returnType: new SimpleTypeNode(new IdentifierNode(_naming.ResultStructName(operation.MethodName))),
            parameters: parameters,
            body: parseBody);
    }

    /// <summary>Uses the same immutable argument type for validation and builder entry points.</summary>
    /// <param name="typeName">The operation parameter struct name.</param>
    /// <returns>The parameter accepted by each native helper.</returns>
    private static CppParameterNode ParamsArgument(string typeName) =>
        new(new("Params"), new SimpleTypeNode(new(typeName)), isConst: true, isReference: true);

    /// <summary>Represents a nullable pointer to a static diagnostic string.</summary>
    /// <returns>The native type shared by the validator and its callers.</returns>
    internal static TypeNode DiagnosticType() => new CppQualifiedTypeNode(new SimpleTypeNode(new("TCHAR")), isConst: true, isPointer: true);

    /// <summary>Maps the selected HTTP operation to the plugin's native verb.</summary>
    /// <param name="operation">The normalized operation contract.</param>
    /// <returns>The native enum expression used for both valid and rejected builders.</returns>
    /// <exception cref="NotSupportedException">The operation cannot be sent by the UE HTTP client.</exception>
    private static MemberAccessExpressionNode HttpVerb(IrOperation operation)
    {
        var name = operation.HttpMethod.ToUpperInvariant() switch
        {
            "GET" => "Get", "POST" => "Post", "PUT" => "Put", "DELETE" => "Delete",
            "PATCH" => "Patch", "HEAD" => "Head", "OPTIONS" => "Options",
            _ => throw new NotSupportedException($"Unsupported Unreal HTTP verb '{operation.HttpMethod}'.")
        };
        return new MemberAccessExpressionNode(Id("EValIOHttpVerb"), new(name), useScopeOperator: true);
    }

    /// <summary>Passes both valid and rejected builders by reference to the shared metadata initializer.</summary>
    /// <returns>The mutable builder parameter shared by the declaration and definition.</returns>
    private static CppParameterNode MetadataArgument() =>
        new(new("RequestBuilder"), new SimpleTypeNode(new("FValIORequestBuilder")), isReference: true);

    /// <summary>Attaches only static operation labels to a builder, including when input validation failed.</summary>
    /// <param name="operation">The contract whose original labels have already passed trace metadata validation.</param>
    /// <returns>The request name and optional trace operation, without any formatted path or supplied values.</returns>
    private List<StatementNode> RequestMetadata(IrOperation operation)
    {
        var metadata = new List<StatementNode> { InvokeBuilder("SetRequestName", UeText(operation.MethodName)) };
        if (TraceMetadataOption is not null)
            metadata.Add(InvokeBuilder("SetTraceOperation", UeText(operation.OriginalMethodName), UeText(operation.Path)));
        return metadata;
    }

    /// <summary>Returns a rejected builder with the first diagnostic before formatting the path or serializing input.</summary>
    /// <param name="operation">The operation contract providing the verb.</param>
    /// <returns>The validation call and early return shared by standalone builders and client dispatch.</returns>
    /// <exception cref="NotSupportedException">The plugin does not support this HTTP verb.</exception>
    private static IReadOnlyList<StatementNode> BuildInputGuard(IrOperation operation)
    {
        var invalid = new BlockNode([
            new VariableDeclarationStatementNode(new("Invalid"), new SimpleTypeNode(new("FValIORequestBuilder")),
                new CallExpressionNode(Id("FValIORequestBuilder"), [HttpVerb(operation), new CallExpressionNode(Id("FString"))])),
            new ExpressionStatementNode(new CallExpressionNode(Id("SetRequestMetadata"), [Id("Invalid")])),
            new ExpressionStatementNode(new CallExpressionNode(new MemberAccessExpressionNode(Id("Invalid"), new("MarkInvalidRequest")),
                [Id("InputError")])),
            new ReturnStatementNode(Id("Invalid"))
        ]);
        return [
            new VariableDeclarationStatementNode(new("InputError"), DiagnosticType(),
                new CallExpressionNode(Id("Validate"), [Id("Params")])),
            new IfStatementNode(Id("InputError"), invalid)
        ];
    }

    /// <summary>Builds the HTTP request with original wire parameter names and the selected body codec.</summary>
    /// <param name="libraryClassName">The operation library declaring Build.</param>
    /// <param name="pathMethodName">The route formatter for the operation.</param>
    /// <param name="operation">The normalized HTTP contract.</param>
    /// <param name="modelLookup">The document's named models for form field lookup.</param>
    /// <param name="validates">Whether the operation has input constraints to check before using any arguments.</param>
    /// <returns>The fluent builder implementation exposed to native callers.</returns>
    /// <exception cref="NotSupportedException">The request uses an unsupported body or parameter serialization style.</exception>
    private CppAsyncFactoryImplementationNode BuildBuildMethodImplementation(
        string libraryClassName,
        string pathMethodName,
        IrOperation operation,
        IReadOnlyDictionary<string, IrModel> modelLookup, bool validates)
    {
        var paramsTypeName = _naming.ParamsStructName(operation.MethodName);
        var hasMultipleParamGroups = HasMultipleParamGroups(operation);

        var pathCallArg = GetBuildPathUrlCallArgument(operation);
        var pathCallArgs = pathCallArg != null
            ? new ExpressionNode[] { pathCallArg }.ToImmutableList()
            : ImmutableList<ExpressionNode>.Empty;
        var pathCall = new CallExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode(pathMethodName)),
            pathCallArgs);

        var statements = new List<StatementNode>();
        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("Path"),
            new CppQualifiedTypeNode(new SimpleTypeNode(new IdentifierNode("FString")), isConst: true),
            pathCall));

        var constructorArgs = new List<ExpressionNode>
        {
            HttpVerb(operation),
            new IdentifierExpressionNode(new IdentifierNode("Path"))
        };
        var requestBuilderInit = new CallExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode("FValIORequestBuilder")),
            constructorArgs.ToImmutableList());
        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("RequestBuilder"),
            new SimpleTypeNode(new IdentifierNode("FValIORequestBuilder")),
            requestBuilderInit));

        foreach (var query in operation.QueryParameters)
        {
            if (query.Style is not (null or IrParameterStyle.Form))
                throw new NotSupportedException($"Unreal query parameter '{query.OriginalName}' requires form style.");

            var supplied = new List<StatementNode>();
            var field = new MemberAccessExpressionNode(hasMultipleParamGroups ? BuildExpressionFromPath("Params.Query") : Id("Params"),
                new(_naming.FieldName(query.Name)));
            var type = UETypeMapper.ValueType(query.Type);
            var method = "AddQueryParam";
            ExpressionNode value;
            if (type is IrArrayType array)
            {
                value = CollectStrings(supplied, array, field, "QueryValues" + statements.Count);
                if (query.Explode != false)
                    method = "AddRepeatedQueryParam";
            }
            else
            {
                value = !UETypeMapper.UsesJsonValue(type) && type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer or IrPrimitiveKind.Long
                    or IrPrimitiveKind.Boolean } ? field : WireText(type, field);
            }
            supplied.Add(InvokeBuilder(method, UeText(query.OriginalName), value));
            statements.AddRange(UEValidationAstBuilder.WhenSupplied(
                UEValidationAstBuilder.Presence(field, query.Type, query.IsRequired), supplied));
        }

        foreach (var header in operation.HeaderParameters)
        {
            var supplied = new List<StatementNode>();
            var field = new MemberAccessExpressionNode(hasMultipleParamGroups ? BuildExpressionFromPath("Params.Headers") : Id("Params"),
                new(_naming.FieldName(header.Name)));
            var value = UETypeMapper.ValueType(header.Type) is IrArrayType array
                ? Join(CollectStrings(supplied, array, field, "HeaderValues" + statements.Count))
                : WireText(header.Type, field);
            supplied.Add(InvokeBuilder("SetHeader", UeText(header.OriginalName), value));
            statements.AddRange(UEValidationAstBuilder.WhenSupplied(
                UEValidationAstBuilder.Presence(field, header.Type, header.IsRequired), supplied));
        }

        if (operation.RequestBody is { } body)
        {
            var field = new MemberAccessExpressionNode(Id("Params"), new(hasMultipleParamGroups && body.IsForm ? "Form" : "Body"));
            var supplied = new List<StatementNode>();
            BuildRequestBody(supplied, body, field, modelLookup);
            List<StatementNode>? nullBody = null;
            if (IsJsonBody(body) && UETypeMapper.IsNullable(body.Type))
            {
                nullBody = [InvokeBuilder("SetJsonBody", UeText("null"))];
                if (body.ContentType is not (null or "application/json"))
                    nullBody.Add(InvokeBuilder("SetContentType", UeText(body.ContentType)));
            }
            statements.AddRange(UEValidationAstBuilder.WhenSupplied(
                UEValidationAstBuilder.Presence(field, body.Type, body.IsRequired), supplied, nullBody));
        }

        if (validates)
            statements.Add(new ExpressionStatementNode(new CallExpressionNode(Id("SetRequestMetadata"), [Id("RequestBuilder")])));
        else
            statements.AddRange(RequestMetadata(operation));

        statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("RequestBuilder"))));

        if (validates)
            statements.InsertRange(0, BuildInputGuard(operation));

        return new CppAsyncFactoryImplementationNode(
            className: new IdentifierNode(libraryClassName),
            methodName: new IdentifierNode("Build"),
            returnType: new SimpleTypeNode(new IdentifierNode("FValIORequestBuilder")),
            parameters: [ParamsArgument(paramsTypeName)],
            body: UEConditionLocals.Rewrite(new BlockNode(statements.ToImmutableList())));
    }

    /// <summary>Appends one native request-builder call.</summary>
    /// <param name="method">The method exposed by the UE plugin.</param>
    /// <param name="arguments">The ordered argument expressions.</param>
    /// <returns>A call statement targeting the local request builder.</returns>
    private static ExpressionStatementNode InvokeBuilder(string method, params ExpressionNode[] arguments) =>
        new(new CallExpressionNode(new MemberAccessExpressionNode(Id("RequestBuilder"), new(method)), arguments));

    /// <summary>Uses the plugin's JSON media classification for both reflected fields and their wire codec.</summary>
    /// <param name="body">The selected request representation.</param>
    /// <returns>Whether the body accepts JSON values, including an explicit JSON null.</returns>
    internal static bool IsJsonBody(IrRequestBody body) => UETypeMapper.IsJsonMedia(body.ContentType);

    /// <summary>Writes the declared body using a compatible native serializer.</summary>
    /// <param name="statements">The build method statements.</param>
    /// <param name="body">The selected request representation.</param>
    /// <param name="field">The reflected body or form field.</param>
    /// <param name="modelLookup">The models available to the operation.</param>
    /// <exception cref="NotSupportedException">The representation would produce an invalid native call.</exception>
    private void BuildRequestBody(List<StatementNode> statements, IrRequestBody body, MemberAccessExpressionNode field,
        IReadOnlyDictionary<string, IrModel> modelLookup)
    {
        var type = UETypeMapper.ValueType(body.Type);
        if (body.IsForm)
        {
            if (type is not IrModelReference reference || !modelLookup.TryGetValue(reference.ModelName, out var model))
                throw new NotSupportedException("Unreal requires a model for form fields.");
            BuildForm(statements, _typeMapper.ResolveProperties(IrInheritancePlan.FlattenProperties(model, modelLookup)),
                field, body.IsMultipartFormData);
            return;
        }

        if (IsJsonBody(body))
        {
            if (type is IrModelReference model && modelLookup.ContainsKey(model.ModelName))
            {
                statements.Add(new ExpressionStatementNode(new CallExpressionNode(
                    new MemberAccessExpressionNode(Id("RequestBuilder"), new("SetJsonBodyFromStruct")),
                    [field], genericTypeArgument: _typeMapper.MapType(type))));
            }
            else
            {
                var property = new CallExpressionNode(Id("FindFProperty"),
                    [new CallExpressionNode(new MemberAccessExpressionNode(Id("Params"), new("StaticStruct"))), UeText("Body")],
                    genericTypeArgument: new SimpleTypeNode(new("FProperty")));
                statements.Add(InvokeBuilder("SetJsonBodyFromProperty", property, new UnaryExpressionNode(UnaryOperator.AddressOf, field)));
            }
            if (body.ContentType is null or "application/json")
                return;
        }
        else if (type is IrPrimitiveType && IrTypeQueries.IsFileOrBinary(type))
        {
            statements.Add(InvokeBuilder("SetBinaryBody", new CallExpressionNode(Id("MakeArrayView"), [field]), UeText(body.ContentType!)));
            return;
        }
        else if (body.ContentType!.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
            (type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Date or IrPrimitiveKind.Time
                or IrPrimitiveKind.DateTime or IrPrimitiveKind.Uuid or IrPrimitiveKind.Boolean or IrPrimitiveKind.Integer
                or IrPrimitiveKind.Long or IrPrimitiveKind.Number } or UEEnumType ||
                type is IrModelReference enumType && _typeMapper.IsEnumReference(enumType.ModelName)))
        {
            statements.Add(InvokeBuilder("SetPlainTextBody", WireText(body.Type, field)));
        }
        else if (type is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String }
            && body.ContentType!.Split(';', 2)[0].Trim().Equals("application/xml", StringComparison.OrdinalIgnoreCase))
        {
            statements.Add(InvokeBuilder("SetXmlBody", field));
        }
        else
        {
            throw new NotSupportedException($"Unsupported Unreal request body for '{body.ContentType}'.");
        }
        if (body.ContentType is not ("text/plain" or "application/xml"))
            statements.Add(InvokeBuilder("SetContentType", UeText(body.ContentType!)));
    }

    /// <summary>Preserves inherited fields, wire names and repeated values in both OpenAPI form encodings.</summary>
    /// <param name="statements">The build method statements.</param>
    /// <param name="properties">All reflected form fields, including inherited properties.</param>
    /// <param name="owner">The form instance within the operation parameters.</param>
    /// <param name="multipart">Whether file parts and individual form fields are required.</param>
    /// <exception cref="NotSupportedException">The form contains a file array or an unsupported structured field.</exception>
    private void BuildForm(List<StatementNode> statements, IReadOnlyList<IrProperty> properties,
        ExpressionNode owner, bool multipart)
    {
        var form = Id(multipart ? "FormData" : "FormFields");
        TypeNode formType = multipart ? new SimpleTypeNode(new("FValIOMultipartFormData"))
            : new GenericTypeNode(new("TArray"), [new GenericTypeNode(new("TPair"),
                [new SimpleTypeNode(new("FString")), new SimpleTypeNode(new("FString"))])]);
        statements.Add(new VariableDeclarationStatementNode(form.Identifier, formType));
        foreach (var property in properties)
        {
            var name = _naming.FieldName(property.Name);
            var key = UeText(property.OriginalName);
            var field = new MemberAccessExpressionNode(owner, new(name));
            var presence = UEValidationAstBuilder.Presence(field, property.Type, property.IsRequired, property.OriginalName);
            var supplied = new List<StatementNode>();
            var type = UETypeMapper.ValueType(property.Type);
            if (type is IrArrayType files && IrTypeQueries.IsFileOrBinary(files.ElementType))
                throw new NotSupportedException("Unreal cannot reflect arrays of byte arrays. Use named file fields.");
            if (multipart && IrTypeQueries.IsFileOrBinary(type))
            {
                var copy = Id("BytesCopy_" + name);
                supplied.Add(new VariableDeclarationStatementNode(copy.Identifier, _typeMapper.MapType(type), field));
                supplied.Add(new ExpressionStatementNode(new CallExpressionNode(
                    new MemberAccessExpressionNode(form, new("AddFile")), [key,
                        FileMetadata(properties, owner, name, "FileName", "upload.dat"),
                        new CallExpressionNode(Id("MoveTemp"), [copy]),
                        FileMetadata(properties, owner, name, "MimeType", "application/octet-stream")])));
                statements.AddRange(UEValidationAstBuilder.WhenSupplied(presence, supplied));
                continue;
            }

            var add = new MemberAccessExpressionNode(form, new(multipart ? "AddField" : "Emplace"));
            if (type is IrArrayType array)
            {
                supplied.Add(new ForEachStatementNode(new("Item"), field, new BlockNode([
                    new ExpressionStatementNode(new CallExpressionNode(add, [key, WireText(array.ElementType, Id("Item"), element: true)]))
                ])));
            }
            else
            {
                supplied.Add(new ExpressionStatementNode(new CallExpressionNode(add, [key, WireText(type, field)])));
            }
            statements.AddRange(UEValidationAstBuilder.WhenSupplied(presence, supplied));
        }
        statements.Add(InvokeBuilder(multipart ? "SetMultipartBody" : "SetFormFields", form));
    }

    /// <summary>Finds a file-specific string field, then a shared string field, before using a fallback.</summary>
    /// <param name="properties">All declared form fields.</param>
    /// <param name="owner">The form instance.</param>
    /// <param name="name">The native file field name.</param>
    /// <param name="suffix">The metadata field suffix.</param>
    /// <param name="fallback">The default file name or media type.</param>
    /// <returns>A string expression suitable for the native multipart API.</returns>
    private ExpressionNode FileMetadata(IReadOnlyList<IrProperty> properties, ExpressionNode owner,
        string name, string suffix, string fallback)
    {
        foreach (var candidate in new[] { name + suffix, suffix })
        {
            var property = properties.FirstOrDefault(item => _naming.FieldName(item.Name) == candidate
                && UETypeMapper.ValueType(item.Type) is IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String });
            if (property is null)
                continue;
            var field = new MemberAccessExpressionNode(owner, new(candidate));
            var state = UEValidationAstBuilder.Presence(field, property.Type, property.IsRequired, property.OriginalName);
            if (state is null || property.IsRequired && !UETypeMapper.IsOptional(property.Type))
                return field;
            return new ConditionalExpressionNode(new BinaryExpressionNode(state, BinaryOperator.Equal,
                new MemberAccessExpressionNode(Id("EValIOFieldPresence"), new("Missing"), useScopeOperator: true)),
                new CallExpressionNode(Id("FString"), [UeText(fallback)]), field);
        }
        return UeText(fallback);
    }

    /// <summary>Obtains the same validated builder for native dispatch and the Blueprint wrapper.</summary>
    /// <returns>The local request builder initialized through the operation's public Build method.</returns>
    private static VariableDeclarationStatementNode RequestBuilderFromParams() =>
        new(new("RequestBuilder"), new SimpleTypeNode(new("FValIORequestBuilder")), new CallExpressionNode(Id("Build"), [Id("Params")]));

    /// <summary>Wraps the checked native request builder for Blueprint callers.</summary>
    /// <param name="libraryClassName">The operation library declaring the Blueprint factory.</param>
    /// <param name="paramsTypeName">The operation's reflected request type.</param>
    /// <returns>The factory preserving the builder's metadata and validation result.</returns>
    private static CppAsyncFactoryImplementationNode BuildBuildRequestBuilderMethodImplementation(
        string libraryClassName, string paramsTypeName)
    {
        var fromCall = new CallExpressionNode(
            new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("UValIORequestBuilder")),
                new IdentifierNode("From"),
                useScopeOperator: true),
            new ExpressionNode[] { new IdentifierExpressionNode(new IdentifierNode("RequestBuilder")) }.ToImmutableList());

        var statements = new List<StatementNode>
        {
            RequestBuilderFromParams(),
            new VariableDeclarationStatementNode(
                new IdentifierNode("BlueprintRequestBuilder"),
                new CppQualifiedTypeNode(new SimpleTypeNode(new IdentifierNode("UValIORequestBuilder")), isPointer: true),
                fromCall),
            new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("BlueprintRequestBuilder")))
        };

        return new CppAsyncFactoryImplementationNode(
            className: new IdentifierNode(libraryClassName),
            methodName: new IdentifierNode("BuildRequestBuilder"),
            returnType: new CppQualifiedTypeNode(new SimpleTypeNode(new IdentifierNode("UValIORequestBuilder")), isPointer: true),
            parameters: [ParamsArgument(paramsTypeName)],
            body: UEConditionLocals.Rewrite(new BlockNode(statements.ToImmutableList())));
    }

    /// <summary>Shares the exact parameter types between send declarations and definitions.</summary>
    /// <param name="paramsTypeName">The operation's reflected argument struct.</param>
    /// <param name="withRequestId">Whether the caller can supply a cancellation identifier.</param>
    /// <param name="declaration">Whether the default observer belongs in this header declaration.</param>
    /// <returns>The ordered native function parameters.</returns>
    private static List<CppParameterNode> SendParameters(string paramsTypeName, bool withRequestId, bool declaration = false)
    {
        var parameters = new List<CppParameterNode>
        {
            new(new("Client"), new SimpleTypeNode(new("FValIOClientRef"))),
            new(new("Params"), new SimpleTypeNode(new(paramsTypeName)), isConst: true, isReference: true)
        };
        if (withRequestId)
        {
            parameters.Add(new(new("RequestId"), new SimpleTypeNode(new("FGuid"))));
            parameters.Add(new(new("OutCancel"), new SimpleTypeNode(new("FValIOCancelHandle")), isPointer: true));
            parameters.Add(new(new("Observer"), new SimpleTypeNode(new("FValIOStateObserver")),
                defaultValue: declaration ? new CppListInitializationNode([]) : null));
        }
        return parameters;
    }

    /// <summary>Dispatches every built request through the client, including rejected input and serialization failures.</summary>
    /// <param name="libraryClassName">The operation library declaring Send.</param>
    /// <param name="resultTypeName">The result carried by the returned future.</param>
    /// <param name="paramsTypeName">The public request parameters.</param>
    /// <returns>The asynchronous method implementation shared by native and Blueprint callers.</returns>
    private static CppAsyncFactoryImplementationNode BuildSendMethodImplementation(
        string libraryClassName, string resultTypeName, string paramsTypeName)
    {
        var requestBuilderBuildCall = new CallExpressionNode(
            new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("RequestBuilder")),
                new IdentifierNode("Build")),
            ImmutableList<ExpressionNode>.Empty);

        var sendCall = new CallExpressionNode(
            new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("Client")),
                new IdentifierNode("Send"),
                useArrowOperator: true),
            new ExpressionNode[] { new IdentifierExpressionNode(new IdentifierNode("Request")) }.ToImmutableList());

        var dispatch = new ConditionalExpressionNode(Id("OutCancel"), new CallExpressionNode(
            new MemberAccessExpressionNode(Id("Client"), new("SendCancellable"), useArrowOperator: true),
            [new CallExpressionNode(Id("MoveTemp"), [Id("Request")]), new UnaryExpressionNode(UnaryOperator.Dereference, Id("OutCancel"))]),
            sendCall);

        // Next(&Parse) - static method as callable (unqualified, same class)
        var parseRef = new UnaryExpressionNode(
            UnaryOperator.AddressOf,
            new IdentifierExpressionNode(new IdentifierNode("Parse")));
        var nextCall = new CallExpressionNode(
            new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("ResponseFuture")),
                new IdentifierNode("Next")),
            new ExpressionNode[] { parseRef }.ToImmutableList());

        var statements = new List<StatementNode>
        {
            RequestBuilderFromParams(),
            new VariableDeclarationStatementNode(new("Request"), new SimpleTypeNode(new("FValIORequest")), requestBuilderBuildCall)
        };
        statements.Add(new IfStatementNode(
            new CallExpressionNode(new MemberAccessExpressionNode(Id("RequestId"), new("IsValid"))),
            new BlockNode([new ExpressionStatementNode(new BinaryExpressionNode(
                BuildExpressionFromPath("Request.Meta.RequestId"), BinaryOperator.Assign, Id("RequestId"), isAssignment: true))])));
        statements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            BuildExpressionFromPath("Request.StateObserver"), BinaryOperator.Assign,
            new CallExpressionNode(Id("MoveTemp"), [Id("Observer")]), isAssignment: true)));
        statements.AddRange([
            new VariableDeclarationStatementNode(
                new IdentifierNode("ResponseFuture"),
                new GenericTypeNode(new IdentifierNode("TFuture"), new TypeNode[] { new SimpleTypeNode(new IdentifierNode("FValIOResponse")) }),
                dispatch),
            new VariableDeclarationStatementNode(
                new IdentifierNode("ResultFuture"),
                new GenericTypeNode(new IdentifierNode("TFuture"), new TypeNode[] { new SimpleTypeNode(new IdentifierNode(resultTypeName)) }),
                nextCall),
            new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("ResultFuture")))
        ]);

        return new CppAsyncFactoryImplementationNode(
            className: new IdentifierNode(libraryClassName),
            methodName: new("SendWithRequestId"),
            returnType: new GenericTypeNode(new("TFuture"), [new SimpleTypeNode(new(resultTypeName))]),
            parameters: SendParameters(paramsTypeName, true),
            body: UEConditionLocals.Rewrite(new BlockNode(statements.ToImmutableList())));
    }

    /// <summary>Copies the client diagnostic into the typed result before validating any completed HTTP response.</summary>
    /// <param name="operation">The operation whose declared status codes determine body requirements.</param>
    /// <param name="validation">The shared JSON branch validators.</param>
    /// <returns>The parse function used by the operation library.</returns>
    private CppParseFunctionNode BuildParseFunction(IrOperation operation, UEValidationAstBuilder validation)
    {
        var parseName = _naming.ParseFunctionName(operation.MethodName);
        var resultTypeName = _naming.ResultStructName(operation.MethodName);
        const string ResponseParamName = "Response";
        var parameters = new List<CppParameterNode>
        {
            new(new IdentifierNode(ResponseParamName),
                new SimpleTypeNode(new IdentifierNode("FValIOResponse")),
                isConst: true, isReference: true)
        };

        var statements = new List<StatementNode>();

        statements.Add(new VariableDeclarationStatementNode(
            new IdentifierNode("Out"),
            new SimpleTypeNode(new IdentifierNode(resultTypeName)),
            new CppListInitializationNode([])));

        statements.Add(new ExpressionStatementNode(
            new BinaryExpressionNode(
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("Out")), new IdentifierNode("StatusCode")),
                BinaryOperator.Assign,
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode(ResponseParamName)), new IdentifierNode("StatusCode")),
                isAssignment: true)));

        statements.Add(new ExpressionStatementNode(
            new BinaryExpressionNode(
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("Out")), new IdentifierNode("Response")),
                BinaryOperator.Assign,
                new IdentifierExpressionNode(new IdentifierNode(ResponseParamName)),
                isAssignment: true)));

        statements.Add(new ExpressionStatementNode(new BinaryExpressionNode(
            BuildExpressionFromPath("Out.ValidationError"), BinaryOperator.Assign,
            BuildExpressionFromPath("Response.ValidationError"), isAssignment: true)));

        var head = string.Equals(operation.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);
        var headers = validation.ReadHeaders(operation.Responses, head);
        var errors = UEResultAstBuilder.GetNonSuccessResponses(operation);
        var success = Id("bIsResponseSuccess");
        var httpError = Id("bHasHttpError");
        var boolean = new CppQualifiedTypeNode(new SimpleTypeNode(new("bool"), isPrimitive: true), isConst: true);
        if (operation.Responses.Count != 0)
            statements.Add(new VariableDeclarationStatementNode(success.Identifier, boolean,
                new CallExpressionNode(new MemberAccessExpressionNode(Id("Response"), new("IsSuccess")))));
        if (headers.Statements.Count != 0 || !head && errors.Count != 0)
            statements.Add(new VariableDeclarationStatementNode(httpError.Identifier, boolean, new BinaryExpressionNode(
                new CallExpressionNode(new MemberAccessExpressionNode(Id("Response"), new("GetErrorType"))),
                BinaryOperator.Equal, new MemberAccessExpressionNode(Id("EValIOErrorType"), new("HttpError"), useScopeOperator: true))));
        if (headers.Statements.Count != 0)
            statements.Add(new IfStatementNode(new BinaryExpressionNode(success, BinaryOperator.LogicalOr, httpError), headers));

        if (!head) validation.PlanDecoders(operation.Responses);
        if (operation.Responses.Count != 0)
        {
            // A successful transport cannot supply a typed result for an undocumented status.
            // An exact bodyless response must also take precedence over a 2XX or default payload.
            var range = operation.Responses.Any(r => r.StatusCode.Equals("2XX", StringComparison.OrdinalIgnoreCase));
            var accepted = operation.Responses.Where(r => r.StatusCode.StartsWith('2') ||
                !range && r.StatusCode == "default").ToArray();
            var fallback = range ? null : UEValidationAstBuilder.ReadFailure("response.unexpected_status");
            var decode = ResponseCases(accepted, response => head || response.Type is null && response.MediaTypes.All(m => m.Type is null)
                ? new BlockNode([new ReturnStatementNode(Id("Out"))])
                : validation.ReadBody(response, _resultBuilder.ResponseField(operation, response), success: true), fallback);
            if (decode is not null)
                statements.Add(new IfStatementNode(success, decode));
        }

        if (!head && ResponseCases(errors,
            response => validation.ReadBody(response, _naming.ResultBodyFieldName(response.StatusCode))) is { } nonSuccessChain)
            statements.Add(new IfStatementNode(httpError, nonSuccessChain));

        statements.Add(new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("Out"))));

        var body = UEConditionLocals.Rewrite(new BlockNode(statements));
        return new CppParseFunctionNode(
            name: new IdentifierNode(parseName),
            returnType: new SimpleTypeNode(new IdentifierNode(resultTypeName)),
            parameters: parameters,
            body: body);
    }

    /// <summary>Uses the async action's request ID and leaves cancellation and destruction to the base class.</summary>
    /// <param name="clientName">The owning client.</param>
    /// <param name="operation">The operation exposed by the action.</param>
    /// <returns>The factory, completion and activation implementations.</returns>
    private List<AstNode> BuildAsyncActionImplementations(string clientName, IrOperation operation)
    {
        var className = _naming.AsyncActionClassName(clientName, operation.MethodName);
        var resultTypeName = _naming.ResultStructName(operation.MethodName);
        var paramsTypeName = _naming.ParamsStructName(operation.MethodName);

        var implementations = new List<AstNode>();

        var factoryReturnExpr = new CallExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode("NewAsyncObject")),
            new ExpressionNode[]
            {
                new IdentifierExpressionNode(new IdentifierNode("WorldContextObject")),
                new IdentifierExpressionNode(new IdentifierNode("ClientNameArg")),
                new IdentifierExpressionNode(new IdentifierNode("Params"))
            }.ToImmutableList(),
            genericTypeArgument: new SimpleTypeNode(new IdentifierNode(className)));
        implementations.Add(new CppAsyncFactoryImplementationNode(
            className: new IdentifierNode(className),
            methodName: new IdentifierNode(operation.MethodName),
            returnType: new CppQualifiedTypeNode(new SimpleTypeNode(new IdentifierNode(className)), isPointer: true),
            parameters: new[]
            {
                new CppParameterNode(new IdentifierNode("WorldContextObject"), new SimpleTypeNode(new IdentifierNode("UObject")), isPointer: true),
                new CppParameterNode(new IdentifierNode("ClientNameArg"), new SimpleTypeNode(new IdentifierNode("FString")), isConst: true, isReference: true),
                new CppParameterNode(new IdentifierNode("Params"), new SimpleTypeNode(new IdentifierNode(paramsTypeName)), isConst: true, isReference: true)
            },
            body: new BlockNode(new StatementNode[]
            {
                new ReturnStatementNode(factoryReturnExpr)
            }.ToImmutableList())));

        var completeStatements = new List<StatementNode>
        {
            new ExpressionStatementNode(
                new BinaryExpressionNode(
                    new IdentifierExpressionNode(new IdentifierNode("LastResult")),
                    BinaryOperator.Assign,
                    new IdentifierExpressionNode(new IdentifierNode("Result")),
                    isAssignment: true)),
            new ExpressionStatementNode(
                new CallExpressionNode(
                    new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("OnCompleted")), new IdentifierNode("Broadcast")),
                    new ExpressionNode[] { new IdentifierExpressionNode(new IdentifierNode("Result")) }.ToImmutableList()))
        };
        implementations.Add(new CppAsyncCompleteImplementationNode(
            className: new IdentifierNode(className),
            methodName: new IdentifierNode("Complete"),
            returnType: new SimpleTypeNode(new IdentifierNode("void"), isPrimitive: true),
            parameters: new[]
            {
                new CppParameterNode(new IdentifierNode("Result"), new SimpleTypeNode(new IdentifierNode(resultTypeName)), isConst: true, isReference: true)
            },
            body: UEConditionLocals.Rewrite(new BlockNode(completeStatements.ToImmutableList()))));

        var libraryClassName = _naming.OperationLibraryClassName(clientName, operation.MethodName);
        var rawCall = new CallExpressionNode(
            new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode(libraryClassName)),
                new IdentifierNode("SendWithRequestId"),
                useScopeOperator: true),
            new ExpressionNode[]
            {
                new IdentifierExpressionNode(new IdentifierNode("Client")),
                new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("State")), new IdentifierNode("Params")),
                new CallExpressionNode(new MemberAccessExpressionNode(Id("this"), new("GetRequestId"), useArrowOperator: true)),
                new UnaryExpressionNode(UnaryOperator.AddressOf, new CallExpressionNode(
                    new MemberAccessExpressionNode(Id("this"), new("GetCancelHandle"), useArrowOperator: true))),
                new CallExpressionNode(new MemberAccessExpressionNode(Id("this"), new("GetStateObserver"), useArrowOperator: true))
            }.ToImmutableList());
        var lambdaBody = new BlockNode(new StatementNode[]
        {
            new ReturnStatementNode(rawCall)
        }.ToImmutableList());
        var activateLambda = new CppLambdaExpressionNode(
            [new IdentifierExpressionNode(new IdentifierNode("this"))],
            new[] { new CppParameterNode(new IdentifierNode("Client"), new SimpleTypeNode(new IdentifierNode("FValIOClientRef"))) },
            lambdaBody);
        var runWithCall = new CallExpressionNode(
            new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("this")),
                new IdentifierNode("RunWithClientAndComplete"),
                useArrowOperator: true),
            new ExpressionNode[] { activateLambda }.ToImmutableList(),
            typeArguments: [new SimpleTypeNode(new IdentifierNode(className)), new SimpleTypeNode(new IdentifierNode(resultTypeName))]);
        implementations.Add(new CppAsyncActivateImplementationNode(
            className: new IdentifierNode(className),
            body: new BlockNode(new StatementNode[]
            {
                new ExpressionStatementNode(runWithCall)
            }.ToImmutableList())));

        return implementations;
    }

    // ===== Helper methods =====

    /// <summary>Dispatches exact statuses before ranges and defaults. Each matched branch ends the parse.</summary>
    /// <param name="responses">The response declarations applicable to this phase.</param>
    /// <param name="read">Builds the checks for one matching status.</param>
    /// <param name="fallback">The action for a status outside all declared cases, unless a default schema applies.</param>
    /// <returns>The ordered branches, or null when no declarations require checking.</returns>
    private static BlockNode? ResponseCases(IReadOnlyList<IrResponse> responses, Func<IrResponse, BlockNode> read,
        BlockNode? fallback = null)
    {
        var cases = new List<StatementNode>();
        var status = new MemberAccessExpressionNode(Id("Response"), new("StatusCode"));
        foreach (var response in responses.OrderByDescending(r => r.StatusCode == "default" ? 2 :
                     r.StatusCode.EndsWith("XX", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
        {
            var body = read(response);
            if (response.StatusCode == "default")
            {
                fallback = body;
                continue;
            }

            ExpressionNode code = status;
            var text = response.StatusCode;
            if (text.Length == 3 && text.EndsWith("XX", StringComparison.OrdinalIgnoreCase))
            {
                code = new BinaryExpressionNode(status, BinaryOperator.Divide, new LiteralExpressionNode(100, LiteralKind.Number));
                text = text[..1];
            }
            if (!int.TryParse(text, out var expected))
                continue;
            var condition = new BinaryExpressionNode(code, BinaryOperator.Equal, new LiteralExpressionNode(expected, LiteralKind.Number));
            if (body.Statements.Count == 0 || body.Statements[^1] is not ReturnStatementNode)
                body = new BlockNode([.. body.Statements, new ReturnStatementNode(Id("Out"))]);
            cases.Add(new IfStatementNode(condition, body));
        }
        cases.Reverse();
        if (fallback is not null) cases.AddRange(fallback.Statements);
        return cases.Count == 0 ? null : new BlockNode(cases);
    }

    private static bool HasMultipleParamGroups(IrOperation operation)
    {
        var count = 0;
        if (operation.PathParameters.Count > 0) count++;
        if (operation.QueryParameters.Count > 0) count++;
        if (operation.HeaderParameters.Count > 0) count++;
        if (operation.RequestBody != null) count++;
        return count > 1;
    }

    /// <summary>
    /// Возвращает тип и имя параметра для BuildPathUrl.
    /// При отсутствии path params — (null, null).
    /// Flat: (FxxxParams, "Params"); nested: (FxxxRouteParams, "RouteParams").
    /// </summary>
    private (string? TypeName, string? ParamName) GetBuildPathUrlParamInfo(IrOperation operation)
    {
        if (operation.PathParameters.Count == 0)
            return (null, null);
        if (HasMultipleParamGroups(operation))
            return (_naming.RouteParamsStructName(operation.MethodName), "RouteParams");
        return (_naming.ParamsStructName(operation.MethodName), "Params");
    }

    /// <summary>
    /// Возвращает выражение для вызова BuildPathUrl из Build.
    /// При отсутствии path params — null (вызов без аргументов).
    /// </summary>
    private ExpressionNode? GetBuildPathUrlCallArgument(IrOperation operation)
    {
        if (operation.PathParameters.Count == 0)
            return null;
        if (HasMultipleParamGroups(operation))
            return new MemberAccessExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("Params")),
                new IdentifierNode("Route"));
        return new IdentifierExpressionNode(new IdentifierNode("Params"));
    }

    /// <summary>Wraps a C++ identifier as an expression.</summary>
    /// <param name="name">The variable, type or function name.</param>
    /// <returns>The corresponding identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new IdentifierNode(name));

    private static string FormatDisplayName(string methodName)
    {
        // Convert PascalCase to "Pascal Case"
        return System.Text.RegularExpressions.Regex.Replace(
            methodName, "(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
    }

    /// <summary>
    /// Строит ExpressionNode из пути вида "Params.BuildingId" или "Params.Route.BuildingId".
    /// </summary>
    private static ExpressionNode BuildExpressionFromPath(string path)
    {
        var parts = path.Split('.');
        ExpressionNode expr = new IdentifierExpressionNode(new IdentifierNode(parts[0]));
        for (var i = 1; i < parts.Length; i++)
            expr = new MemberAccessExpressionNode(expr, new IdentifierNode(parts[i]));
        return expr;
    }
}
