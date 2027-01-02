using ValIO.Core.Ast.Builders;
using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.Models;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;
namespace ValIO.Generators.TypeScript.TanStackQuery.Ast.Builders;

/// <summary>
/// Строит AST (SourceFileNode) для TanStack Query hook-файла.
/// Использует AST-узлы для типов, тел методов и объявлений.
/// </summary>
public sealed class TanStackQueryHookAstBuilder : AstBuilderBase
{
    private readonly INamingConverter _namingConverter;
    private readonly TypeScriptParamsAstBuilder _paramsBuilder;
    private readonly TypeScriptResultsAstBuilder _resultsBuilder;
    private readonly TanStackQueryTypeBuilder _typeBuilder;
    private readonly bool _hookUsesAxios;
    private readonly string _clientSuffix;
    /// <summary>The validated per-operation opaque-cursor configuration, if selected.</summary>
    private readonly TypeScriptCursorPaginationOptions? _pagination;
    /// <summary>The fixed safe error message used before configured query failures enter the cache.</summary>
    private readonly string? _queryErrorMessage;
    /// <summary>Whether to keep structural validation failures through query policies and prefetch.</summary>
    private readonly bool _detailedValidation;
    /// <summary>Whether the selected client exposes transport or parse observers.</summary>
    private readonly bool _clientCallbacks;
    /// <summary>The output paths used by diagnostics imports.</summary>
    private readonly FileOrganization? _fileOrganization;

    /// <summary>
    /// The configured result-unwrap function, or <see langword="null"/> when the hooks pass the client's result
    /// union through unchanged (the default).
    /// </summary>
    private readonly ResultUnwrap? _resultUnwrap;

