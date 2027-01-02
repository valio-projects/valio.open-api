using System.Collections.Immutable;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Generators.TypeScript.Ast.Nodes;

namespace ValIO.Generators.TypeScript.TanStackQuery.Ast.Builders;

/// <summary>
/// Строит TypeNode и DeclarationNode для TanStack Query hook типов.
/// Использует AST-узлы вместо строк.
/// </summary>
public sealed class TanStackQueryTypeBuilder
{
    private readonly INamingConverter _namingConverter;
    private readonly bool _hookUsesAxios;
    /// <summary>Distinguishes configured opaque cursor pages from legacy numeric infinite-query placeholders.</summary>
    private readonly bool _cursorPagination;

    /// <summary>Creates framework type nodes for one generated operation.</summary>
    /// <param name="namingConverter">The generated declaration naming policy.</param>
    /// <param name="hookUsesAxios">Whether native request options use Axios instead of Fetch.</param>
    /// <param name="cursorPagination">Whether page parameters are opaque optional strings.</param>
    /// <exception cref="ArgumentNullException">The naming converter is null.</exception>
    public TanStackQueryTypeBuilder(INamingConverter namingConverter, bool hookUsesAxios = true, bool cursorPagination = false)
    {
        _namingConverter = namingConverter ?? throw new ArgumentNullException(nameof(namingConverter));
        _hookUsesAxios = hookUsesAxios;
        _cursorPagination = cursorPagination;
    }

    /// <summary>SimpleTypeNode для примитива или идентификатора</summary>
    public static TypeNode SimpleType(string name, bool isPrimitive = false) =>
        new SimpleTypeNode(new IdentifierNode(name), isPrimitive);

    /// <summary>GenericTypeNode: Name&lt;T1, T2, ...&gt;</summary>
    public static TypeNode GenericType(string name, params TypeNode[] typeArguments) =>
        new GenericTypeNode(
            new IdentifierNode(name),
            typeArguments.ToImmutableList());

    /// <summary>ArrayTypeNode: readonly T[]</summary>
    public static TypeNode ReadonlyArray(TypeNode elementType) =>
        new ArrayTypeNode(elementType, isReadOnly: true);

    /// <summary>OptionalTypeNode: T | undefined</summary>
    public static TypeNode Optional(TypeNode inner) =>
        new OptionalTypeNode(inner);

    /// <summary>UnionTypeNode: T1 | T2</summary>
    public static TypeNode Union(params TypeNode[] types) =>
        new UnionTypeNode(types.ToImmutableList());

    /// <summary>Partial&lt;T&gt;</summary>
    public static TypeNode Partial(TypeNode inner) =>
        GenericType("Partial", inner);

    /// <summary>InfiniteData&lt;T&gt;</summary>
    public static TypeNode InfiniteData(TypeNode inner) =>
        GenericType("InfiniteData", inner);

    public TypeNode BuildDataType(string? resultTypeName) =>
        resultTypeName != null ? SimpleType(resultTypeName) : SimpleType("void", isPrimitive: true);

    public TypeNode BuildVariablesType(string? paramsTypeName) =>
        paramsTypeName != null ? SimpleType(paramsTypeName) : SimpleType("void", isPrimitive: true);

    public TypeNode BuildQueryKeyReturnType() =>
        ReadonlyArray(SimpleType("unknown", isPrimitive: true));

    /// <summary>QueryFunctionContext для обычного query (queryKey из getXxxQueryKey)</summary>
    public TypeNode BuildQueryFunctionContextType() =>
        GenericType("QueryFunctionContext", BuildQueryKeyReturnType());

    /// <summary>Builds an infinite-query context with the configured page parameter type.</summary>
    /// <returns>A context whose page parameter is an opaque cursor or the legacy numeric placeholder.</returns>
    public TypeNode BuildQueryFunctionContextForInfiniteType() =>
        GenericType("QueryFunctionContext", BuildQueryKeyReturnType(), BuildPageParamType());

    /// <summary>Builds the page parameter type without coercing opaque cursor tokens to numbers.</summary>
    /// <returns>Optional string for configured cursor pagination; number otherwise.</returns>
    public TypeNode BuildPageParamType() => _cursorPagination
        ? Optional(SimpleType("string", isPrimitive: true))
        : SimpleType("number", isPrimitive: true);

    /// <summary>Preserves opaque cursor types in the stored infinite-query pages.</summary>
    /// <param name="inner">The response type of each page.</param>
    /// <returns>The framework's infinite-data wrapper.</returns>
    private TypeNode BuildInfiniteData(TypeNode inner) => _cursorPagination
        ? GenericType("InfiniteData", inner, BuildPageParamType())
        : InfiniteData(inner);

    /// <summary>MutationFunctionContext для mutationFn (variables, context) => Promise&lt;TData&gt;</summary>
    public TypeNode BuildMutationFunctionContextType() =>
        SimpleType("MutationFunctionContext");

