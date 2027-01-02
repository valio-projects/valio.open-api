using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;
using ValIO.Generators.CSharp.Ast.Nodes;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Ast.Builders;

/// <summary>Lowers the SignalR contract to C# declarations that use the official runtime.</summary>
/// <param name="options">The same type mapping profile used for DTOs and HTTP signatures.</param>
/// <param name="declaredTypes">SDK declarations that can shadow imported framework types.</param>
internal sealed class CSharpSignalRAstBuilder(CSharpGenerationOptions? options = null, IReadOnlySet<string>? declaredTypes = null)
{
    /// <summary>The runtime connection name, qualified to avoid model-name collisions.</summary>
    private const string ConnectionType = "global::Microsoft.AspNetCore.SignalR.Client.HubConnection";

    /// <summary>The common completion type for invocations and event handlers.</summary>
    private const string TaskName = "global::System.Threading.Tasks.Task";

    /// <summary>Applies the same wire type rules as the model generator.</summary>
    private readonly CSharpIrTypeMapper _types = new(options?.UseDateTimeOffset ?? false, options?.ExternalTypes);

    /// <summary>Controls observer and lifecycle generation independently of HTTP diagnostics.</summary>
    private readonly bool _diagnostics = options?.SignalRDiagnostics == true;

    /// <summary>Indicates whether the emitted hub signatures require the checked JSON scalar converter.</summary>
    /// <value>True once an argument, event or result uses an inline primitive union.</value>
    internal bool UsesJsonPrimitive => _types.UsesJsonPrimitive;

    /// <summary>Derives the interface declaration shared by the hub base and the generation step.</summary>
    /// <param name="hub">The hub that owns the notifications.</param>
    /// <returns>The generated interface name.</returns>
    internal static string EventInterfaceName(IrSignalRHub hub) => "I" + hub.Name + "ClientEvents";

    /// <summary>Builds the server implementation surface and its typed event contract.</summary>
    /// <param name="hub">The validated SignalR hub.</param>
    /// <param name="ns">The output namespace.</param>
    /// <param name="name">The generated hub base name.</param>
    /// <returns>The compilation unit containing both declarations.</returns>
    /// <exception cref="InvalidOperationException">A wire name conflicts with a member of its server declaration.</exception>
    internal CompilationUnitNode BuildHub(IrSignalRHub hub, string ns, string name)
    {
        var eventsName = EventInterfaceName(hub);
        var eventNames = new HashSet<string>(StringComparer.Ordinal) { eventsName };
        foreach (var notification in hub.Events)
            AddMemberName(eventNames, hub, notification, notification.Name, "event");

        var methodNames = new HashSet<string>(StringComparer.Ordinal)
        {
            name, "HubPath", "Clients", "Context", "Groups", "Finalize", "MemberwiseClone",
        };
        foreach (var method in hub.Methods)
            AddMemberName(methodNames, hub, method, method.Name, "method");

        var events = new InterfaceDeclarationNode(new(eventsName),
            members: hub.Events.Select(BuildEventDeclaration).ToArray(),
            documentation: Doc("Events the hub may send to connected clients."));
        var baseType = new GenericTypeNode(new("global::Microsoft.AspNetCore.SignalR.Hub"), [Type(eventsName)]);
        var server = new ClassDeclarationNode(new(name), baseTypes: [baseType],
            members: [BuildPath(hub.Path), .. hub.Methods.Select(BuildServerMethod)],
            documentation: Doc("Defines the callable surface of the hub for an application-owned implementation."))
        {
            IsAbstract = true,
        };

        return BuildFile(ns, [events, server], client: false);
    }

    /// <summary>Restricts a server filter to a generated hub base and its declared RPC names.</summary>
    /// <param name="hub">The wire contract whose metadata is safe to observe.</param>
    /// <param name="ns">The SDK namespace.</param>
    /// <param name="name">The unique filter type name reserved by the generation step.</param>
    /// <returns>A sealed filter exposing the optional application observer.</returns>
    internal CompilationUnitNode BuildHubFilter(IrSignalRHub hub, string ns, string name)
    {
        var observerType = new NullableTypeNode(new GenericTypeNode(new("global::System.Action"), [Type("ValioSignalRDiagnostic")]));
        var observer = new ParameterDeclarationNode(new("onValioDiagnostic"), observerType,
            defaultValue: new LiteralExpressionNode(null, LiteralKind.Null),
            documentation: Doc("Optional thread-safe observer of contract metadata and operation outcomes."));
        var methods = new CollectionExpressionNode(hub.Methods.Select(method => Literal(method.Name)).ToArray());
        var constructor = new ConstructorDeclarationNode(new(name), new BlockNode(), parameters: [observer],
            baseConstructorArguments: [Literal(hub.Name), methods, Ref("onValioDiagnostic")],
            documentation: Doc("Creates a server filter scoped to the generated hub contract."));
        var filter = new ClassDeclarationNode(new(name), isSealed: true, members: [constructor],
            baseTypes: [new GenericTypeNode(new("ValioSignalRHubFilter"), [Type(hub.Name + "HubBase")])],
            documentation: Doc("Observes server lifecycle callbacks and hub methods without inspecting payloads."));
        return BuildFile(ns, [filter], client: false);
    }

