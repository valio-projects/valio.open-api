using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Nodes;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Services;
using ValIO.Generators.CSharp.Steps;

namespace ValIO.Generators.CSharp.Tests;

/// <summary>Examines the C# server and client contracts before source is printed.</summary>
[TestFixture]
public sealed class SignalRAstTests
{
    /// <summary>Exposes both independent opt-ins and makes telemetry imply observations regardless of option order.</summary>
    [Test]
    public void SignalROptionsAreIndependentOfHttpDiagnostics()
    {
        var descriptor = new CSharpOptionsDescriptor();
        foreach (var name in new[] { "signalRDiagnostics", "signalROpenTelemetry" })
        {
            descriptor.GetOptionDescriptions().Should().ContainSingle(option => option.Name == name &&
                option.Kind == OptionKind.Bool && option.DefaultValue == "false" && option.Group == "SignalR");
            descriptor.ParseOptions(new() { [name] = JsonSerializer.SerializeToElement("true") }, out var errors).Should().BeNull();
            errors.Should().NotBeEmpty();
        }

        var enabled = descriptor.ParseOptions(new()
        {
            ["signalROpenTelemetry"] = JsonSerializer.SerializeToElement(true),
            ["signalRDiagnostics"] = JsonSerializer.SerializeToElement(false),
        }, out var enabledErrors).Should().BeOfType<CSharpGenerationOptions>().Which;
        enabledErrors.Should().BeEmpty();
        enabled.SignalRDiagnostics.Should().BeTrue();
        enabled.SignalROpenTelemetry.Should().BeTrue();
        enabled.TransportDiagnostics.Should().BeFalse();
    }