    public TypeNode BuildRequestOptionsType() =>
        Union(
            SimpleType(_hookUsesAxios ? "AxiosRequestConfig" : "RequestInit"),
            SimpleType("undefined", isPrimitive: true));

    /// <summary>Declares native request and operation-specific options alongside mutation callbacks.</summary>
    /// <param name="hookBaseName">The generated operation name.</param>
    /// <param name="dataType">The resolved mutation value.</param>
    /// <param name="variablesType">The parameter object type or void.</param>
    /// <param name="requestType">The exact client request type for hooks with callbacks.</param>
    /// <param name="callOptionsType">The separate observer argument for native Ky operations.</param>
    /// <returns>The mutation options accepted by the generated factory.</returns>
    public InterfaceDeclarationNode BuildMutationOptionsParamsInterface(
        string hookBaseName,
        TypeNode dataType,
        TypeNode variablesType,
        TypeNode? requestType = null,
        TypeNode? callOptionsType = null)
    {
        // UseMutationOptions<TData, TError, TVariables, TOnMutateResult>
        var mutationOptionsType = GenericType("UseMutationOptions", dataType, SimpleType("Error"), variablesType);
        return new InterfaceDeclarationNode(
            name: new IdentifierNode($"Get{hookBaseName}MutationOptionsParams"),
            accessModifier: AccessModifier.Public,
            baseTypes: ImmutableList<TypeNode>.Empty,
            members: [
                new PropertySignatureNode(
                    new IdentifierNode("mutation"),
                    mutationOptionsType,
                    isRequired: false),
                .. RequestMembers(requestType, callOptionsType)
            ]);
    }

    /// <summary>Shares the transport argument declarations across ordinary, infinite and mutation options.</summary>
    /// <param name="requestType">The client request type, if it extends the default options.</param>
    /// <param name="callOptionsType">The separate Ky diagnostic options, when enabled.</param>
    /// <returns>The optional request and observer properties in client order.</returns>
    private IEnumerable<DeclarationNode> RequestMembers(TypeNode? requestType, TypeNode? callOptionsType)
    {
        yield return new PropertySignatureNode(new("request"),
            requestType ?? SimpleType(_hookUsesAxios ? "AxiosRequestConfig" : "RequestInit"), isRequired: false);
        if (callOptionsType != null)
            yield return new PropertySignatureNode(new("callOptions"), callOptionsType, isRequired: false);
    }

    /// <summary>
    /// Builds the <c>Get{hookBaseName}MutationOptionsResult</c> type alias — the full
    /// <c>UseMutationOptions&lt;TData, Error, TVariables&gt;</c> object returned by <c>get…MutationOptions</c>.
    /// </summary>
    /// <remarks>
    /// Mirrors <see cref="BuildQueryOptionsResultTypeAlias"/>: the factory returns the complete options object
    /// (the caller's <c>options.mutation</c> merged with the generated <c>mutationKey</c>/<c>mutationFn</c>).
    /// The result therefore has to be the full <c>UseMutationOptions</c> and not a narrow
    /// <c>{ mutationKey; mutationFn }</c> shape — otherwise the caller's <c>onSuccess</c>/<c>onError</c>/
    /// <c>retry</c>/… would be dropped at the type level even though they are present at runtime (BUG #11).
    /// </remarks>
    /// <param name="hookBaseName">The PascalCase hook base name (e.g. <c>AddPet</c>).</param>
    /// <param name="dataType">The mutation's <c>TData</c> type node.</param>
    /// <param name="variablesType">The mutation's <c>TVariables</c> type node.</param>
    /// <returns>The exported <c>Get{hookBaseName}MutationOptionsResult</c> type alias declaration.</returns>
    /// <seealso cref="BuildMutationOptionsParamsInterface"/>
    public TypeAliasDeclarationNode BuildMutationOptionsResultTypeAlias(
        string hookBaseName,
        TypeNode dataType,
        TypeNode variablesType)
    {
        // UseMutationOptions<TData, TError, TVariables> — TContext defaults to unknown, matching the params interface.
        var type = GenericType("UseMutationOptions", dataType, SimpleType("Error"), variablesType);
        return new TypeAliasDeclarationNode(new IdentifierNode($"Get{hookBaseName}MutationOptionsResult"), type);
    }