    /// <summary>Builds a typed client that uses an existing connection.</summary>
    /// <param name="hub">The validated SignalR hub.</param>
    /// <param name="ns">The output namespace.</param>
    /// <param name="name">The generated client name.</param>
    /// <returns>The compilation unit containing the adapter.</returns>
    /// <exception cref="InvalidOperationException">A generated name collides or an event exceeds the runtime delegate arity.</exception>
    internal CompilationUnitNode BuildClient(IrSignalRHub hub, string ns, string name)
    {
        var hasEventParameters = hub.Events.Any(notification => notification.Parameters.Count > 0);
        var memberNames = new HashSet<string>(StringComparer.Ordinal) { name, "HubPath" };
        if (hasEventParameters)
            memberNames.Add("ParameterType");

        var field = new FieldDeclarationNode(new("_connection"), Type(ConnectionType), isReadOnly: true,
            documentation: Doc("The connection supplied by the application's composition."));
        var assignConnection = new BinaryExpressionNode(ConnectionMember(), BinaryOperator.Assign, Ref("connection"));
        var members = new List<DeclarationNode> { field };
        var parameters = new List<ParameterDeclarationNode>
        {
            new(new("connection"), Type(ConnectionType), documentation: Doc("The configured SignalR connection.")),
        };
        var assignments = new List<StatementNode> { new ExpressionStatementNode(assignConnection) };
        if (_diagnostics)
        {
            memberNames.UnionWith(["StartAsync", "StopAsync", "Dispose"]);
            members.Add(new FieldDeclarationNode(new("_diagnostics"), Type("ValioSignalRDiagnostics"), isReadOnly: true,
                documentation: Doc("Tracks this adapter's subscriptions and connection notifications.")));
            var observer = new NullableTypeNode(new GenericTypeNode(new("global::System.Action"), [Type("ValioSignalRDiagnostic")]));
            parameters.Add(new(new("onValioDiagnostic"), observer, defaultValue: new LiteralExpressionNode(null, LiteralKind.Null),
                documentation: Doc("An optional observer of safe metadata. It may be called on multiple threads.")));
            var create = new CallExpressionNode(Ref("ValioSignalRDiagnostics"),
                [Ref("connection"), Literal(hub.Name), Ref("onValioDiagnostic")], isNewExpression: true);
            assignments.Add(new ExpressionStatementNode(new BinaryExpressionNode(DiagnosticMember(), BinaryOperator.Assign, create)));
        }
        members.Add(new ConstructorDeclarationNode(new(name), new BlockNode(assignments), parameters: parameters,
            documentation: Doc(_diagnostics
                ? "Observes a borrowed connection. Use StartAsync for initial connection diagnostics and dispose this adapter to detach its handlers."
                : "Creates a client over a configured SignalR connection.")));
        members.Add(BuildPath(hub.Path));
        if (_diagnostics)
        {
            members.Add(BuildConnectionOperation("StartAsync", "Starts the supplied connection and reports the initial attempt."));
            members.Add(BuildConnectionOperation("StopAsync", "Stops the supplied connection without disposing it."));
            members.Add(new MethodDeclarationNode(new("Dispose"), Type("void"),
                body: new BlockNode([new ExpressionStatementNode(new CallExpressionNode(DiagnosticMember("Dispose")))]),
                documentation: Doc("Removes this adapter's subscriptions and lifecycle callbacks. The caller retains the connection.")));
        }
        foreach (var method in hub.Methods)
        {
            AddMemberName(memberNames, hub, method, method.Name, "method");
            members.Add(BuildInvocation(method));
        }

        foreach (var notification in hub.Events)
        {
            if (notification.Parameters.Count > 16)
                throw new InvalidOperationException($"SignalR event '{hub.Name}.{notification.Name}' exceeds the C# delegate arity of 16.");

            var subscriptionName = $"On{char.ToUpperInvariant(notification.Name[0])}{notification.Name[1..]}";
            AddMemberName(memberNames, hub, notification, subscriptionName, "event");
            members.Add(BuildSubscription(notification, subscriptionName));
        }

        if (hasEventParameters)
        {
            members.Add(new MethodDeclarationNode(new("ParameterType"), Type("global::System.Type"),
                body: Return(new TypeOfExpressionNode(Type("T"))), accessModifier: AccessModifier.Private,
                documentation: Doc("Gets the SignalR binder type including nullable value types."),
                genericTypeParameters: ["T"], isStatic: true)
            {
                ReturnsDocumentation = "The type used to bind the incoming argument.",
            });
        }

        var client = new ClassDeclarationNode(new(name), isSealed: true, members: members,
            baseTypes: _diagnostics ? [Type("global::System.IDisposable")] : null,
            documentation: Doc("Invokes hub methods and subscribes to notifications using an existing connection."));
        return BuildFile(ns, [client], client: true);
    }

