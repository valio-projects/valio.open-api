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
using ValIO.Core.Services;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Tests;

/// <summary>Examines the callback and invocation trees before the TypeScript renderer runs.</summary>
[TestFixture]
public sealed class SignalRAstTests
{
    /// <summary>Verifies that cloning preserves argument order and the handler reference used for removal.</summary>
    [Test]
    public void BuildsAndClonesTypedInvocationsAndIndividualUnsubscribe()
    {
        var uuid = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Uuid };
        var count = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer };
        var hub = new IrSignalRHub("Support", "/hubs/support",
            [new("SubscribeTicket", [new("ticketId", uuid), new("attempt", count)], count)],
            [new("SupportChanged", [new("attempt", new IrNullableType { InnerType = count })], null)]);
        var context = Context();
        var builder = new TypeScriptSignalRAstBuilder(new NamingConverter());
        var file = (SourceFileNode)builder.Build(context, hub).Clone();
        var methodsOnly = builder.Build(context, new IrSignalRHub("Commands", "/hubs/commands", hub.Methods, []));
        methodsOnly.Declarations.OfType<FunctionDeclarationNode>().Single().Parameters[1].Name.Name.Should().Be("_subscribe");

        var factory = file.Declarations.OfType<FunctionDeclarationNode>().Single();
        var connection = factory.Parameters[0].Type.Should().BeOfType<GenericTypeNode>().Which;
        connection.TypeArguments[0].Should().BeOfType<ImportTypeNode>();
        factory.Parameters[1].Name.Name.Should().Be("subscribe");
        factory.Parameters[1].IsRequired.Should().BeFalse();
        var returned = factory.Body!.Statements.Single().Should().BeOfType<ReturnStatementNode>().Which;
        var adapter = returned.Value.Should().BeOfType<ObjectLiteralExpressionNode>().Which;

        var methods = adapter.Properties[0].Value.Should().BeOfType<ObjectLiteralExpressionNode>().Which;
        var invokeFunction = methods.Properties.Single().Value.Should().BeOfType<ArrowFunctionExpressionNode>().Which;
        var invoke = invokeFunction.BodyExpression.Should().BeOfType<CallExpressionNode>().Which;
        invoke.GenericTypeArgument.Should().BeOfType<SimpleTypeNode>().Which.Name.Name.Should().Be("number");
        invoke.Arguments[0].Should().BeOfType<LiteralExpressionNode>().Which.Value.Should().Be("SubscribeTicket");
        invoke.Arguments.Skip(1).OfType<IdentifierExpressionNode>().Select(argument => argument.Identifier.Name)
            .Should().Equal("_ticketId", "_attempt");

        var events = adapter.Properties[1].Value.Should().BeOfType<ObjectLiteralExpressionNode>().Which;
        var subscribe = events.Properties.Single().Value.Should().BeOfType<ArrowFunctionExpressionNode>().Which;
        subscribe.Parameters.Single().Type.Should().BeOfType<FunctionTypeNode>();
        var steps = subscribe.BodyBlock!.Statements;
        var registration = steps[0].Should().BeOfType<VariableDeclarationStatementNode>().Which;
        var bind = registration.Initializer.Should().BeOfType<CallExpressionNode>().Which;
        bind.Target.Should().BeOfType<MemberAccessExpressionNode>().Which.Member.Name.Should().Be("bind");
        bind.Arguments.Single().Should().BeOfType<IdentifierExpressionNode>().Which.Identifier.Name.Should().Be("connection");
        var custom = steps[1].Should().BeOfType<IfStatementNode>().Which;
        custom.Condition.Should().BeOfType<IdentifierExpressionNode>().Which.Identifier.Name.Should().Be("subscribe");
        var on = (CallExpressionNode)((ExpressionStatementNode)steps[2]).Expression;
        var unsubscribe = (ArrowFunctionExpressionNode)((ReturnStatementNode)steps[3]).Value!;
        var off = (CallExpressionNode)unsubscribe.BodyExpression!;
        ((MemberAccessExpressionNode)on.Target).Member.Name.Should().Be("on");
        ((MemberAccessExpressionNode)off.Target).Member.Name.Should().Be("off");
        ((IdentifierExpressionNode)on.Arguments[1]).Identifier.Name.Should().Be(registration.Name.Name);
        ((IdentifierExpressionNode)off.Arguments[1]).Identifier.Name.Should().Be(registration.Name.Name);
    }

    /// <summary>Cloning the optional runtime factories must preserve type imports, the instance binding and one-way calls.</summary>
    /// <param name="telemetry">Whether the generated factory also installs the OpenTelemetry bridge.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void ClonedObservedClientsRetainOneRuntimeBindingAndOnlyExposeOneWaySends(bool telemetry)
    {
        // Arrange
        var count = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer };
        var hub = new IrSignalRHub("Support", "/hubs/support",
            [new("SubscribeTicket", [], count), new("Heartbeat", [], null)],
            [new("SupportChanged", [new("attempt", count)], null)]);
        var context = Context(new TypeScriptGenerationOptions
        {
            SignalRDiagnostics = true,
            SignalROpenTelemetry = telemetry,
        });
        var builder = new TypeScriptSignalRAstBuilder(new NamingConverter());

        // Act
        var file = (SourceFileNode)builder.Build(context, hub).Clone();

        // Assert
        var imports = file.Imports.Select(import => import.From).ToArray();
        imports.Should().ContainSingle(path => path == "../runtime/signalr-diagnostics");
        imports.Count(path => path == "../runtime/signalr-telemetry").Should().Be(telemetry ? 1 : 0);
        var functions = file.Declarations.OfType<FunctionDeclarationNode>().ToArray();
        functions.Select(function => function.Name.Name).Should().Equal("createSupportSignalRDiagnostics", "createSupportSignalRClient");
        var factory = functions[0];
        factory.Parameters.Single().Type.Should().BeOfType<UnionTypeNode>();
        var expression = (ReturnStatementNode)factory.Body!.Statements.Single();
        var configure = expression.Value.Should().BeOfType<CallExpressionNode>().Which;
        configure.Arguments.Should().HaveCount(telemetry ? 3 : 2);
        configure.Arguments[0].Should().BeOfType<LiteralExpressionNode>().Which.Value.Should().Be("Support");
        var client = functions[1];
        client.Parameters[0].Type.Should().BeOfType<ImportTypeNode>();
        client.Parameters[2].IsRequired.Should().BeFalse();
        var statements = client.Body!.Statements;
        statements.Should().HaveCount(2);
        var binding = (VariableDeclarationStatementNode)statements[0];
        var bind = binding.Initializer.Should().BeOfType<CallExpressionNode>().Which;
        bind.Target.Should().BeOfType<MemberAccessExpressionNode>().Which.Member.Name.Should().Be("bind");
        var returned = (ReturnStatementNode)statements[1];
        var members = returned.Value.Should().BeOfType<ObjectLiteralExpressionNode>().Which;
        var sends = members.Properties[3].Value.Should().BeOfType<ObjectLiteralExpressionNode>().Which;
        var send = sends.Properties.Single().Value.Should().BeOfType<ArrowFunctionExpressionNode>().Which;
        var call = send.BodyExpression.Should().BeOfType<CallExpressionNode>().Which;
        call.Arguments.Single().Should().BeOfType<LiteralExpressionNode>().Which.Value.Should().Be("Heartbeat");
        var subscriptions = members.Properties[1].Value.Should().BeOfType<ObjectLiteralExpressionNode>().Which;
        var subscribe = subscriptions.Properties.Single().Value.Should().BeOfType<ArrowFunctionExpressionNode>().Which;
        var listen = subscribe.BodyExpression.Should().BeOfType<CallExpressionNode>().Which;
        listen.Arguments[1].Should().BeOfType<LiteralExpressionNode>().Which.Value.Should().Be(1);
    }

    /// <summary>Creates a minimal document for contracts containing only scalar arguments.</summary>
    /// <param name="options">The optional generation profile used by the builder.</param>
    /// <returns>A fresh context without shared imports or declarations.</returns>
    private static GenerationContext Context(TypeScriptGenerationOptions? options = null) =>
        new()
        {
            PluginOptions = options,
            Configuration = new GenerationConfiguration { LanguageId = "typescript" },
            IrDocument = new IrDocument
            {
                Metadata = new IrDocumentMetadata(), Clients = [], Models = [], Enums = [],
                TypeDependencies = new IrTypeDependencyGraph
                {
                    Dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal),
                    TopologicalOrder = [],
                },
            },
        };
}
