using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.JsDoc;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;

namespace ValIO.Generators.TypeScript.Swr.Ast.Builders;

/// <summary>Builds React SWR keys, typed options and hooks from the selected operation's actual callable API.</summary>
/// <param name="naming">The generated client naming rules.</param>
/// <param name="clientSuffix">The resolved client module suffix.</param>
/// <param name="callOptions">Whether Ky accepts a separate diagnostic options argument.</param>
public sealed class SwrHookAstBuilder(INamingConverter naming, string clientSuffix, bool callOptions)
{
    /// <summary>Builds the full module without importing transport-specific model or option types.</summary>
    /// <param name="operation">The finalized operation wrapped by the hook.</param>
    /// <param name="isMutation">Whether to defer the operation until the caller triggers it.</param>
    /// <returns>The executable module and its exported TypeScript declarations.</returns>
    public SourceFileNode BuildHookSourceFile(IrOperation operation, bool isMutation)
    {
        var file = naming.ToCamelCase(operation.OriginalMethodName);
        var name = naming.ToPascalCase(operation.MethodName);
        var model = TypeScriptParameterModel.Create(operation);
        var hasParams = model.HasRoute || model.HasQuery || model.HasHeaders || model.HasBody || model.HasForm;
        var client = new MemberAccessExpressionNode(Id("operationClient"), new(operation.MethodName));
        var parameters = Generic("Parameters", new TypeQueryTypeNode(client));
        var variables = hasParams ? ParameterType(parameters, 0) : Type("never");
        var emptyRead = !isMutation && operation.Responses.All(response => response.Type is null);
        var data = Type($"{name}SwrData");
        var dataAlias = new TypeAliasDeclarationNode(data.Name, emptyRead
            ? Type("null")
            : Generic("Awaited", Generic("ReturnType", new TypeQueryTypeNode(client))));
        var key = BuildKey(operation, model, name, !isMutation && hasParams ? variables : null, isMutation);
        var keyType = Generic("ReturnType", new TypeQueryTypeNode(new IdentifierExpressionNode(key.Name)));
        var genericTypes = new List<TypeNode> { data, Type("unknown") };
        if (isMutation)
            genericTypes.AddRange([keyType, variables]);

        var package = isMutation ? "swr/mutation" : "swr";
        var libraryHook = isMutation ? "useSWRMutation" : "useSWR";
        var configuration = isMutation ? "SWRMutationConfiguration" : "SWRConfiguration";
        var options = BuildOptions(name, parameters, hasParams, isMutation, new GenericTypeNode(new(configuration), genericTypes));
        var hook = BuildHook(name, client, key, keyType, options, hasParams ? variables : null, libraryHook,
            genericTypes, isMutation, emptyRead);
        return new SourceFileNode(
            imports: [
                new ImportNode([new(libraryHook)], package, ImportKind.Default),
                new ImportNode([new(configuration)], package, isTypeOnly: true),
                new ImportNode([new("operationClient")], $"./{file}.{clientSuffix}", ImportKind.Namespace),
            ],
            declarations: [dataAlias, key, options, hook],
            fileDocumentation: TypeScriptDoc.FileHeader($"{file}.swr.ts", $"endpoints/{file}",
                $"React SWR adapter for the {operation.MethodName} operation."));
    }

