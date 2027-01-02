using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.TanStackQuery.Ast.Builders;

/// <summary>Derives hook options from the selected operation, keeping observers outside native Ky options.</summary>
internal sealed class TanStackClientCall
{
    /// <summary>The imported client function used in both value and type positions.</summary>
    private readonly string _method;

    /// <summary>Locates the request and diagnostic arguments in the generated client signature.</summary>
    /// <param name="method">The imported operation identifier.</param>
    /// <param name="hasParams">Whether the operation takes parameters before native request options.</param>
    /// <param name="clientSuffix">The resolved client transport.</param>
    /// <param name="diagnostics">Whether to expose the selected client's diagnostic options.</param>
    public TanStackClientCall(string method, bool hasParams, string clientSuffix, bool diagnostics)
    {
        _method = method;
        if (!diagnostics) return;
        var index = hasParams ? 1 : 0;
        RequestType = ParameterType(index);
        if (clientSuffix == TypeScriptOptionIds.Transport.Ky)
            CallOptionsType = ParameterType(index + 3);
    }

    /// <summary>Gets the exact request argument including transport-specific callbacks.</summary>
    /// <value>The indexed operation parameter type, or null for ordinary hooks.</value>
    public TypeNode? RequestType { get; }

    /// <summary>Gets the observer options passed after Ky's optional injected client.</summary>
    /// <value>The indexed argument type for diagnostic Ky hooks, otherwise null.</value>
    public TypeNode? CallOptionsType { get; }

    /// <summary>Checks for additional operation callbacks that native request types do not declare.</summary>
    /// <param name="options">The selected generator options.</param>
    /// <param name="clientSuffix">The transport actually wrapped by the query hooks.</param>
    /// <returns>Whether the hook must inherit the generated operation's options.</returns>
    internal static bool HasCallbacks(TypeScriptGenerationOptions? options, string clientSuffix) =>
        options?.UsesTransportDiagnostics(clientSuffix) == true ||
        (clientSuffix != TypeScriptOptionIds.Transport.Ky && options?.EmitResponseParseErrorHook == true);

    /// <summary>Appends transport parameters after framework options for non-React hooks.</summary>
    /// <returns>Optional parameters in client order, excluding framework-owned cancellation and client injection.</returns>
    public IEnumerable<ParameterDeclarationNode> Parameters()
    {
        if (RequestType != null)
            yield return new ParameterDeclarationNode(new("request"), RequestType, isRequired: false);
        if (CallOptionsType != null)
            yield return new ParameterDeclarationNode(new("callOptions"), CallOptionsType, isRequired: false);
    }

    /// <summary>Forwards the query observer's signal and ensures successful bodyless reads are cacheable.</summary>
    /// <param name="parameters">The operation parameters, already unwrapped by the framework when necessary.</param>
    /// <param name="bodyless">Whether the generated client returns a void promise.</param>
    /// <returns>The query callback with its cancellation context.</returns>
    public ArrowFunctionExpressionNode Query(IReadOnlyList<ExpressionNode> parameters, bool bodyless)
    {
        var context = new TypeLiteralNode([new TypeLiteralMember("signal", TanStackQueryTypeBuilder.SimpleType("AbortSignal"))]);
        var call = Invoke(parameters, new MemberAccessExpressionNode(Id("context"), new("signal")));
        return new ArrowFunctionExpressionNode([new ParameterDeclarationNode(new("context"), context, isRequired: true)],
            bodyless ? CacheEmpty(call) : call);
    }

    /// <summary>Builds a native query or mutation invocation with any configured transport arguments.</summary>
    /// <param name="parameters">The operation parameters or mutation variables, if any.</param>
    /// <param name="signal">The query's signal, absent for mutations.</param>
    /// <returns>The generated asynchronous client call.</returns>
    public CallExpressionNode Invoke(IReadOnlyList<ExpressionNode> parameters, ExpressionNode? signal = null)
    {
        var arguments = new List<ExpressionNode>(parameters);
        if (RequestType != null || signal != null)
            arguments.Add(Id(RequestType != null ? "request" : "undefined"));
        if (signal != null || CallOptionsType != null)
            arguments.Add(signal ?? Id("undefined"));
        if (CallOptionsType != null)
            arguments.AddRange([Id("undefined"), Id("callOptions")]);
        return new CallExpressionNode(Id(_method), arguments);
    }

    /// <summary>Maps fulfilled void queries to null without intercepting transport failures.</summary>
    /// <param name="call">The promise returned by a bodyless client operation.</param>
    /// <returns>A promise with a defined cache value.</returns>
    public static ExpressionNode CacheEmpty(ExpressionNode call) =>
        new CallExpressionNode(new MemberAccessExpressionNode(call, new("then")),
            [new ArrowFunctionExpressionNode([], new LiteralExpressionNode(null, LiteralKind.Null))]);

    /// <summary>References the client signature without copying native types or diagnostic imports.</summary>
    /// <param name="index">The zero-based position of the argument.</param>
    /// <returns>An indexed access into the client's parameters tuple.</returns>
    private TypeNode ParameterType(int index) => new IndexedAccessTypeNode(
        TanStackQueryTypeBuilder.GenericType("Parameters", new TypeQueryTypeNode(Id(_method))),
        new SimpleTypeNode(new("number"), literalValue: index));

    /// <summary>References a local binding in a generated callback.</summary>
    /// <param name="name">The binding's identifier.</param>
    /// <returns>The value expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new(name));
}
