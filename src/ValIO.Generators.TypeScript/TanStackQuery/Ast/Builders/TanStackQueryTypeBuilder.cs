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

    public InterfaceDeclarationNode BuildMutationOptionsParamsInterface(
        string hookBaseName,
        TypeNode dataType,
        TypeNode variablesType)
    {
        // UseMutationOptions<TData, TError, TVariables, TOnMutateResult>
        var mutationOptionsType = GenericType("UseMutationOptions", dataType, SimpleType("Error"), variablesType);
        return new InterfaceDeclarationNode(
            name: new IdentifierNode($"Get{hookBaseName}MutationOptionsParams"),
            accessModifier: AccessModifier.Public,
            baseTypes: ImmutableList<TypeNode>.Empty,
            members: new List<DeclarationNode>
            {
                new PropertySignatureNode(
                    new IdentifierNode("mutation"),
                    mutationOptionsType,
                    isRequired: false),
                new PropertySignatureNode(
                    new IdentifierNode("request"),
                    SimpleType(_hookUsesAxios ? "AxiosRequestConfig" : "RequestInit"),
                    isRequired: false)
            }.ToImmutableList());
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

    /// <summary>Builds caller query options with the operation's configured cursor type.</summary>
    /// <param name="hookBaseName">The generated hook name prefix.</param>
    /// <param name="dataType">The generated response union.</param>
    /// <param name="isInfinite">Whether to expose infinite-query pagination options.</param>
    /// <returns>The exported options interface.</returns>
    public InterfaceDeclarationNode BuildQueryOptionsParamsInterface(
        string hookBaseName,
        TypeNode dataType,
        bool isInfinite)
    {
        var queryKeyType = BuildQueryKeyReturnType();
        // UseQueryOptions<TQueryFnData, TError, TData, TQueryKey> - 4 params
        // UseInfiniteQueryOptions<TQueryFnData, TError, TData, TQueryKey, TPageParam> - 5 params
        TypeNode queryPropType = isInfinite
            ? Partial(GenericType("UseInfiniteQueryOptions", dataType, SimpleType("Error"), BuildInfiniteData(dataType), queryKeyType, BuildPageParamType()))
            : Partial(GenericType("UseQueryOptions", dataType, SimpleType("Error"), dataType, queryKeyType));
        return new InterfaceDeclarationNode(
            name: new IdentifierNode($"Get{hookBaseName}{(isInfinite ? "Infinite" : "")}QueryOptionsParams"),
            accessModifier: AccessModifier.Public,
            baseTypes: ImmutableList<TypeNode>.Empty,
            members: new List<DeclarationNode>
            {
                new PropertySignatureNode(
                    new IdentifierNode("query"),
                    queryPropType,
                    isRequired: false),
                new PropertySignatureNode(
                    new IdentifierNode("request"),
                    SimpleType(_hookUsesAxios ? "AxiosRequestConfig" : "RequestInit"),
                    isRequired: false)
            }.ToImmutableList());
    }

    /// <summary>Builds a full options result type that retains caller-supplied framework settings.</summary>
    /// <param name="hookBaseName">The generated hook name prefix.</param>
    /// <param name="dataType">The generated response union.</param>
    /// <param name="isInfinite">Whether to include the configured page parameter type.</param>
    /// <returns>The exported options result alias.</returns>
    public TypeAliasDeclarationNode BuildQueryOptionsResultTypeAlias(
        string hookBaseName,
        TypeNode dataType,
        bool isInfinite)
    {
        var name = $"Get{hookBaseName}{(isInfinite ? "Infinite" : "")}QueryOptionsResult";
        var queryKeyType = BuildQueryKeyReturnType();
        var type = isInfinite
            ? GenericType("UseInfiniteQueryOptions", dataType, SimpleType("Error"), BuildInfiniteData(dataType), queryKeyType, BuildPageParamType())
            : GenericType("UseQueryOptions", dataType, SimpleType("Error"), dataType, queryKeyType);
        return new TypeAliasDeclarationNode(new IdentifierNode(name), type);
    }

    /// <summary>UseQueryOptions для getXxxQueryOptions (4 params: TQueryFnData, TError, TData, TQueryKey)</summary>
    public TypeNode BuildUseQueryOptionsType(TypeNode dataType) =>
        GenericType("UseQueryOptions", dataType, SimpleType("Error"), dataType, BuildQueryKeyReturnType());

    /// <summary>Builds infinite-query options using this operation's page parameter type.</summary>
    /// <param name="dataType">The response type of each page.</param>
    /// <returns>The complete TanStack infinite-query options type.</returns>
    public TypeNode BuildUseInfiniteQueryOptionsType(TypeNode dataType)
    {
        return GenericType("UseInfiniteQueryOptions", dataType, SimpleType("Error"), BuildInfiniteData(dataType), BuildQueryKeyReturnType(), BuildPageParamType());
    }

    public TypeNode BuildUseQueryResultType(TypeNode dataType) =>
        GenericType("UseQueryResult", dataType, SimpleType("Error"));

    /// <summary>Builds the infinite-query hook result without discarding configured cursor types.</summary>
    /// <param name="dataType">The response type of each page.</param>
    /// <returns>The framework's query result wrapper.</returns>
    public TypeNode BuildUseInfiniteQueryResultType(TypeNode dataType) =>
        GenericType("UseInfiniteQueryResult", BuildInfiniteData(dataType), SimpleType("Error"));

    public TypeNode BuildUseMutationResultType(TypeNode dataType, TypeNode variablesType) =>
        GenericType("UseMutationResult", dataType, SimpleType("Error"), variablesType);

    public TypeNode BuildPromiseQueryClientType() =>
        GenericType("Promise", SimpleType("QueryClient"));
}