    /// <summary>Keeps cache keys independent of clients, credentials, signals, and observer callbacks.</summary>
    /// <param name="operation">The operation supplying stable cache identity.</param>
    /// <param name="model">The shared flat or aggregate parameter layout.</param>
    /// <param name="name">The public operation name.</param>
    /// <param name="parametersType">The operation input type if read parameters are present.</param>
    /// <param name="isMutation">Whether input is supplied to trigger instead of the key factory.</param>
    /// <returns>The public key factory, also usable with SWR's mutate and unstable_serialize.</returns>
    private static FunctionDeclarationNode BuildKey(IrOperation operation, TypeScriptParameterModel model, string name,
        TypeNode? parametersType, bool isMutation)
    {
        var fields = new List<PropertyAssignmentNode>
        {
            new(new("operation"), new LiteralExpressionNode(operation.OriginalMethodName, LiteralKind.String)),
            new(new("method"), new LiteralExpressionNode(operation.HttpMethod, LiteralKind.String)),
            new(new("scope"), Id("scope")),
        };
        var parameters = new List<ParameterDeclarationNode>();
        if (!isMutation)
        {
            var input = new ArrayLiteralExpressionNode(TypeScriptCacheKey.BuildKeyElements(operation, model,
                includeInfinite: false, includeOperationBody: operation.RequestBody != null));
            fields.Add(new PropertyAssignmentNode(new("input"), input));
            if (parametersType != null)
            {
                var argument = TypeScriptIdentifierUsage.References(input, "params") ? "params" : "_params";
                parameters.Add(new ParameterDeclarationNode(new(argument), parametersType, isRequired: true));
            }
        }
        parameters.Add(new ParameterDeclarationNode(new("scope"), Type("string"), isRequired: false));
        var key = new ObjectLiteralExpressionNode(fields, asConstAssertion: true);
        return new FunctionDeclarationNode(new($"get{name}SwrKey"), parameters: parameters,
            body: new BlockNode([new ReturnStatementNode(key)]), isExported: true,
            documentation: new CommentNode("Builds the SWR key with an optional nonsecret cache scope.", CommentKind.JSDoc));
    }

    /// <summary>Derives all native arguments from the generated client and reserves the fetcher for that client.</summary>
    /// <param name="name">The public operation name.</param>
    /// <param name="parameters">The selected client's parameter tuple.</param>
    /// <param name="hasParams">Whether an operation input precedes the native options.</param>
    /// <param name="isMutation">Whether to omit conditional read options.</param>
    /// <param name="configuration">The parameterized SWR configuration.</param>
    /// <returns>The exported hook options type.</returns>
    private TypeAliasDeclarationNode BuildOptions(string name, TypeNode parameters, bool hasParams,
        bool isMutation, TypeNode configuration)
    {
        var index = hasParams ? 1 : 0;
        var members = new List<TypeLiteralMember>
        {
            new("scope", Type("string"), isOptional: true),
            new("request", ParameterType(parameters, index), isOptional: true),
            new("signal", ParameterType(parameters, index + 1), isOptional: true),
            new("client", ParameterType(parameters, index + 2), isOptional: true),
        };
        if (callOptions)
            members.Add(new TypeLiteralMember("callOptions", ParameterType(parameters, index + 3), isOptional: true));
        if (!isMutation)
            members.Add(new TypeLiteralMember("enabled", Type("boolean"), isOptional: true));
        var swr = Generic("Omit", configuration, new SimpleTypeNode(new("string"), literalValue: "fetcher"));
        members.Add(new TypeLiteralMember("swr", swr, isOptional: true));
        return new TypeAliasDeclarationNode(new($"{name}SwrOptions"), new TypeLiteralNode(members));
    }