    /// <summary>Builds a cancellation-aware operation on the application-owned connection.</summary>
    /// <param name="method">The client and runtime operation name.</param>
    /// <param name="summary">The operation's public contract.</param>
    /// <returns>The generated start or stop operation.</returns>
    private static MethodDeclarationNode BuildConnectionOperation(string method, string summary) =>
        new(new(method), Type(TaskName),
            [new(new("cancellationToken"), Type("global::System.Threading.CancellationToken"),
                defaultValue: new DefaultExpressionNode(), documentation: Doc("Cancellation of the connection operation."))],
            Return(new CallExpressionNode(DiagnosticMember(method), [Ref("cancellationToken")])), documentation: Doc(summary))
        {
            RemarksDocumentation = "ValioSignalRException and ValioSignalRCanceledException retain the original cause. Only their Diagnostic is intended for telemetry.",
            ReturnsDocumentation = "The asynchronous connection operation.",
        };

    /// <summary>Checks an emitted member against the identifiers in the same declaration.</summary>
    /// <param name="names">The identifiers already in use.</param>
    /// <param name="hub">The source hub shown in diagnostics.</param>
    /// <param name="call">The source method or event.</param>
    /// <param name="emittedName">The identifier used in the C# declaration.</param>
    /// <param name="kind">The contract member kind shown in diagnostics.</param>
    /// <exception cref="InvalidOperationException">The emitted identifier is already in use.</exception>
    private static void AddMemberName(HashSet<string> names, IrSignalRHub hub, IrSignalRCall call, string emittedName, string kind)
    {
        if (!names.Add(emittedName))
            throw new InvalidOperationException($"SignalR {kind} '{hub.Name}.{call.Name}' generates member '{emittedName}', which conflicts with a generated or inherited member.");
    }

    /// <summary>Creates a file with the nullable context and the imports required by the mapped types.</summary>
    /// <param name="ns">The output namespace.</param>
    /// <param name="declarations">The declarations inside the namespace.</param>
    /// <param name="client">Whether SignalR client extensions are used.</param>
    /// <returns>The complete C# syntax tree.</returns>
    private static CompilationUnitNode BuildFile(string ns, IReadOnlyList<DeclarationNode> declarations, bool client)
    {
        var imports = new List<UsingDirectiveNode> { new(new("System")), new(new("System.Collections.Generic")) };
        if (client)
            imports.Add(new(new("Microsoft.AspNetCore.SignalR.Client")));

        return new CompilationUnitNode(imports, [new(new(ns), declarations)])
        {
            EnableNullable = true,
            FileHeader = new CommentNode("<auto-generated />"),
        };
    }

    /// <summary>Declares an event method implemented by the server's client proxy.</summary>
    /// <param name="notification">The outgoing event signature.</param>
    /// <returns>A bodyless client proxy method.</returns>
    private MethodDeclarationNode BuildEventDeclaration(IrSignalRCall notification) =>
        new(new(CSharpIdentifier.Escape(notification.Name)), Type(TaskName), Parameters(notification),
            documentation: Doc($"Delivers the {notification.Name} notification."),
            isInterfaceMethod: true)
        {
            ReturnsDocumentation = "The asynchronous send.",
        };

    /// <summary>Declares the override required from the application-owned hub.</summary>
    /// <param name="call">The incoming method signature.</param>
    /// <returns>An abstract method using the declared result type.</returns>
    private MethodDeclarationNode BuildServerMethod(IrSignalRCall call) =>
        new(new(CSharpIdentifier.Escape(call.Name)), TaskType(call.Result), Parameters(call),
            documentation: Doc($"Handles the {call.Name} invocation."), isAbstract: true)
        {
            ReturnsDocumentation = "The completion of the hub method.",
        };