    /// <summary>Declares the options override with a selectable observer data type.</summary>
    /// <param name="hookBaseName">The PascalCase operation name.</param>
    /// <param name="dataType">The wire response envelope.</param>
    /// <param name="isInfinite">Whether the observer reads accumulated pages.</param>
    /// <param name="additionalMembers">Operation-specific options beside the query and request options.</param>
    /// <param name="requestType">The exact client request type for hooks with callbacks.</param>
    /// <param name="callOptionsType">The separate observer argument for native Ky operations.</param>
    /// <returns>The options interface with its default observer data type.</returns>
    public InterfaceDeclarationNode BuildQueryOptionsParamsInterface(
        string hookBaseName,
        TypeNode dataType,
        bool isInfinite,
        IReadOnlyList<DeclarationNode>? additionalMembers = null,
        TypeNode? requestType = null,
        TypeNode? callOptionsType = null)
    {
        var selectedData = SimpleType("TData");
        var queryType = isInfinite ? BuildUseInfiniteQueryOptionsType(dataType, selectedData) : BuildUseQueryOptionsType(dataType, selectedData);
        List<DeclarationNode> members =
        [
            new PropertySignatureNode(new IdentifierNode("query"), Partial(queryType), isRequired: false),
            .. RequestMembers(requestType, callOptionsType)
        ];
        if (additionalMembers != null)
            members.AddRange(additionalMembers);

        return new GenericInterfaceDeclarationNode(
            name: new IdentifierNode($"Get{hookBaseName}{(isInfinite ? "Infinite" : "")}QueryOptionsParams"),
            genericParameters: BuildQueryDataParameters(dataType, isInfinite),
            members: members);
    }

    /// <summary>Declares the full TanStack options returned by an operation's options factory.</summary>
    /// <param name="hookBaseName">The PascalCase operation name.</param>
    /// <param name="dataType">The wire response envelope.</param>
    /// <param name="isInfinite">Whether the observer reads accumulated pages.</param>
    /// <returns>The result alias with its own scoped observer data parameter.</returns>
    public TypeAliasDeclarationNode BuildQueryOptionsResultTypeAlias(
        string hookBaseName,
        TypeNode dataType,
        bool isInfinite)
    {
        var name = $"Get{hookBaseName}{(isInfinite ? "Infinite" : "")}QueryOptionsResult";
        var selectedData = SimpleType("TData");
        var type = isInfinite ? BuildUseInfiniteQueryOptionsType(dataType, selectedData) : BuildUseQueryOptionsType(dataType, selectedData);
        return new TypeAliasDeclarationNode(new IdentifierNode(name), type, genericParameters: BuildQueryDataParameters(dataType, isInfinite));
    }

    /// <summary>Declares the selected value, defaulting to the wire response or the accumulated pages.</summary>
    /// <param name="dataType">The wire response envelope.</param>
    /// <param name="isInfinite">Whether the observer reads accumulated pages.</param>
    /// <returns>The single declaration for the observer's <c>TData</c>.</returns>
    public IReadOnlyList<GenericParameterNode> BuildQueryDataParameters(TypeNode dataType, bool isInfinite = false) =>
        [new(new IdentifierNode("TData"), @default: isInfinite ? BuildInfiniteData(dataType) : dataType)];

    /// <summary>Builds ordinary query options with independent wire and selected data types.</summary>
    /// <param name="dataType">The wire response envelope used by the query function and cache callbacks.</param>
    /// <param name="selectedDataType">The observer projection, or null to keep the wire envelope.</param>
    /// <returns>The TanStack ordinary query options type.</returns>
    public TypeNode BuildUseQueryOptionsType(TypeNode dataType, TypeNode? selectedDataType = null) =>
        GenericType("UseQueryOptions", dataType, SimpleType("Error"), selectedDataType ?? dataType, BuildQueryKeyReturnType());

    /// <summary>Builds infinite options with the configured page parameter type and independent observer data.</summary>
    /// <param name="dataType">The wire response envelope for one page.</param>
    /// <param name="selectedDataType">The observer projection, or null to keep the accumulated pages.</param>
    /// <returns>The TanStack infinite query options type.</returns>
    public TypeNode BuildUseInfiniteQueryOptionsType(TypeNode dataType, TypeNode? selectedDataType = null) =>
        GenericType("UseInfiniteQueryOptions", dataType, SimpleType("Error"), selectedDataType ?? BuildInfiniteData(dataType), BuildQueryKeyReturnType(), BuildPageParamType());

    /// <summary>Builds the ordinary observer result exposed to the hook caller.</summary>
    /// <param name="dataType">The observer data type after any selection.</param>
    /// <returns>The TanStack ordinary query result type.</returns>
    public TypeNode BuildUseQueryResultType(TypeNode dataType) =>
        GenericType("UseQueryResult", dataType, SimpleType("Error"));

    /// <summary>Builds the infinite observer result exposed to the hook caller.</summary>
    /// <param name="dataType">The wire response envelope for one page.</param>
    /// <param name="selectedDataType">The observer projection, or null to keep the accumulated pages.</param>
    /// <returns>The TanStack infinite query result type.</returns>
    public TypeNode BuildUseInfiniteQueryResultType(TypeNode dataType, TypeNode? selectedDataType = null) =>
        GenericType("UseInfiniteQueryResult", selectedDataType ?? BuildInfiniteData(dataType), SimpleType("Error"));

    public TypeNode BuildUseMutationResultType(TypeNode dataType, TypeNode variablesType) =>
        GenericType("UseMutationResult", dataType, SimpleType("Error"), variablesType);

    public TypeNode BuildPromiseQueryClientType() =>
        GenericType("Promise", SimpleType("QueryClient"));
}