    /// <summary>Builds a hook forwarding native options and the caller's signal without intercepting failures.</summary>
    /// <param name="name">The public operation name.</param>
    /// <param name="client">The imported operation function.</param>
    /// <param name="key">The generated SWR key factory.</param>
    /// <param name="keyType">The inferred factory result.</param>
    /// <param name="options">The generated hook options declaration.</param>
    /// <param name="variables">The operation parameters, when present.</param>
    /// <param name="libraryHook">The imported SWR hook name.</param>
    /// <param name="types">The type arguments for the SWR hook.</param>
    /// <param name="isMutation">Whether the fetcher reads trigger arguments.</param>
    /// <param name="emptyRead">Whether fulfillment must produce a defined cache value for a void client.</param>
    /// <returns>The public React hook declaration.</returns>
    private FunctionDeclarationNode BuildHook(string name, ExpressionNode client, FunctionDeclarationNode key, TypeNode keyType,
        TypeAliasDeclarationNode options, TypeNode? variables, string libraryHook, IReadOnlyList<TypeNode> types,
        bool isMutation, bool emptyRead)
    {
        var parameters = new List<ParameterDeclarationNode>();
        var fetcherParameters = new List<ParameterDeclarationNode>();
        var keyArguments = new List<ExpressionNode>();
        var arguments = new List<ExpressionNode>();
        if (variables != null && isMutation)
        {
            fetcherParameters.Add(new ParameterDeclarationNode(new("_key"), keyType, isRequired: true));
            var trigger = new TypeLiteralNode([new TypeLiteralMember("arg", variables)]);
            fetcherParameters.Add(new ParameterDeclarationNode(new("trigger"), trigger, isRequired: true));
            arguments.Add(new MemberAccessExpressionNode(Id("trigger"), new("arg")));
        }
        else if (variables != null)
        {
            parameters.Add(new ParameterDeclarationNode(new("params"), variables, isRequired: true));
            keyArguments.Add(Id("params"));
            arguments.Add(Id("params"));
        }
        parameters.Add(new ParameterDeclarationNode(new("options"), new SimpleTypeNode(options.Name), isRequired: false));
        keyArguments.Add(Option("scope"));
        ExpressionNode cacheKey = new CallExpressionNode(new IdentifierExpressionNode(key.Name), keyArguments);
        if (!isMutation)
        {
            var disabled = new BinaryExpressionNode(Option("enabled"), BinaryOperator.Equal,
                new LiteralExpressionNode(false, LiteralKind.Boolean));
            cacheKey = new ConditionalExpressionNode(disabled, new LiteralExpressionNode(null, LiteralKind.Null), cacheKey);
        }
        arguments.AddRange([Option("request"), Option("signal"), Option("client")]);
        if (callOptions)
            arguments.Add(Option("callOptions"));
        ExpressionNode invoke = new CallExpressionNode(client, arguments);
        if (emptyRead)
            invoke = new CallExpressionNode(new MemberAccessExpressionNode(invoke, new("then")),
                [new ArrowFunctionExpressionNode([], new LiteralExpressionNode(null, LiteralKind.Null))]);
        var fetcher = new ArrowFunctionExpressionNode(fetcherParameters, invoke);
        var hook = new CallExpressionNode(Id(libraryHook), [cacheKey, fetcher, Option("swr")], typeArguments: types);
        return new FunctionDeclarationNode(new($"use{name}"), parameters: parameters, isExported: true,
            body: new BlockNode([new ReturnStatementNode(hook)]),
            documentation: new CommentNode(isMutation ? "Runs a mutation when triggered." : "Reads and revalidates the SWR cache.",
                CommentKind.JSDoc));
    }

    /// <summary>Selects a native argument without redeclaring transport options.</summary>
    /// <param name="tuple">The function parameter tuple.</param>
    /// <param name="index">The zero-based position of the argument.</param>
    /// <returns>The exact indexed-access type.</returns>
    private static TypeNode ParameterType(TypeNode tuple, int index) =>
        new IndexedAccessTypeNode(tuple, new SimpleTypeNode(new("number"), literalValue: index));

    /// <summary>Builds a generic type reference.</summary>
    /// <param name="name">The generic identifier.</param>
    /// <param name="types">The ordered type arguments.</param>
    /// <returns>The parameterized type.</returns>
    private static GenericTypeNode Generic(string name, params TypeNode[] types) => new(new(name), types);

    /// <summary>Builds a non-generic type reference.</summary>
    /// <param name="name">The type identifier.</param>
    /// <returns>The named type node.</returns>
    private static SimpleTypeNode Type(string name) => new(new(name));

    /// <summary>Reads an optional hook setting.</summary>
    /// <param name="name">The property name on the options argument.</param>
    /// <returns>The optional member expression.</returns>
    private static MemberAccessExpressionNode Option(string name) => new(Id("options"), new(name), useOptionalChaining: true);

    /// <summary>References a local binding.</summary>
    /// <param name="name">The binding's identifier.</param>
    /// <returns>The identifier expression.</returns>
    private static IdentifierExpressionNode Id(string name) => new(new(name));
}