    /// <summary>Builds a typed invocation with the original argument order and a local cancellation token.</summary>
    /// <param name="call">The incoming method signature.</param>
    /// <returns>The client method calling the existing connection.</returns>
    private MethodDeclarationNode BuildInvocation(IrSignalRCall call)
    {
        var cancellation = "cancellationToken";
        while (call.Parameters.Any(parameter => parameter.Name == cancellation))
            cancellation += "_";

        var parameters = Parameters(call);
        var arguments = new CollectionExpressionNode(parameters.Select(parameter =>
            (ExpressionNode)new IdentifierExpressionNode(parameter.Name)).ToArray());
        var token = "valioToken";
        while (call.Parameters.Any(parameter => parameter.Name == token))
            token += "_";
        var resultType = call.Result is null ? null : MapType(call.Result);
        var invoke = new CallExpressionNode(ConnectionMember("InvokeCoreAsync"),
            [Literal(call.Name), arguments, Ref(_diagnostics ? token : cancellation)], genericTypeArgument: resultType);
        if (_diagnostics)
            invoke = new CallExpressionNode(DiagnosticMember("InvokeAsync"),
                [Literal(call.Name), new LambdaExpressionNode(new(token), invoke), Ref(cancellation)], genericTypeArgument: resultType);

        return new MethodDeclarationNode(new(CSharpIdentifier.Escape(call.Name)), TaskType(call.Result),
            [.. parameters, new(new(cancellation), Type("global::System.Threading.CancellationToken"),
                defaultValue: new DefaultExpressionNode(), documentation: Doc("Cancellation of the local invocation wait."))],
            Return(invoke), documentation: Doc($"Invokes {call.Name} on the connected hub."))
        {
            RemarksDocumentation = _diagnostics
                ? "Inspect Diagnostic on ValioSignalRException or ValioSignalRCanceledException for the stage and outcome. InnerException may contain private data."
                : null,
            ReturnsDocumentation = "The asynchronous hub result.",
        };
    }

    /// <summary>Builds the event binder and handler invocation using the declared positional argument types.</summary>
    /// <param name="notification">The outgoing event signature.</param>
    /// <param name="subscriptionName">The validated name of the C# subscription method.</param>
    /// <returns>The client method returning the individual subscription handle.</returns>
    private MethodDeclarationNode BuildSubscription(IrSignalRCall notification, string subscriptionName)
    {
        var parameterTypes = notification.Parameters.Select(parameter => MapType(parameter.Type)).ToArray();
        var handlerType = new GenericTypeNode(new("global::System.Func"), [.. parameterTypes, Type(TaskName)]);
        var binders = parameterTypes.Select(type =>
            (ExpressionNode)new CallExpressionNode(Ref("ParameterType"), genericTypeArgument: type)).ToArray();
        var arguments = parameterTypes.Select((type, index) =>
        {
            var slot = new IndexAccessExpressionNode(Ref("arguments"), new LiteralExpressionNode(index, LiteralKind.Number));
            return (ExpressionNode)new CastExpressionNode(type, new NullForgivingExpressionNode(slot));
        }).ToArray();
        var handler = new LambdaExpressionNode(new("arguments"), new CallExpressionNode(Ref("handler"), arguments));
        var subscribe = new CallExpressionNode(ConnectionMember("On"),
            [Literal(notification.Name), new CollectionExpressionNode(binders), _diagnostics ? Ref("callback") : handler]);
        if (_diagnostics)
            subscribe = new CallExpressionNode(DiagnosticMember("Subscribe"),
                [Literal(notification.Name), new LambdaExpressionNode(new("callback"), subscribe), handler]);
        return new MethodDeclarationNode(new(subscriptionName), Type("global::System.IDisposable"),
            [new(new("handler"), handlerType, documentation: Doc("The callback invoked with the notification arguments."))],
            Return(subscribe), documentation: Doc($"Subscribes to the {notification.Name} notification."))
        {
            RemarksDocumentation = _diagnostics
                ? "Each registration has its own lifetime. Event diagnostics begin after SignalR binds the notification. Disposing this client removes every remaining registration it owns."
                : null,
            ReturnsDocumentation = "A subscription handle which removes this handler when disposed.",
        };
    }

    /// <summary>Infers the non-generic or typed completion type of a hub method.</summary>
    /// <param name="result">The declared payload, if present.</param>
    /// <returns>The mapped task type.</returns>
    private TypeNode TaskType(IrType? result) => result is null
        ? Type(TaskName)
        : new GenericTypeNode(new(TaskName), [MapType(result)]);