    /// <summary>Creates a TanStackQueryHookAstBuilder for one finalized IR document.</summary>
    /// <param name="documentContext">The shared immutable indexes of the finalized IR document.</param>
    /// <param name="namingConverter">The generated identifier naming policy.</param>
    /// <param name="typeBuilder">The language type mapping function.</param>
    /// <param name="clientSuffix">The selected client transport suffix.</param>
    /// <param name="resultSuffix">The optional operation result type suffix.</param>
    /// <param name="resultPrefix">The optional operation result type prefix.</param>
    /// <param name="pagination">The validated opaque cursor policy for this operation.</param>
    /// <param name="queryErrorMessage">The fixed query-error message, or null to retain response-union behavior.</param>
    /// <param name="tanStackOptions">
    /// The <c>tanstack</c> wrapper options. When both <see cref="TypeScriptTanStackOptions.ResultUnwrapPath"/> and
    /// <see cref="TypeScriptTanStackOptions.ResultUnwrapName"/> are set the hooks resolve to the success body; otherwise
    /// the output is identical to a builder created without this argument.
    /// </param>
    /// <param name="detailedValidation">Whether validation failures are safe to propagate through query policies.</param>
    /// <param name="fileOrganization">The output paths used for runtime imports.</param>
    /// <param name="clientCallbacks">Whether hook options must include the selected client's diagnostic callbacks.</param>
    /// <exception cref="ArgumentNullException">A required context or collaborator is null.</exception>
    public TanStackQueryHookAstBuilder(IrDocumentContext documentContext,
        INamingConverter namingConverter,
        Func<ValIO.Core.IR.Types.IrType, ValIO.Core.Ast.Nodes.TypeNode> typeBuilder,
        string clientSuffix = "axios",
        string? resultSuffix = null,
        string? resultPrefix = null,
        TypeScriptCursorPaginationOptions? pagination = null,
        string? queryErrorMessage = null,
        TypeScriptTanStackOptions? tanStackOptions = null,
        bool detailedValidation = false,
        FileOrganization? fileOrganization = null,
        bool clientCallbacks = false)
        : base(documentContext)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _clientSuffix = string.IsNullOrWhiteSpace(clientSuffix) ? "fetch" : clientSuffix;
        _hookUsesAxios = _clientSuffix.Equals("axios", StringComparison.OrdinalIgnoreCase);
        _paramsBuilder = new TypeScriptParamsAstBuilder(documentContext, namingConverter, typeBuilder);
        _resultsBuilder = new TypeScriptResultsAstBuilder(documentContext, namingConverter, typeBuilder, resultSuffix, resultPrefix);
        _pagination = pagination;
        _queryErrorMessage = queryErrorMessage;
        _detailedValidation = detailedValidation;
        _clientCallbacks = clientCallbacks;
        _fileOrganization = fileOrganization;
        _typeBuilder = new TanStackQueryTypeBuilder(namingConverter, _hookUsesAxios, pagination != null);
        _resultUnwrap = ResultUnwrap.From(tanStackOptions);
    }

    /// <summary>
    /// A configured result-unwrap function: the import specifier of its module and its exported name.
    /// </summary>
    /// <param name="ModuleSpecifier">The normalised import specifier (no <c>.ts</c>/<c>.tsx</c> extension).</param>
    /// <param name="FunctionName">The exported function name, imported as a named export.</param>
    private sealed record ResultUnwrap(string ModuleSpecifier, string FunctionName)
    {
        /// <summary>
        /// Creates the unwrap descriptor from the wrapper options.
        /// </summary>
        /// <param name="options">The <c>tanstack</c> wrapper options, possibly <see langword="null"/>.</param>
        /// <returns>
        /// The descriptor, or <see langword="null"/> unless both the path and the name are set (a half-configured
        /// option is reported by <see cref="TypeScriptOptionsDescriptor"/> and must not change the output).
        /// </returns>
        public static ResultUnwrap? From(TypeScriptTanStackOptions? options)
        {
            var path = options?.ResultUnwrapPath;
            var name = options?.ResultUnwrapName;
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(name))
                return null;

            return new ResultUnwrap(TypeScriptAstBuilder.NormalizeModuleSpecifier(path), name.Trim());
        }
    }

    /// <summary>
    /// Builds the React hook module for one client operation.
    /// </summary>
    /// <param name="operation">The operation to wrap.</param>
    /// <param name="operationFileName">The client module file name stem.</param>
    /// <param name="isMutation">Whether the operation mutates data.</param>
    /// <returns>The query or mutation module.</returns>
    public SourceFileNode BuildHookSourceFile(
        IrOperation operation,
        string operationFileName,
        bool isMutation)
    {
        var hookBaseName = _namingConverter.ToPascalCase(operation.MethodName);
        var hasParams = _paramsBuilder.HasParameters(operation);
        var paramsTypeName = hasParams ? _paramsBuilder.ParamsInterfaceName(operation.MethodName) : null;

        var resultTypeName = _resultsBuilder.HasResponsesWithBody(operation)
            ? _resultsBuilder.ResultTypeName(operation.MethodName)
            : null;

        var variablesType = _typeBuilder.BuildVariablesType(paramsTypeName);
        var resultShape = BuildResultShape(operation, hookBaseName, resultTypeName, isMutation);

        var imports = BuildImports(operation, operationFileName, hookBaseName, hasParams, paramsTypeName, resultTypeName, isMutation, _clientSuffix, _hookUsesAxios && !_clientCallbacks, resultShape.Unwrap);
        if (_detailedValidation && !isMutation)
            imports = [.. imports, TypeScriptClientValidation.Import(_fileOrganization,
                _queryErrorMessage == null ? ["valioPrefetchFailure"] : ["valioPrefetchFailure", "valioQueryFailure"])];
        var declarations = isMutation
            ? BuildMutationDeclarations(operation, hookBaseName, hasParams, paramsTypeName, resultTypeName, resultShape, variablesType)
            : BuildQueryDeclarations(operation, hookBaseName, paramsTypeName, hasParams, resultTypeName, resultShape);

        return new SourceFileNode(imports: imports, declarations: declarations,
            fileDocumentation: TypeScriptDoc.FileHeader(
                $"{operationFileName}.query.ts",
                $"endpoints/{operationFileName}",
                $"TanStack Query (React) hooks for the {operation.MethodName} operation."));
    }

    /// <summary>
    /// What a hook file resolves to: the <c>TData</c> type used across the file, the type of the exported
    /// <c>{Hook}QueryResult</c>/<c>{Hook}MutationResult</c> alias, and how the client call is finished inside
    /// <c>queryFn</c>/<c>mutationFn</c>.
    /// </summary>
    /// <param name="ClientType">The response union checked before any optional projection.</param>
    /// <param name="DataType">The <c>TData</c> type node referenced by every options/result type in the file.</param>
    /// <param name="ResultAliasType">The type assigned to the exported result alias.</param>
    /// <param name="ResultAliasDocumentation">The alias documentation, or <see langword="null"/> for none.</param>
    /// <param name="Unwrap">The unwrap function applied to the client result, or <see langword="null"/> for pass-through.</param>
    /// <param name="FinishClientCall">Turns the raw client call into the <c>queryFn</c>/<c>mutationFn</c> body.</param>
    private sealed record HookResultShape(
        TypeNode ClientType,
        TypeNode DataType,
        TypeNode ResultAliasType,
        CommentNode? ResultAliasDocumentation,
        ResultUnwrap? Unwrap,
        Func<ExpressionNode, ExpressionNode> FinishClientCall);

    /// <summary>
    /// Decides what the hooks of <paramref name="operation"/> resolve to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without a result-unwrap function (the default) the hooks resolve to the client's result union and the client
    /// call is used as is — the output is byte-for-byte what it was before the option existed.
    /// </para>
    /// <para>
    /// With one, <c>TData</c> becomes the exported result alias, declared as the union of the bodies of the
    /// successful (2xx) variants of the result union — <c>Extract&lt;{Op}Results, { isSuccessful: true }&gt;["body"]</c>,
    /// with a bodyless success represented by <c>null</c> for queries and <c>undefined</c> for mutations.
    /// The same response variants as the client account for success ranges, HEAD and status-specific content rules.
    /// The unwrap function runs first so HTTP failures still reject the query or mutation.
    /// </para>
    /// <para>
    /// Operations with no result union resolve to <c>void</c>. Queries map successful completion to
    /// <c>null</c> because the TanStack cache rejects undefined data. Mutations retain void.
    /// </para>
    /// </remarks>
    /// <param name="operation">The operation the hook file wraps.</param>
    /// <param name="hookBaseName">The PascalCase hook base name.</param>
    /// <param name="resultTypeName">The result union type name, or <see langword="null"/> when the operation has no response body.</param>
    /// <param name="isMutation">Whether the hook file is a mutation (drives the alias name).</param>
    /// <returns>The resolved <see cref="HookResultShape"/>.</returns>
    private HookResultShape BuildResultShape(IrOperation operation, string hookBaseName, string? resultTypeName, bool isMutation)
    {
        if (!isMutation && resultTypeName == null)
        {
            var empty = TanStackQueryTypeBuilder.SimpleType("null", isPrimitive: true);
            return new HookResultShape(_typeBuilder.BuildDataType(null), empty, empty, null, null, TanStackClientCall.CacheEmpty);
        }
        if (_resultUnwrap == null || resultTypeName == null)
        {
            var passThroughType = _typeBuilder.BuildDataType(resultTypeName);
            return new HookResultShape(passThroughType, passThroughType, passThroughType, null, null, static clientCall => clientCall);
        }

        var unwrap = _resultUnwrap;
        var normalizeEmpty = !isMutation && TypeScriptResponseBody.Variants(operation).Any(response =>
            response.Type is null && TypeScriptResponseBody.IsSuccess(response.StatusCode));
        var clientType = _typeBuilder.BuildDataType(resultTypeName);
        var successful = new TypeLiteralNode([
            new TypeLiteralMember("isSuccessful", new SimpleTypeNode(new("boolean"), isPrimitive: true, literalValue: true))
        ]);
        TypeNode bodyType = new IndexedAccessTypeNode(TanStackQueryTypeBuilder.GenericType("Extract", clientType, successful),
            new SimpleTypeNode(new("string"), literalValue: "body"));
        if (normalizeEmpty)
            bodyType = TanStackQueryTypeBuilder.Union(
                TanStackQueryTypeBuilder.GenericType("Exclude", bodyType, TanStackQueryTypeBuilder.SimpleType("undefined", isPrimitive: true)),
                TanStackQueryTypeBuilder.SimpleType("null", isPrimitive: true));
        var aliasName = $"{hookBaseName}{(isMutation ? "Mutation" : "Query")}Result";
        var documentation = new CommentNode(
            $"Body of a successful (2xx) {operation.MethodName} response: the client result after {unwrap.FunctionName}, which throws on failures." +
            (normalizeEmpty ? " A successful response without a body is cached as null." : ""),
            CommentKind.JSDoc);

        return new HookResultShape(
            clientType,
            TanStackQueryTypeBuilder.SimpleType(aliasName),
            bodyType,
            documentation,
            unwrap,
            clientCall => FinishUnwrappedCall(clientCall, unwrap, normalizeEmpty));
    }

    /// <summary>Projects the successful body and keeps undefined out of the TanStack query cache.</summary>
    /// <param name="clientCall">The response promise after any configured error and cursor checks.</param>
    /// <param name="unwrap">The caller's success projection, which can reject failed responses.</param>
    /// <param name="normalizeEmpty">Whether this query declares a successful response without a body.</param>
    /// <returns>A promise preserving all defined values, including false, zero and empty strings.</returns>
    private static ExpressionNode FinishUnwrappedCall(ExpressionNode clientCall, ResultUnwrap unwrap, bool normalizeEmpty)
    {
        var projected = new CallExpressionNode(new MemberAccessExpressionNode(clientCall, new("then")),
            [new IdentifierExpressionNode(new(unwrap.FunctionName))]);
        if (!normalizeEmpty)
            return projected;

        var normalize = new ArrowFunctionExpressionNode([new ParameterDeclarationNode(new("body"), type: null)],
            new BinaryExpressionNode(new IdentifierExpressionNode(new("body")), BinaryOperator.NullishCoalescing,
                new LiteralExpressionNode(null, LiteralKind.Null)));
        return new CallExpressionNode(new MemberAccessExpressionNode(projected, new("then")), [normalize]);
    }

    /// <summary>
    /// Builds the import statements for a generated TanStack Query (React) hook file.
    /// </summary>
    /// <remarks>
    /// The <c>@tanstack/react-query</c> symbols are split into two <see cref="ImportNode"/>s — a plain
    /// value import for the runtime hooks (<c>useQuery</c>, <c>useMutation</c>, …) and an
    /// <see cref="ImportNode.IsTypeOnly"/> import for the type-only symbols (<c>UseQueryOptions</c>,
    /// <c>QueryFunctionContext</c>, <c>QueryClient</c>, …). Emitting the type symbols as a value import
    /// breaks TypeScript's <c>verbatimModuleSyntax</c> (TS1484), so they must use <c>import type</c>.
    /// <c>QueryClient</c> is a runtime class but is referenced here exclusively in type position
    /// (parameter/return annotations), so it belongs in the type-only group.
    /// </remarks>
    /// <param name="operation">The operation the hook wraps.</param>
    /// <param name="operationFileName">The operation's file-name stem, used to build relative import paths.</param>
    /// <param name="hookBaseName">The PascalCase hook base name, used to name the imported query-key factories.</param>
    /// <param name="hasParams">Whether the operation has request parameters (drives the params import).</param>
    /// <param name="paramsTypeName">The generated params interface name, or <see langword="null"/> when the operation has none.</param>
    /// <param name="resultTypeName">The generated result type name, or <see langword="null"/> when the operation has no response body.</param>
    /// <param name="isMutation">Whether the hook is a mutation (<see langword="true"/>) or a query (<see langword="false"/>).</param>
    /// <param name="clientSuffix">The transport file suffix (e.g. <c>axios</c>) of the client function module to import.</param>
    /// <param name="hookUsesAxios">Whether the hook references <c>AxiosRequestConfig</c> and therefore needs the axios type import.</param>
    /// <param name="unwrap">The result-unwrap function to import, or <see langword="null"/> when the hooks pass the client result through.</param>
    /// <returns>The ordered list of <see cref="ImportNode"/>s for the hook file.</returns>
    /// <seealso cref="ValIO.Generators.TypeScript.Ast.Renderers.TypeScriptAstRenderer"/>
    private static IReadOnlyList<ImportNode> BuildImports(
        IrOperation operation,
        string operationFileName,
        string hookBaseName,
        bool hasParams,
        string? paramsTypeName,
        string? resultTypeName,
        bool isMutation,
        string clientSuffix,
        bool hookUsesAxios,
        ResultUnwrap? unwrap)
    {
        // Runtime hook functions — must stay a plain value import.
        var tanstackValues = isMutation
            ? new[]
            {
                new IdentifierNode("useMutation"),
                new IdentifierNode("useIsMutating"),
            }
            : new[]
            {
                new IdentifierNode("useInfiniteQuery"),
                new IdentifierNode("useQuery"),
                new IdentifierNode("useIsFetching"),
            };

        // Type-only symbols — must use `import type` under verbatimModuleSyntax (TS1484).
        // QueryClient is a runtime class but is only referenced in type position in this file.
        var tanstackTypes = isMutation
            ? new[]
            {
                new IdentifierNode("QueryClient"),
                new IdentifierNode("UseMutationOptions"),
                new IdentifierNode("UseMutationResult"),
                new IdentifierNode("MutationFunctionContext"),
            }
            : new[]
            {
                new IdentifierNode("QueryClient"),
                new IdentifierNode("QueryFunctionContext"),
                new IdentifierNode("UseQueryOptions"),
                new IdentifierNode("UseInfiniteQueryOptions"),
                new IdentifierNode("UseQueryResult"),
                new IdentifierNode("UseInfiniteQueryResult"),
                new IdentifierNode("InfiniteData"),
            };

        var items = new List<ImportNode>
        {
            new(items: tanstackValues.ToImmutableList(), from: "@tanstack/react-query", kind: ImportKind.Named),
            new(items: tanstackTypes.ToImmutableList(), from: "@tanstack/react-query", kind: ImportKind.Named, isTypeOnly: true),
            new(items: new[] { new IdentifierNode(operation.MethodName) }.ToImmutableList(), from: $"./{operationFileName}.{clientSuffix}", kind: ImportKind.Named)
        };

        if (unwrap != null)
            items.Add(new ImportNode(items: new[] { new IdentifierNode(unwrap.FunctionName) }.ToImmutableList(), from: unwrap.ModuleSpecifier, kind: ImportKind.Named));

        // Query key factories live in the shared, framework-agnostic {op}.query-keys.ts so the Next.js transport
        // and the client-side hooks share one cache identity (see TypeScriptQueryKeysAstBuilder).
        if (!isMutation)
            items.Add(new ImportNode(
                items: new[]
                {
                    new IdentifierNode($"get{hookBaseName}QueryKey"),
                    new IdentifierNode($"get{hookBaseName}InfiniteQueryKey"),
                }.ToImmutableList(),
                from: $"./{operationFileName}.query-keys",
                kind: ImportKind.Named));

        if (hasParams && paramsTypeName != null)
            items.Add(new ImportNode(items: new[] { new IdentifierNode(paramsTypeName) }.ToImmutableList(), from: $"./{operationFileName}.params", kind: ImportKind.Named, isTypeOnly: true));

        if (resultTypeName != null)
            items.Add(new ImportNode(items: new[] { new IdentifierNode(resultTypeName) }.ToImmutableList(), from: $"./{operationFileName}.results", kind: ImportKind.Named, isTypeOnly: true));

        if (hookUsesAxios)
            items.Add(new ImportNode(items: new[] { new IdentifierNode("AxiosRequestConfig") }.ToImmutableList(), from: "axios", kind: ImportKind.Named, isTypeOnly: true));

        return items;
    }

    /// <summary>Builds ordinary and infinite hooks with a common request and cache contract.</summary>
    /// <param name="operation">The client operation to wrap.</param>
    /// <param name="hookBaseName">The generated operation name.</param>
    /// <param name="paramsTypeName">The parameter object type, if present.</param>
    /// <param name="hasParams">Whether the operation takes parameters before native options.</param>
    /// <param name="resultTypeName">The response union type, if present.</param>
    /// <param name="resultShape">The client result and observer projections.</param>
    /// <returns>The query factory, hooks and prefetch declarations.</returns>
    private IReadOnlyList<DeclarationNode> BuildQueryDeclarations(
        IrOperation operation,
        string hookBaseName,
        string? paramsTypeName,
        bool hasParams,
        string? resultTypeName,
        HookResultShape resultShape)
    {
        var dataType = resultShape.DataType;

        // get{Hook}QueryKey / get{Hook}InfiniteQueryKey are no longer declared here — they are imported from the
        // shared {op}.query-keys.ts module (see BuildImports and TypeScriptQueryKeysAstBuilder).
        var decls = new List<DeclarationNode>();

        var client = new TanStackClientCall(operation.MethodName, hasParams, _clientSuffix, _clientCallbacks);
        decls.Add(_typeBuilder.BuildQueryOptionsParamsInterface(hookBaseName, dataType, isInfinite: false,
            requestType: client.RequestType, callOptionsType: client.CallOptionsType));
        decls.Add(_typeBuilder.BuildQueryOptionsParamsInterface(hookBaseName, dataType, isInfinite: true,
            additionalMembers: BuildPageQueryMembers(operation, paramsTypeName),
            requestType: client.RequestType, callOptionsType: client.CallOptionsType));
        decls.Add(_typeBuilder.BuildQueryOptionsResultTypeAlias(hookBaseName, dataType, isInfinite: false));
        decls.Add(_typeBuilder.BuildQueryOptionsResultTypeAlias(hookBaseName, dataType, isInfinite: true));

        var paramsType = paramsTypeName != null ? TanStackQueryTypeBuilder.SimpleType(paramsTypeName) : null;
        var queryOptionsParamsType = new IdentifierNode($"Get{hookBaseName}QueryOptionsParams");
        var infiniteQueryOptionsParamsType = new IdentifierNode($"Get{hookBaseName}InfiniteQueryOptionsParams");
        var queryOptionsResultType = new IdentifierNode($"Get{hookBaseName}QueryOptionsResult");
        var infiniteQueryOptionsResultType = new IdentifierNode($"Get{hookBaseName}InfiniteQueryOptionsResult");

        decls.Add(BuildGetInfiniteQueryOptionsFn(operation, hookBaseName, paramsType, hasParams, resultShape, new IdentifierNode($"get{hookBaseName}InfiniteQueryKey"), new IdentifierNode($"get{hookBaseName}InfiniteQueryOptions"), infiniteQueryOptionsParamsType, infiniteQueryOptionsResultType));
        decls.Add(BuildGetQueryOptionsFn(operation, hookBaseName, paramsType, hasParams, resultShape, new IdentifierNode($"get{hookBaseName}QueryKey"), new IdentifierNode($"get{hookBaseName}QueryOptions"), queryOptionsParamsType, queryOptionsResultType));
        decls.Add(new TypeAliasDeclarationNode(new IdentifierNode($"{hookBaseName}QueryResult"), resultShape.ResultAliasType, resultShape.ResultAliasDocumentation));
        decls.Add(new TypeAliasDeclarationNode(new IdentifierNode($"{hookBaseName}QueryError"), TanStackQueryTypeBuilder.SimpleType("Error")));
        decls.Add(BuildUseQueryFn(operation, hookBaseName, paramsType, hasParams, queryOptionsParamsType, queryOptionsResultType, dataType));
        decls.Add(BuildUseInfiniteQueryFn(operation, hookBaseName, paramsType, hasParams, infiniteQueryOptionsParamsType, infiniteQueryOptionsResultType, dataType));
        decls.Add(BuildPrefetchQueryFn(hookBaseName, paramsType, hasParams, dataType, queryOptionsParamsType, queryOptionsResultType, isInfinite: false));
        decls.Add(BuildPrefetchQueryFn(hookBaseName, paramsType, hasParams, dataType, infiniteQueryOptionsParamsType, infiniteQueryOptionsResultType, isInfinite: true));
        decls.Add(BuildUseIsFetchingFn(hookBaseName, paramsType, hasParams));

        return decls;
    }

    /// <summary>
    /// Builds the declarations (options interfaces, the <c>get…MutationOptions</c> factory, convenience
    /// aliases and the <c>use…</c> hook) for a mutation operation's hook file.
    /// </summary>
    /// <param name="operation">The mutation operation.</param>
    /// <param name="hookBaseName">The PascalCase hook base name (e.g. <c>ClearPinCode</c>).</param>
    /// <param name="hasParams">
    /// Whether the operation has request parameters. When <see langword="false"/> the mutation's
    /// variables type is <c>void</c> and the generated <c>mutationFn</c> must not forward a variables
    /// argument to the client function (see <see cref="BuildGetMutationOptionsFn"/>).
    /// </param>
    /// <param name="paramsTypeName">The params interface name, or <see langword="null"/> when absent.</param>
    /// <param name="resultTypeName">The result type name, or <see langword="null"/> when the operation has no response body.</param>
    /// <param name="resultShape">What the hooks resolve to (the <c>TData</c> type, the result alias and the client-call finish).</param>
    /// <param name="variablesType">The hook's <c>TVariables</c> type node (<c>void</c> when <paramref name="hasParams"/> is <see langword="false"/>).</param>
    /// <returns>The ordered declaration nodes for the mutation hook file.</returns>
    private IReadOnlyList<DeclarationNode> BuildMutationDeclarations(
        IrOperation operation,
        string hookBaseName,
        bool hasParams,
        string? paramsTypeName,
        string? resultTypeName,
        HookResultShape resultShape,
        TypeNode variablesType)
    {
        var dataType = resultShape.DataType;
        var decls = new List<DeclarationNode>();

        var client = new TanStackClientCall(operation.MethodName, hasParams, _clientSuffix, _clientCallbacks);
        decls.Add(_typeBuilder.BuildMutationOptionsParamsInterface(hookBaseName, dataType, variablesType,
            client.RequestType, client.CallOptionsType));
        decls.Add(_typeBuilder.BuildMutationOptionsResultTypeAlias(hookBaseName, dataType, variablesType));

        var optionsParamsType = new IdentifierNode($"Get{hookBaseName}MutationOptionsParams");
        var optionsResultType = new IdentifierNode($"Get{hookBaseName}MutationOptionsResult");

        decls.Add(BuildGetMutationOptionsFn(operation, hookBaseName, hasParams, variablesType, optionsParamsType, optionsResultType, resultShape.FinishClientCall));
        decls.Add(new TypeAliasDeclarationNode(new IdentifierNode($"{hookBaseName}MutationResult"), resultShape.ResultAliasType, resultShape.ResultAliasDocumentation));
        decls.Add(new TypeAliasDeclarationNode(new IdentifierNode($"{hookBaseName}MutationError"), TanStackQueryTypeBuilder.SimpleType("Error")));
        decls.Add(BuildUseMutationFn(operation, hookBaseName, optionsParamsType, optionsResultType, dataType, variablesType));
        decls.Add(BuildUseIsMutatingFn(operation, hookBaseName));

        return decls;
    }

    private FunctionDeclarationNode BuildGetInfiniteQueryOptionsFn(
        IrOperation operation,
        string hookBaseName,
        TypeNode? paramsType,
        bool hasParams,
        HookResultShape resultShape,
        IdentifierNode getQueryKeyFnName,
        IdentifierNode getQueryOptionsFnName,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType)
    {
        return BuildGetQueryOptionsFnInternal(operation, hookBaseName, paramsType, hasParams, resultShape, getQueryKeyFnName, getQueryOptionsFnName, optionsParamsType, optionsResultType, isInfinite: true);
    }

    private FunctionDeclarationNode BuildGetQueryOptionsFn(
        IrOperation operation,
        string hookBaseName,
        TypeNode? paramsType,
        bool hasParams,
        HookResultShape resultShape,
        IdentifierNode getQueryKeyFnName,
        IdentifierNode getQueryOptionsFnName,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType)
    {
        return BuildGetQueryOptionsFnInternal(operation, hookBaseName, paramsType, hasParams, resultShape, getQueryKeyFnName, getQueryOptionsFnName, optionsParamsType, optionsResultType, isInfinite: false);
    }

    /// <summary>Exposes a typed page-to-query mapping only on operations that declare query parameters.</summary>
    /// <param name="operation">The read operation whose query shape is being generated.</param>
    /// <param name="paramsTypeName">The exported request parameter interface, when present.</param>
    /// <returns>A single optional mapper, or an empty list for operations without a query string.</returns>
    private static IReadOnlyList<DeclarationNode> BuildPageQueryMembers(IrOperation operation, string? paramsTypeName)
    {
        var model = TypeScriptParameterModel.Create(operation);
        if (!model.HasQuery || paramsTypeName == null) return [];

        var paramsType = new SimpleTypeNode(new IdentifierNode(paramsTypeName));
        var queryKey = new SimpleTypeNode(new IdentifierNode("string"), literalValue: "query");
        TypeNode queryType = model.IsFlat ? paramsType : new GenericTypeNode(new IdentifierNode("NonNullable"),
            [new IndexedAccessTypeNode(paramsType, queryKey)]);
        var partial = new GenericTypeNode(new IdentifierNode("Partial"), [queryType]);
        var argument = new ParameterDeclarationNode(new IdentifierNode("pageParam"), new SimpleTypeNode(new IdentifierNode("number")));
        return [new PropertySignatureNode(new IdentifierNode("getPageQuery"),
            new FunctionTypeNode([argument], partial), isRequired: false,
            documentation: new CommentNode("Maps the page parameter to this operation's query fields. Other query fields and route parameters are preserved.", CommentKind.JSDoc))];
    }

    /// <summary>Merges the caller's mapped page into the query group, preserving filters and all other request groups.</summary>
    /// <param name="operation">The read operation to paginate.</param>
    /// <param name="options">The options value containing the optional page mapper.</param>
    /// <param name="parameters">The original request parameters used to derive the cache key.</param>
    /// <returns>The transport argument with the current page applied, or the original parameters.</returns>
    private static ExpressionNode BuildInfinitePageParameters(IrOperation operation, ExpressionNode options, ExpressionNode parameters)
    {
        var model = TypeScriptParameterModel.Create(operation);
        if (model.QueryObject() is not { } query) return parameters;

        var mapPage = new MemberAccessExpressionNode(options, new IdentifierNode("getPageQuery"), useOptionalChaining: true);
        var page = new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("context")), new IdentifierNode("pageParam"));
        var patch = new CallExpressionNode(new MemberAccessExpressionNode(options, new IdentifierNode("getPageQuery")), [page]);
        var pagedQuery = new ObjectLiteralExpressionNode([
            new(new IdentifierNode("query"), query, isSpread: true),
            new(new IdentifierNode("page"), patch, isSpread: true),
        ]);
        var mapped = model.IsFlat ? pagedQuery : new ObjectLiteralExpressionNode([
            new(new IdentifierNode("params"), parameters, isSpread: true),
            new(new IdentifierNode("query"), pagedQuery),
        ]);
        return new ConditionalExpressionNode(mapPage, mapped, parameters);
    }

    /// <summary>Builds query options while preserving the transport envelope independently of observer selection.</summary>
    /// <param name="operation">The operation performed by the generated query function.</param>
    /// <param name="hookBaseName">The PascalCase name used by the corresponding hooks.</param>
    /// <param name="paramsType">The generated operation parameters, if required.</param>
    /// <param name="hasParams">Whether the operation accepts parameters.</param>
    /// <param name="resultShape">The transport response, hook data type and optional result projection.</param>
    /// <param name="getQueryKeyFnName">The query key factory name.</param>
    /// <param name="getQueryOptionsFnName">The name of the options factory being declared.</param>
    /// <param name="optionsParamsType">The generic input options type name.</param>
    /// <param name="optionsResultType">The generic resolved options type name.</param>
    /// <param name="isInfinite">Whether to build paginated query options.</param>
    /// <returns>The options factory with a scoped projection type.</returns>
    private FunctionDeclarationNode BuildGetQueryOptionsFnInternal(
        IrOperation operation,
        string hookBaseName,
        TypeNode? paramsType,
        bool hasParams,
        HookResultShape resultShape,
        IdentifierNode getQueryKeyFnName,
        IdentifierNode getQueryOptionsFnName,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType,
        bool isInfinite)
    {
        var dataType = resultShape.DataType;
        var optionsRef = new IdentifierExpressionNode(new IdentifierNode("options"));
        var queryOptsRef = new MemberAccessExpressionNode(optionsRef, new IdentifierNode("query"), useOptionalChaining: true);
        var queryKeyFromOpts = new MemberAccessExpressionNode(queryOptsRef, new IdentifierNode("queryKey"), useOptionalChaining: true);
        var pagination = isInfinite && _pagination != null ? new TanStackCursorPaginationAstBuilder(operation, _pagination) : null;

        var queryKeyVar = new VariableDeclarationStatementNode(
            new IdentifierNode("queryKey"),
            _typeBuilder.BuildQueryKeyReturnType(),
            new BinaryExpressionNode(
                queryKeyFromOpts,
                BinaryOperator.NullishCoalescing,
                new CallExpressionNode(
                    new IdentifierExpressionNode(getQueryKeyFnName),
                    hasParams ? new[] { new IdentifierExpressionNode(new IdentifierNode("params")) }.ToImmutableList() : ImmutableList<ExpressionNode>.Empty)));

        var apiCallArgs = new List<ExpressionNode>();
        if (hasParams)
        {
            var requestParameters = new IdentifierExpressionNode(new IdentifierNode("params"));
            apiCallArgs.Add(pagination?.BuildPageParameters() ?? (isInfinite ? BuildInfinitePageParameters(operation, optionsRef, requestParameters) : requestParameters));
        }
        apiCallArgs.Add(new MemberAccessExpressionNode(optionsRef, new IdentifierNode("request"), useOptionalChaining: true));
        apiCallArgs.Add(new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("context")), new IdentifierNode("signal")));
        if (_clientCallbacks && _clientSuffix == TypeScriptOptionIds.Transport.Ky)
        {
            apiCallArgs.Add(new IdentifierExpressionNode(new("undefined")));
            apiCallArgs.Add(new MemberAccessExpressionNode(optionsRef, new("callOptions"), useOptionalChaining: true));
        }

        ExpressionNode queryFnExpr = new CallExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode(operation.MethodName)),
            apiCallArgs.ToImmutableList());
        if (pagination != null)
            queryFnExpr = pagination.BuildValidatedCall(queryFnExpr, resultShape.ClientType);

        var contextType = isInfinite
            ? _typeBuilder.BuildQueryFunctionContextForInfiniteType()
            : _typeBuilder.BuildQueryFunctionContextType();
        var queryParameters = new[] { new ParameterDeclarationNode(new IdentifierNode("context"), contextType, isRequired: true) }.ToImmutableList();
        var queryFnArrow = _queryErrorMessage == null
            ? new ArrowFunctionExpressionNode(queryParameters, resultShape.FinishClientCall(queryFnExpr))
            : new ArrowFunctionExpressionNode(queryParameters,
                TanStackQueryErrorPolicyBuilder.BuildBody(queryFnExpr, _queryErrorMessage, resultShape.FinishClientCall, _detailedValidation), isAsync: true);

        // The transport uses the generated query function. An explicit query key overrides the operation key.
        var returnObjProps = new List<PropertyAssignmentNode>
        {
            new(new IdentifierNode("query"), queryOptsRef, isSpread: true),
            new(new IdentifierNode("queryKey"), new IdentifierExpressionNode(new IdentifierNode("queryKey"))),
            new(new IdentifierNode("queryFn"), queryFnArrow),
        };
        if (isInfinite)
        {
            returnObjProps.Add(new PropertyAssignmentNode(new IdentifierNode("initialPageParam"), new BinaryExpressionNode(
                new MemberAccessExpressionNode(queryOptsRef, new IdentifierNode("initialPageParam"), useOptionalChaining: true),
                BinaryOperator.NullishCoalescing,
                pagination?.BuildInitialPageParam() ?? new LiteralExpressionNode(0, LiteralKind.Number))));
            returnObjProps.Add(new PropertyAssignmentNode(new IdentifierNode("getNextPageParam"), new BinaryExpressionNode(
                new MemberAccessExpressionNode(queryOptsRef, new IdentifierNode("getNextPageParam"), useOptionalChaining: true),
                BinaryOperator.NullishCoalescing,
                pagination?.BuildNextPageParam(dataType, unwrapped: resultShape.Unwrap != null) ?? new ArrowFunctionExpressionNode(
                    ImmutableList<ParameterDeclarationNode>.Empty,
                    new LiteralExpressionNode(null, LiteralKind.Null)))));
        }
        var returnObj = new ObjectLiteralExpressionNode(returnObjProps.ToImmutableList(), type: null, metadata: null, preferMultilineFormat: true);

        var resultType = BuildSelectedOptionsType(optionsResultType);
        var statements = new List<StatementNode>
        {
            queryKeyVar,
            new VariableDeclarationStatementNode(new IdentifierNode("result"), resultType, returnObj),
            new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("result")))
        };

        var parameters = new List<ParameterDeclarationNode>();
        if (hasParams && paramsType != null)
            parameters.Add(new ParameterDeclarationNode(new IdentifierNode("params"), paramsType, isRequired: true));
        parameters.Add(new ParameterDeclarationNode(new IdentifierNode("options"), BuildSelectedOptionsType(optionsParamsType), isRequired: false));

        return new FunctionDeclarationNode(
            getQueryOptionsFnName,
            returnType: resultType,
            parameters: parameters.ToImmutableList(),
            body: new BlockNode(statements.ToImmutableList()),
            isArrowFunction: true,
            documentation: new CommentNode(isInfinite ? "Options for useInfiniteQuery." : "Options for useQuery.", CommentKind.JSDoc),
            isExported: true,
            genericParameters: _typeBuilder.BuildQueryDataParameters(dataType, isInfinite));
    }

    /// <summary>Builds an ordinary observer hook with the inferred selected result.</summary>
    /// <param name="operation">The underlying operation.</param>
    /// <param name="hookBaseName">The PascalCase name used by the hook and its options factory.</param>
    /// <param name="paramsType">The generated operation parameters, if required.</param>
    /// <param name="hasParams">Whether the operation accepts parameters.</param>
    /// <param name="optionsParamsType">The generic input options type name.</param>
    /// <param name="optionsResultType">The generic resolved options type name.</param>
    /// <param name="dataType">The wire result that serves as the default observer data.</param>
    /// <returns>The ordinary React Query hook declaration.</returns>
    private FunctionDeclarationNode BuildUseQueryFn(
        IrOperation operation,
        string hookBaseName,
        TypeNode? paramsType,
        bool hasParams,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType,
        TypeNode dataType)
    {
        var getOptsArgs = hasParams
            ? new[] { new IdentifierExpressionNode(new IdentifierNode("params")), new IdentifierExpressionNode(new IdentifierNode("options")) }.ToImmutableList()
            : new[] { new IdentifierExpressionNode(new IdentifierNode("options")) }.ToImmutableList();

        var body = new BlockNode(new StatementNode[]
        {
            new VariableDeclarationStatementNode(
                new IdentifierNode("queryOptions"),
                BuildSelectedOptionsType(optionsResultType),
                new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode($"get{hookBaseName}QueryOptions")), getOptsArgs)),
            new ReturnStatementNode(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("useQuery")),
                new[] { new IdentifierExpressionNode(new IdentifierNode("queryOptions")), new IdentifierExpressionNode(new IdentifierNode("queryClient")) }.ToImmutableList()))
        }.ToImmutableList());

        var parameters = BuildUseQueryParams(paramsType, hasParams, BuildSelectedOptionsType(optionsParamsType));
        return new FunctionDeclarationNode(
            new IdentifierNode($"use{hookBaseName}"),
            returnType: _typeBuilder.BuildUseQueryResultType(TanStackQueryTypeBuilder.SimpleType("TData")),
            parameters: parameters,
            body: body,
            isArrowFunction: true,
            documentation: new CommentNode("Fetches and caches data.", CommentKind.JSDoc),
            isExported: true,
            genericParameters: _typeBuilder.BuildQueryDataParameters(dataType));
    }

    /// <summary>Builds an infinite observer hook with the inferred selected result.</summary>
    /// <param name="operation">The underlying operation.</param>
    /// <param name="hookBaseName">The PascalCase name used by the hook and its options factory.</param>
    /// <param name="paramsType">The generated operation parameters, if required.</param>
    /// <param name="hasParams">Whether the operation accepts parameters.</param>
    /// <param name="optionsParamsType">The generic input options type name.</param>
    /// <param name="optionsResultType">The generic resolved options type name.</param>
    /// <param name="dataType">The wire result returned for one page.</param>
    /// <returns>The infinite React Query hook declaration.</returns>
    private FunctionDeclarationNode BuildUseInfiniteQueryFn(
        IrOperation operation,
        string hookBaseName,
        TypeNode? paramsType,
        bool hasParams,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType,
        TypeNode dataType)
    {
        var getOptsArgs = hasParams
            ? new[] { new IdentifierExpressionNode(new IdentifierNode("params")), new IdentifierExpressionNode(new IdentifierNode("options")) }.ToImmutableList()
            : new[] { new IdentifierExpressionNode(new IdentifierNode("options")) }.ToImmutableList();

        var body = new BlockNode(new StatementNode[]
        {
            new VariableDeclarationStatementNode(
                new IdentifierNode("queryOptions"),
                BuildSelectedOptionsType(optionsResultType),
                new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode($"get{hookBaseName}InfiniteQueryOptions")), getOptsArgs)),
            new ReturnStatementNode(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("useInfiniteQuery")),
                new[] { new IdentifierExpressionNode(new IdentifierNode("queryOptions")), new IdentifierExpressionNode(new IdentifierNode("queryClient")) }.ToImmutableList()))
        }.ToImmutableList());

        return new FunctionDeclarationNode(
            new IdentifierNode($"use{hookBaseName}Infinite"),
            returnType: _typeBuilder.BuildUseInfiniteQueryResultType(dataType, TanStackQueryTypeBuilder.SimpleType("TData")),
            parameters: BuildUseQueryParams(paramsType, hasParams, BuildSelectedOptionsType(optionsParamsType)),
            body: body,
            isArrowFunction: true,
            documentation: new CommentNode("Fetches paginated data.", CommentKind.JSDoc),
            isExported: true,
            genericParameters: _typeBuilder.BuildQueryDataParameters(dataType, isInfinite: true));
    }

    /// <summary>Builds a prefetch helper that caches wire data while accepting the corresponding observer options.</summary>
    /// <param name="hookBaseName">The PascalCase name used by the hook and its options factory.</param>
    /// <param name="paramsType">The generated operation parameters, if required.</param>
    /// <param name="hasParams">Whether the operation accepts parameters.</param>
    /// <param name="dataType">The wire response envelope.</param>
    /// <param name="optionsParamsType">The generic input options type name.</param>
    /// <param name="optionsResultType">The generic resolved options type name.</param>
    /// <param name="isInfinite">Whether to prefetch paginated data.</param>
    /// <returns>The prefetch helper declaration.</returns>
    private FunctionDeclarationNode BuildPrefetchQueryFn(
        string hookBaseName,
        TypeNode? paramsType,
        bool hasParams,
        TypeNode dataType,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType,
        bool isInfinite)
    {
        var queryKind = isInfinite ? "InfiniteQuery" : "Query";
        var prefetchMethod = (_detailedValidation ? "fetch" : "prefetch") + queryKind;
        var fetch = new CallExpressionNode(
            new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode("queryClient")), new IdentifierNode(prefetchMethod)),
            [new IdentifierExpressionNode(new IdentifierNode("queryOptions"))]);
        if (_detailedValidation)
            fetch = new CallExpressionNode(new MemberAccessExpressionNode(fetch, new IdentifierNode("catch")),
                [new IdentifierExpressionNode(new IdentifierNode("valioPrefetchFailure"))]);
        var getOptsArgs = hasParams
            ? new[] { new IdentifierExpressionNode(new IdentifierNode("params")), new IdentifierExpressionNode(new IdentifierNode("options")) }.ToImmutableList()
            : new[] { new IdentifierExpressionNode(new IdentifierNode("options")) }.ToImmutableList();

        var body = new BlockNode(new StatementNode[]
        {
            new VariableDeclarationStatementNode(
                new IdentifierNode("queryOptions"),
                BuildSelectedOptionsType(optionsResultType),
                new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode($"get{hookBaseName}{queryKind}Options")), getOptsArgs)),
            new ExpressionStatementNode(new AwaitExpressionNode(fetch)),
            new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("queryClient")))
        }.ToImmutableList());

        var parameters = new List<ParameterDeclarationNode>
        {
            new(new IdentifierNode("queryClient"), TanStackQueryTypeBuilder.SimpleType("QueryClient"), isRequired: true)
        };
        if (hasParams && paramsType != null)
            parameters.Add(new ParameterDeclarationNode(new IdentifierNode("params"), paramsType, isRequired: true));
        parameters.Add(new ParameterDeclarationNode(new IdentifierNode("options"), BuildSelectedOptionsType(optionsParamsType), isRequired: false));

        return new FunctionDeclarationNode(
            new IdentifierNode($"prefetch{hookBaseName}{queryKind}"),
            returnType: _typeBuilder.BuildPromiseQueryClientType(),
            parameters: parameters.ToImmutableList(),
            body: body,
            isArrowFunction: true,
            isAsync: true,
            documentation: new CommentNode(isInfinite ? "Prefetches infinite query data." : "Prefetches data into cache.", CommentKind.JSDoc),
            isExported: true,
            genericParameters: _typeBuilder.BuildQueryDataParameters(dataType, isInfinite));
    }

    private FunctionDeclarationNode BuildUseIsFetchingFn(string hookBaseName, TypeNode? paramsType, bool hasParams)
    {
        var getKeyCall = new CallExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode($"get{hookBaseName}QueryKey")),
            hasParams ? new[] { new IdentifierExpressionNode(new IdentifierNode("params")) }.ToImmutableList() : ImmutableList<ExpressionNode>.Empty);

        var body = new BlockNode(new[]
        {
            new ReturnStatementNode(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("useIsFetching")),
                new[] { new ObjectLiteralExpressionNode(new[] { new PropertyAssignmentNode(new IdentifierNode("queryKey"), getKeyCall) }.ToImmutableList()) }.ToImmutableList()))
        }.ToImmutableList());

        // params is required because get{Hook}QueryKey inlines params.route.id / params.query and requires it.
        var parameters = hasParams && paramsType != null
            ? new[] { new ParameterDeclarationNode(new IdentifierNode("params"), paramsType, isRequired: true) }.ToImmutableList()
            : ImmutableList<ParameterDeclarationNode>.Empty;

        return new FunctionDeclarationNode(
            new IdentifierNode($"useIsFetching{hookBaseName}"),
            returnType: TanStackQueryTypeBuilder.SimpleType("number", isPrimitive: true),
            parameters: parameters,
            body: body,
            isArrowFunction: true,
            documentation: new CommentNode("Returns true if this query is currently fetching.", CommentKind.JSDoc),
            isExported: true);
    }

    /// <summary>References a generated options type bound to the enclosing function's observer data variable.</summary>
    /// <param name="typeName">The generated options interface or alias name.</param>
    /// <returns>The options reference with the current observer type argument.</returns>
    private static TypeNode BuildSelectedOptionsType(IdentifierNode typeName) =>
        TanStackQueryTypeBuilder.GenericType(typeName.Name, TanStackQueryTypeBuilder.SimpleType("TData"));

    /// <summary>Builds the common parameters of ordinary and infinite generated hooks.</summary>
    /// <param name="paramsType">The generated operation parameters, if required.</param>
    /// <param name="hasParams">Whether the operation accepts parameters.</param>
    /// <param name="optionsParamsType">The resolved input options type expression.</param>
    /// <returns>The ordered hook parameters.</returns>
    private static IReadOnlyList<ParameterDeclarationNode> BuildUseQueryParams(
        TypeNode? paramsType,
        bool hasParams,
        TypeNode optionsParamsType)
    {
        var list = new List<ParameterDeclarationNode>();
        if (hasParams && paramsType != null)
            list.Add(new ParameterDeclarationNode(new IdentifierNode("params"), paramsType, isRequired: true));
        list.Add(new ParameterDeclarationNode(new IdentifierNode("options"), optionsParamsType, isRequired: false));
        list.Add(new ParameterDeclarationNode(new IdentifierNode("queryClient"), TanStackQueryTypeBuilder.SimpleType("QueryClient"), isRequired: false));
        return list;
    }

    /// <summary>
    /// Builds the <c>get…MutationOptions</c> factory whose <c>mutationFn</c> calls the generated client function.
    /// </summary>
    /// <remarks>
    /// For a <b>parameterless</b> operation the mutation's variables type is <c>void</c>, and the client
    /// function's first parameter is its <c>options</c> slot (e.g. <c>AxiosRequestConfig</c>). Forwarding the
    /// <c>variables</c> (typed <c>void</c>) argument would land <c>void</c> in that slot — TS2345. So when
    /// <paramref name="hasParams"/> is <see langword="false"/> the arrow keeps a <c>_variables</c> placeholder
    /// (named with a leading underscore to satisfy <c>noUnusedParameters</c>, and still typed to keep the
    /// arrow assignable to <c>MutationFunction&lt;TData, void&gt;</c>) but calls the client function with
    /// <c>requestOptions</c> only, so <c>requestOptions</c> occupies the correct <c>options</c> slot.
    /// </remarks>
    /// <param name="operation">The mutation operation.</param>
    /// <param name="hookBaseName">The PascalCase hook base name.</param>
    /// <param name="hasParams">Whether the operation has request parameters; see the remarks for the parameterless behavior.</param>
    /// <param name="variablesType">The <c>TVariables</c> type node (<c>void</c> when <paramref name="hasParams"/> is <see langword="false"/>).</param>
    /// <param name="optionsParamsType">The generated <c>Get…MutationOptionsParams</c> type name.</param>
    /// <param name="optionsResultType">The generated <c>Get…MutationOptionsResult</c> type name.</param>
    /// <param name="finishClientCall">Turns the raw client call into the <c>mutationFn</c> body (identity unless results are unwrapped).</param>
    /// <returns>The exported <c>get…MutationOptions</c> arrow function declaration.</returns>
    private FunctionDeclarationNode BuildGetMutationOptionsFn(
        IrOperation operation,
        string hookBaseName,
        bool hasParams,
        TypeNode variablesType,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType,
        Func<ExpressionNode, ExpressionNode> finishClientCall)
    {
        var mutationKey = new ArrayLiteralExpressionNode(
            new[] { new LiteralExpressionNode(_namingConverter.ToCamelCase(operation.MethodName), LiteralKind.String) }.ToImmutableList());

        // MutationFunction<TData, TVariables> = (variables, context: MutationFunctionContext) => Promise<TData>.
        // Parameterless mutations have TVariables = void: keep a (`_`-prefixed) placeholder param but do NOT
        // forward it to the client function, otherwise `void` lands in the client's options slot (TS2345).
        var contextParam = new ParameterDeclarationNode(new IdentifierNode("_context"), _typeBuilder.BuildMutationFunctionContextType(), isRequired: true);
        var variablesParamName = hasParams ? "variables" : "_variables";
        var clientCallArgs = new List<ExpressionNode>();
        if (hasParams)
            clientCallArgs.Add(new IdentifierExpressionNode(new("variables")));
        clientCallArgs.Add(new IdentifierExpressionNode(new("requestOptions")));
        if (_clientCallbacks && _clientSuffix == TypeScriptOptionIds.Transport.Ky)
        {
            clientCallArgs.Add(new IdentifierExpressionNode(new("undefined")));
            clientCallArgs.Add(new IdentifierExpressionNode(new("undefined")));
            clientCallArgs.Add(new MemberAccessExpressionNode(new IdentifierExpressionNode(new("options")), new("callOptions"), useOptionalChaining: true));
        }
        var mutationFn = new ArrowFunctionExpressionNode(
            new[] { new ParameterDeclarationNode(new IdentifierNode(variablesParamName), variablesType, isRequired: true), contextParam }.ToImmutableList(),
            finishClientCall(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode(operation.MethodName)),
                clientCallArgs.ToImmutableList())));

        // BUG #11 (mutation): spread the caller's mutation options first (onSuccess / onError / retry /
        // onMutate / …); the generated mutationKey/mutationFn are appended afterwards so they win.
        var mutationOptsRef = new MemberAccessExpressionNode(
            new IdentifierExpressionNode(new IdentifierNode("options")),
            new IdentifierNode("mutation"),
            useOptionalChaining: true);
        var resultObj = new ObjectLiteralExpressionNode(new PropertyAssignmentNode[]
        {
            new(new IdentifierNode("mutation"), mutationOptsRef, isSpread: true),
            new(new IdentifierNode("mutationKey"), mutationKey),
            new(new IdentifierNode("mutationFn"), mutationFn),
        }.ToImmutableList(), type: null, metadata: null, preferMultilineFormat: true);

        var body = new BlockNode(new StatementNode[]
        {
            new VariableDeclarationStatementNode(
                new IdentifierNode("requestOptions"),
                _clientCallbacks ? null : _typeBuilder.BuildRequestOptionsType(),
                new MemberAccessExpressionNode(
                    new BinaryExpressionNode(
                        new IdentifierExpressionNode(new IdentifierNode("options")),
                        BinaryOperator.NullishCoalescing,
                        new ObjectLiteralExpressionNode(ImmutableList<PropertyAssignmentNode>.Empty)),
                    new IdentifierNode("request"))),
            new VariableDeclarationStatementNode(
                new IdentifierNode("result"),
                new SimpleTypeNode(optionsResultType, isPrimitive: false),
                resultObj),
            new ReturnStatementNode(new IdentifierExpressionNode(new IdentifierNode("result")))
        }.ToImmutableList());

        return new FunctionDeclarationNode(
            new IdentifierNode($"get{hookBaseName}MutationOptions"),
            returnType: new SimpleTypeNode(optionsResultType, isPrimitive: false),
            parameters: new[] { new ParameterDeclarationNode(new IdentifierNode("options"), new SimpleTypeNode(optionsParamsType, isPrimitive: false), isRequired: false) }.ToImmutableList(),
            body: body,
            isArrowFunction: true,
            documentation: new CommentNode("Options for useMutation.", CommentKind.JSDoc),
            isExported: true);
    }

    private FunctionDeclarationNode BuildUseMutationFn(
        IrOperation operation,
        string hookBaseName,
        IdentifierNode optionsParamsType,
        IdentifierNode optionsResultType,
        TypeNode dataType,
        TypeNode variablesType)
    {
        var body = new BlockNode(new StatementNode[]
        {
            new VariableDeclarationStatementNode(
                new IdentifierNode("mutationOptions"),
                new SimpleTypeNode(optionsResultType, isPrimitive: false),
                new CallExpressionNode(new IdentifierExpressionNode(new IdentifierNode($"get{hookBaseName}MutationOptions")), new[] { new IdentifierExpressionNode(new IdentifierNode("options")) }.ToImmutableList())),
            new ReturnStatementNode(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("useMutation")),
                new[] { new IdentifierExpressionNode(new IdentifierNode("mutationOptions")), new IdentifierExpressionNode(new IdentifierNode("queryClient")) }.ToImmutableList()))
        }.ToImmutableList());

        return new FunctionDeclarationNode(
            new IdentifierNode($"use{hookBaseName}"),
            returnType: _typeBuilder.BuildUseMutationResultType(dataType, variablesType),
            parameters: new[]
            {
                new ParameterDeclarationNode(new IdentifierNode("options"), new SimpleTypeNode(optionsParamsType, isPrimitive: false), isRequired: false),
                new ParameterDeclarationNode(new IdentifierNode("queryClient"), TanStackQueryTypeBuilder.SimpleType("QueryClient"), isRequired: false)
            }.ToImmutableList(),
            body: body,
            isArrowFunction: true,
            documentation: new CommentNode("Mutation hook.", CommentKind.JSDoc),
            isExported: true);
    }

    private FunctionDeclarationNode BuildUseIsMutatingFn(IrOperation operation, string hookBaseName)
    {
        var mutationKey = new ArrayLiteralExpressionNode(
            new[] { new LiteralExpressionNode(_namingConverter.ToCamelCase(operation.MethodName), LiteralKind.String) }.ToImmutableList());

        var body = new BlockNode(new[]
        {
            new ReturnStatementNode(new CallExpressionNode(
                new IdentifierExpressionNode(new IdentifierNode("useIsMutating")),
                new[] { new ObjectLiteralExpressionNode(new[] { new PropertyAssignmentNode(new IdentifierNode("mutationKey"), mutationKey) }.ToImmutableList()) }.ToImmutableList()))
        }.ToImmutableList());

        return new FunctionDeclarationNode(
            new IdentifierNode($"useIsMutating{hookBaseName}"),
            returnType: TanStackQueryTypeBuilder.SimpleType("number", isPrimitive: true),
            parameters: ImmutableList<ParameterDeclarationNode>.Empty,
            body: body,
            isArrowFunction: true,
            documentation: new CommentNode("Returns true if this mutation is in progress.", CommentKind.JSDoc),
            isExported: true);
    }
}