    /// <summary>Ensures diagnostic nodes retain the native invocation, cancellation token and positional event binder.</summary>
    [Test]
    public void DiagnosticClientWrapsNativeCallsInTheClonedAst()
    {
        var boolean = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean };
        var hub = new IrSignalRHub("Family", "/api/v2/realtime/family",
            [new("WatchBoards", [new("market", boolean), new("valioToken", boolean)], null)],
            [new("FamilyChanged", [new("change", boolean)], null)]);
        var builder = new CSharpSignalRAstBuilder(new CSharpGenerationOptions { SignalRDiagnostics = true });
        var file = (CompilationUnitNode)builder.BuildClient(hub, "Sdk", "FamilySignalRClient").Clone();
        var client = file.Namespaces.Single().Declarations.OfType<ClassDeclarationNode>().Single();
        client.BaseTypes.Single().Should().BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be("global::System.IDisposable");
        var methods = client.Members.OfType<MethodDeclarationNode>().ToDictionary(method => method.Name.Name);
        methods.Keys.Should().Contain(new[] { "StartAsync", "StopAsync", "Dispose", "WatchBoards", "OnFamilyChanged" });
        var invocation = methods["WatchBoards"].Body!.Statements.Single().Should().BeOfType<ReturnStatementNode>()
            .Which.Value.Should().BeOfType<CallExpressionNode>().Which;
        invocation.Target.Should().BeOfType<MemberAccessExpressionNode>().Which.Member.Name.Should().Be("InvokeAsync");
        var native = invocation.Arguments[1].Should().BeOfType<LambdaExpressionNode>().Which;
        native.Parameter.Name.Should().Be("valioToken_");
        native.Body.Should().BeOfType<CallExpressionNode>().Which.Target.Should().BeOfType<MemberAccessExpressionNode>()
            .Which.Member.Name.Should().Be("InvokeCoreAsync");
        var subscription = methods["OnFamilyChanged"].Body!.Statements.Single().Should().BeOfType<ReturnStatementNode>()
            .Which.Value.Should().BeOfType<CallExpressionNode>().Which;
        subscription.Target.Should().BeOfType<MemberAccessExpressionNode>().Which.Member.Name.Should().Be("Subscribe");
        subscription.Arguments[1].Should().BeOfType<LambdaExpressionNode>().Which.Body.Should().BeOfType<CallExpressionNode>()
            .Which.Target.Should().BeOfType<MemberAccessExpressionNode>().Which.Member.Name.Should().Be("On");
        subscription.Arguments[2].Should().BeOfType<LambdaExpressionNode>();
    }

    /// <summary>Emits shared metadata and keeps server-only projects free of the client package.</summary>
    /// <param name="clients">Whether the request includes generated clients.</param>
    /// <param name="diagnostics">The explicit diagnostic flag.</param>
    /// <param name="telemetry">The explicit ActivitySource and Meter flag.</param>
    /// <returns>The generation and artifact assertions for two hubs.</returns>
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, true)]
    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    public async Task SignalRRuntimeIsSharedAndDoesNotAlterHubDeclarations(bool clients, bool diagnostics, bool telemetry)
    {
        var family = new IrSignalRHub("Family", "/api/v2/realtime/family", [new("WatchBoards", [], null)], []);
        var office = new IrSignalRHub("Office", "/api/v2/realtime/office", [], [new("OfficeChanged", [], null)]);
        var context = new GenerationContext
        {
            IrDocument = new IrDocument(CSharpDocumentFixture.Context([], []).Document) { SignalRHubs = [family, office] },
            Configuration = new GenerationConfiguration { Namespace = "Sdk", GenerateClients = clients },
            PluginOptions = new CSharpGenerationOptions
            {
                TransportDiagnostics = true, GenerateSignalRHubs = true,
                SignalRDiagnostics = diagnostics, SignalROpenTelemetry = telemetry,
            },
        };
        var renderer = new CSharpAstRenderer();
        await new CSharpSignalRStep(new CSharpNamingConverter(), renderer).ExecuteAsync(context);
        var files = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        var observed = diagnostics || telemetry;
        files.ContainsKey("SignalR/ValioSignalRDiagnostics.cs").Should().Be(observed);
        files.ContainsKey("SignalR/ValioSignalRClientDiagnostics.cs").Should().Be(clients && observed);
        files.ContainsKey("SignalR/ValioSignalROpenTelemetry.cs").Should().Be(clients && telemetry);
        files.ContainsKey("SignalR/ValioSignalRHubFilter.cs").Should().Be(observed);
        files.ContainsKey("SignalR/ValioSignalRServerOpenTelemetry.cs").Should().Be(telemetry);
        files.ContainsKey("SignalR/FamilySignalRHubFilter.cs").Should().Be(observed);
        files.ContainsKey("SignalR/OfficeSignalRHubFilter.cs").Should().Be(observed);
        if (observed)
        {
            files["SignalR/FamilySignalRHubFilter.cs"].Should().Contain("ValioSignalRHubFilter<FamilyHubBase>")
                .And.Contain("base(\"Family\", [\"WatchBoards\"], onValioDiagnostic)");
            files["SignalR/OfficeSignalRHubFilter.cs"].Should().Contain("base(\"Office\", [], onValioDiagnostic)")
                .And.NotContain("OfficeChanged");
        }
        files["SignalR/FamilyHubBase.cs"].Should().Be(renderer.Render(new CSharpSignalRAstBuilder()
            .BuildHub(family, "Sdk", "FamilyHubBase")));
        if (!clients)
        {
            files.Values.Should().NotContain(source => source.Contains("Microsoft.AspNetCore.SignalR.Client", StringComparison.Ordinal)
                || source.Contains("HubConnection", StringComparison.Ordinal));
            files.ContainsKey("SignalR/OfficeSignalRClient.cs").Should().BeFalse();
            return;
        }
        var adapter = files["SignalR/OfficeSignalRClient.cs"];
        if (observed)
        {
            adapter.Should().Contain("onValioDiagnostic").And.Contain("this._diagnostics.Subscribe(");
            files["SignalR/ValioSignalRDiagnostics.cs"].Should()
                .Contain("public sealed class ValioSignalRDiagnostic")
                .And.Contain("public enum ValioSignalRStage")
                .And.Contain("public enum ValioSignalRCode")
                .And.Contain("public enum ValioSignalROutcome")
                .And.NotContain("record ValioSignalRDiagnostic");
        }
        else
            adapter.Should().Be(renderer.Render(new CSharpSignalRAstBuilder().BuildClient(office, "Sdk", "OfficeSignalRClient")));
    }

    /// <summary>Clones the typed server initializer without introducing parameter values or subscription names.</summary>
    [Test]
    public void HubFilterUsesOnlyDeclaredMethodNames()
    {
        var hub = new IrSignalRHub("Support", "/hubs/support",
            [new("Publish", [new("secret", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String })], null),
                new("Dismiss", [], null)], [new("noticeChanged", [], null)]);
        var builder = new CSharpSignalRAstBuilder(new CSharpGenerationOptions { SignalRDiagnostics = true });
        var file = (CompilationUnitNode)builder.BuildHubFilter(hub, "Sdk", "SupportSignalRHubFilter").Clone();
        var type = file.Namespaces.Single().Declarations.OfType<ClassDeclarationNode>().Single();
        var arguments = type.Members.OfType<ConstructorDeclarationNode>().Single().BaseConstructorArguments;
        arguments[0].Should().BeOfType<LiteralExpressionNode>().Which.Value.Should().Be("Support");
        arguments[1].Should().BeOfType<CollectionExpressionNode>().Which.Children.OfType<LiteralExpressionNode>()
            .Select(item => item.Value).Should().Equal("Publish", "Dismiss");
        arguments[2].Should().BeOfType<IdentifierExpressionNode>().Which.Identifier.Name.Should().Be("onValioDiagnostic");
        new CSharpAstRenderer().Render(file).Should().NotContain("secret").And.NotContain("noticeChanged");
    }

    /// <summary>Reserves server helper names only in profiles that emit a server filter.</summary>
    /// <param name="typeName">The conflicting declaration.</param>
    /// <returns>The generation and collision assertions.</returns>
    [TestCase("SupportSignalRHubFilter")]
    [TestCase("ValioSignalRServerDiagnostics")]
    [TestCase("ValioSignalRHubFilter")]
    public async Task ServerDiagnosticTypeCollisionsAreReported(string typeName)
    {
        var hub = new IrSignalRHub("Support", "/hubs/support", [new("Ping", [], null)], []);
        var options = new CSharpGenerationOptions { GenerateSignalRHubs = true, SignalRDiagnostics = true };
        var context = CreateContext(hub, options, models: [new IrModel { Name = typeName, Properties = [] }]);
        var step = new CSharpSignalRStep(new CSharpNamingConverter(), new CSharpAstRenderer());
        Func<Task> generate = () => step.ExecuteAsync(context);
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{typeName}*conflicts*");
        context.GeneratedFiles.Should().BeEmpty();
        options.GenerateSignalRHubs = false;
        await step.ExecuteAsync(context);
        context.GeneratedFiles.Should().NotContain(item => item.RelativePath.Contains("HubFilter", StringComparison.Ordinal));
    }

    /// <summary>Rejects a runtime type collision before emitting a conflicting declaration.</summary>
    /// <param name="typeName">The model name that would shadow the generated diagnostics runtime.</param>
    /// <returns>The failure assertion for the client and runtime generation step.</returns>
    [TestCase("ValioSignalRDiagnostic")]
    [TestCase("ValioSignalRStage")]
    [TestCase("ValioSignalRCode")]
    [TestCase("ValioSignalROutcome")]
    public async Task DiagnosticTypeCollisionsAreReported(string typeName)
    {
        var hub = new IrSignalRHub("Support", "/hubs/support", [new("Ping", [], null)], []);
        var context = CreateContext(hub, new CSharpGenerationOptions { SignalROpenTelemetry = true },
            models: [new IrModel { Name = typeName, Properties = [] }]);
        Func<Task> generate = () => new CSharpSignalRStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{typeName}*conflicts*");
        context.GeneratedFiles.Should().BeEmpty();
    }

    /// <summary>Reserves connection operations only for clients with lifecycle observation.</summary>
    /// <param name="method">The declared method that would hide the generated lifecycle operation.</param>
    [TestCase("StartAsync")]
    [TestCase("StopAsync")]
    public void LifecycleNamesAreReservedOnlyForObservedClients(string method)
    {
        var hub = new IrSignalRHub("Support", "/hubs/support", [new(method, [], null)], []);
        var builder = new CSharpSignalRAstBuilder(new CSharpGenerationOptions { SignalRDiagnostics = true });
        Action render = () => builder.BuildClient(hub, "Sdk", "SupportSignalRClient");
        render.Should().Throw<InvalidOperationException>().WithMessage($"*Support.{method}*conflicts*");
        new CSharpSignalRAstBuilder().BuildClient(hub, "Sdk", "SupportSignalRClient").Should().NotBeNull();
    }

    /// <summary>Clones a hub and its client and verifies their members and ordered invocation arguments.</summary>
    [Test]
    public void BuildsAndClonesOrderedInvocationAndHubDeclarations()
    {
        var hub = new IrSignalRHub("Support", "/hubs/support",
            [new("SubscribeTicket",
                [new("ticketId", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Uuid }),
                    new("cancellationToken", new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer })],
                new IrModelReference { ModelName = "RealtimeResult" })],
            [new("WalletChanged", [], null)]);
        var builder = new CSharpSignalRAstBuilder();

        var server = (CompilationUnitNode)builder.BuildHub(hub, "Sdk", "SupportHubBase").Clone();
        var declaration = server.Namespaces.Single().Declarations.OfType<ClassDeclarationNode>().Single();
        declaration.IsAbstract.Should().BeTrue();
        declaration.BaseTypes.Single().Should().BeOfType<GenericTypeNode>()
            .Which.TypeArguments.Single().Should().BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be("ISupportClientEvents");

        var client = (CompilationUnitNode)builder.BuildClient(hub, "Sdk", "SupportSignalRClient").Clone();
        var method = client.Namespaces.Single().Declarations.OfType<ClassDeclarationNode>().Single().Members
            .OfType<MethodDeclarationNode>().Single(member => member.Name.Name == "SubscribeTicket");
        var statement = method.Body!.Statements.Single().Should().BeOfType<ReturnStatementNode>().Which;
        var call = statement.Value.Should().BeOfType<CallExpressionNode>().Which;
        call.Target.Should().BeOfType<MemberAccessExpressionNode>().Which.Member.Name.Should().Be("InvokeCoreAsync");
        call.GenericTypeArgument.Should().BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be("RealtimeResult");
        call.Arguments[0].Should().BeOfType<LiteralExpressionNode>().Which.Value.Should().Be("SubscribeTicket");
        var arguments = call.Arguments[1].Should().BeOfType<CollectionExpressionNode>().Which;
        arguments.Children.OfType<IdentifierExpressionNode>().Select(arg => arg.Identifier.Name)
            .Should().Equal(method.Parameters.Take(2).Select(parameter => parameter.Name.Name));
        call.Arguments[2].Should().BeOfType<IdentifierExpressionNode>().Which.Identifier.Name.Should().Be("cancellationToken_");
        client.EnableNullable.Should().BeTrue();
    }

    /// <summary>Uses the shared DTO profile for server signatures, invocation results and event binders.</summary>
    /// <returns>The generation and rendering assertions.</returns>
    [Test]
    public async Task MapsCSharpProfileTypesAcrossTheHub()
    {
        var dateTime = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.DateTime };
        var request = new IrModelReference { ModelName = "Request" };
        var result = new IrModelReference { ModelName = "Result" };
        var hub = new IrSignalRHub("Support", "/hubs/support",
            [new("Apply", [new("sentAt", dateTime), new("request", request)], result)],
            [new("changed", [new("message", request), new("forwardedAt", new IrNullableType { InnerType = dateTime })], null),
                new("accepted", [new("receipt", result)], null)]);
        IrModel[] models = [new() { Name = "Request", Properties = [] }, new() { Name = "Result", Properties = [] }];
        var options = new CSharpGenerationOptions
        {
            GenerateSignalRHubs = true,
            UseDateTimeOffset = true,
            ExternalTypes = new Dictionary<string, string>
            {
                ["Request"] = "global::Existing.Request",
                ["Result"] = "global::Existing.Result",
            }
        };
        var context = CreateContext(hub, options, models);

        await new CSharpSignalRStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);

        var server = context.GeneratedFiles.Single(file => file.RelativePath == "SignalR/SupportHubBase.cs").Content;
        server.Should().Contain("Task<global::Existing.Result> Apply(DateTimeOffset @sentAt, global::Existing.Request @request)")
            .And.Contain("Task changed(global::Existing.Request @message, DateTimeOffset? @forwardedAt)")
            .And.Contain("Task accepted(global::Existing.Result @receipt)");
        var client = context.GeneratedFiles.Single(file => file.RelativePath == "SignalR/SupportSignalRClient.cs").Content;
        client.Should().Contain("Apply(DateTimeOffset @sentAt, global::Existing.Request @request,")
            .And.Contain("InvokeCoreAsync<global::Existing.Result>(\"Apply\", [@sentAt, @request], cancellationToken)")
            .And.Contain("On(\"changed\", [ParameterType<global::Existing.Request>(), ParameterType<DateTimeOffset?>()]")
            .And.Contain("On(\"accepted\", [ParameterType<global::Existing.Result>()]");
    }

    /// <summary>Rejects client member collisions using the actual output name while preserving event casing on the wire.</summary>
    /// <param name="hubName">The namespace-level stem of the client declaration.</param>
    /// <param name="methodName">A declared RPC, if any.</param>
    /// <param name="eventName">The event whose adapter name collides.</param>
    /// <param name="generatedName">The C# name occupying the client member scope.</param>
    [TestCase("Support", "OnChanged", "changed", "OnChanged")]
    [TestCase("OnSupport", null, "supportSignalRClient", "OnSupportSignalRClient")]
    public void ClientRejectsSubscriptionNameCollisions(string hubName, string? methodName, string eventName, string generatedName)
    {
        var hub = new IrSignalRHub(hubName, "/hubs/support",
            methodName is null ? [] : [new(methodName, [], null)], [new(eventName, [], null)]);
        var builder = new CSharpSignalRAstBuilder();

        Action render = () => builder.BuildClient(hub, "Sdk", hubName + "SignalRClient");

        render.Should().Throw<InvalidOperationException>()
            .WithMessage($"*'{hubName}.{eventName}'*'{generatedName}'*conflicts*");
    }

    /// <summary>Rejects a proxy event with the interface name or an RPC hiding a hub property.</summary>
    /// <param name="methodName">The RPC occupying the server's inherited member scope, if any.</param>
    /// <param name="eventName">The event occupying the proxy's member scope, if any.</param>
    /// <param name="memberName">The declared member in the diagnostic.</param>
    [TestCase(null, "ISupportClientEvents", "ISupportClientEvents")]
    [TestCase("Clients", null, "Clients")]
    public void HubRejectsNamesThatCollideWithinItsDeclarations(string? methodName, string? eventName, string memberName)
    {
        var hub = new IrSignalRHub("Support", "/hubs/support",
            methodName is null ? [] : [new(methodName, [], null)],
            eventName is null ? [] : [new(eventName, [], null)]);
        var builder = new CSharpSignalRAstBuilder();

        Action render = () => builder.BuildHub(hub, "Sdk", "SupportHubBase");

        render.Should().Throw<InvalidOperationException>().WithMessage($"*'Support.{memberName}'*conflicts*");
    }

    /// <summary>Allows a name used by the private event binder when the generated client has no binder.</summary>
    [Test]
    public void ParameterTypeIsReservedOnlyWhenTheClientEmitsThatHelper()
    {
        var hub = new IrSignalRHub("Support", "/hubs/support",
            [new("ParameterType", [], null), new("ISupportClientEvents", [], null)], [new("heartbeat", [], null)]);
        var builder = new CSharpSignalRAstBuilder();
        var renderer = new CSharpAstRenderer();

        var server = renderer.Render(builder.BuildHub(hub, "Sdk", "SupportHubBase"));
        var client = renderer.Render(builder.BuildClient(hub, "Sdk", "SupportSignalRClient"));

        server.Should().Contain("Task ParameterType()").And.Contain("Task ISupportClientEvents()");
        client.Should().Contain("Task ParameterType(").And.Contain("On(\"heartbeat\", []");
    }

    /// <summary>Reports a generated HTTP and SignalR type collision before emitting a duplicate class.</summary>
    /// <returns>The generation failure assertion.</returns>
    [Test]
    public async Task RejectsCollisionWithAnHttpClientDeclaration()
    {
        var hub = new IrSignalRHub("Support", "/hubs/support", [new("Ping", [], null)], []);
        var http = new IrClient { Name = "SupportSignalRClient", Operations = [] };
        var context = CreateContext(hub, new CSharpGenerationOptions(), clients: [http]);

        Func<Task> generate = () => new CSharpSignalRStep(new CSharpNamingConverter(), new CSharpAstRenderer()).ExecuteAsync(context);

        await generate.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*hub 'Support'*type 'SupportSignalRClient'*conflicts*");
        context.GeneratedFiles.Should().BeEmpty();
    }

    /// <summary>Provides document indexes and options for the normal SignalR artifact step.</summary>
    /// <param name="hub">The hub declaration to emit.</param>
    /// <param name="options">The C# generation profile under test.</param>
    /// <param name="models">The referenced DTOs.</param>
    /// <param name="clients">The HTTP declarations sharing the output namespace.</param>
    /// <returns>The in-memory input and output of the generation step.</returns>
    private static GenerationContext CreateContext(IrSignalRHub hub, CSharpGenerationOptions options,
        IReadOnlyList<IrModel>? models = null, IReadOnlyList<IrClient>? clients = null) =>
        new()
        {
            IrDocument = new IrDocument(CSharpDocumentFixture.Context(models ?? [], []).Document)
            {
                SignalRHubs = [hub],
                Clients = clients ?? [],
            },
            Configuration = new GenerationConfiguration { Namespace = "Sdk", GenerateClients = true },
            PluginOptions = options,
        };
}