    /// <summary>Maps the positional arguments shared by the server and client signatures.</summary>
    /// <param name="call">The method or event owning the arguments.</param>
    /// <returns>The ordered parameter declarations.</returns>
    private ParameterDeclarationNode[] Parameters(IrSignalRCall call) => call.Parameters.Select(parameter =>
        new ParameterDeclarationNode(new("@" + parameter.Name), MapType(parameter.Type),
            documentation: Doc($"The {parameter.Name} argument."))).ToArray();

    /// <summary>Preserves the distinction between schema references and identically named CLR primitives.</summary>
    /// <param name="type">The declared method result or positional argument.</param>
    /// <returns>The same type for signatures, invocation results, event binders and handler casts.</returns>
    private TypeNode MapType(IrType type) => ResolveFrameworkTypes(_types.MapType(type));

    /// <summary>Qualifies shadowed framework types recursively, preserving nullable and collection boundaries.</summary>
    /// <param name="type">A type produced by the C# contract mapper.</param>
    /// <returns>A type that cannot bind a CLR primitive to a schema in the SDK namespace.</returns>
    private TypeNode ResolveFrameworkTypes(TypeNode type) => type switch
    {
        SimpleTypeNode { IsPrimitive: true, Name.Name: "Guid" or "DateOnly" or "TimeOnly" or "DateTime" or "DateTimeOffset" } primitive
            when declaredTypes?.Contains(primitive.Name.Name) == true =>
                new SimpleTypeNode(new("global::System." + primitive.Name.Name), isPrimitive: true),
        NullableTypeNode nullable => new NullableTypeNode(ResolveFrameworkTypes(nullable.InnerType)),
        ArrayTypeNode array => new ArrayTypeNode(ResolveFrameworkTypes(array.ElementType)),
        DictionaryTypeNode dictionary => new DictionaryTypeNode(
            ResolveFrameworkTypes(dictionary.KeyType), ResolveFrameworkTypes(dictionary.ValueType)),
        GenericTypeNode generic => new GenericTypeNode(generic.Name, generic.TypeArguments.Select(ResolveFrameworkTypes).ToArray()),
        _ => type,
    };

    /// <summary>Declares the endpoint path as a public constant.</summary>
    /// <param name="path">The owner-declared route.</param>
    /// <returns>The generated path constant.</returns>
    private static FieldDeclarationNode BuildPath(string path) =>
        new(new("HubPath"), Type("string"), AccessModifier.Public, isStatic: true,
            defaultValue: Literal(path), documentation: Doc("The path declared for this hub."));

    /// <summary>References the stored connection without ambiguity with user arguments.</summary>
    /// <param name="member">An optional method on the connection.</param>
    /// <returns>The connection or one of its members.</returns>
    private static MemberAccessExpressionNode ConnectionMember(string? member = null)
    {
        var connection = new MemberAccessExpressionNode(Ref("this"), new("_connection"));
        return member is null ? connection : new MemberAccessExpressionNode(connection, new(member));
    }

    /// <summary>References the per-client observation context without ambiguity with wire arguments.</summary>
    /// <param name="member">An optional operation on the observation context.</param>
    /// <returns>The field or its selected member.</returns>
    private static MemberAccessExpressionNode DiagnosticMember(string? member = null)
    {
        var diagnostics = new MemberAccessExpressionNode(Ref("this"), new("_diagnostics"));
        return member is null ? diagnostics : new MemberAccessExpressionNode(diagnostics, new(member));
    }

    /// <summary>Builds a body containing the returned expression.</summary>
    /// <param name="value">The value returned by the adapter.</param>
    /// <returns>A method body with a return statement.</returns>
    private static BlockNode Return(ExpressionNode value) => new([new ReturnStatementNode(value)]);

    /// <summary>References a symbol in scope.</summary>
    /// <param name="name">The C# symbol name.</param>
    /// <returns>The reference expression.</returns>
    private static IdentifierExpressionNode Ref(string name) => new(new IdentifierNode(name));

    /// <summary>Declares a simple type name.</summary>
    /// <param name="name">The qualified name or keyword of the type.</param>
    /// <returns>The type reference.</returns>
    private static SimpleTypeNode Type(string name) => new(new(name));

    /// <summary>Preserves the contract text for C# literal escaping.</summary>
    /// <param name="value">The route or wire name.</param>
    /// <returns>A string literal expression.</returns>
    private static LiteralExpressionNode Literal(string value) => new(value, LiteralKind.String);

    /// <summary>Captures documentation for the C# printer.</summary>
    /// <param name="text">The summary or parameter description.</param>
    /// <returns>The documentation node.</returns>
    private static CommentNode Doc(string text) => new(text, CommentKind.Xml);
}
