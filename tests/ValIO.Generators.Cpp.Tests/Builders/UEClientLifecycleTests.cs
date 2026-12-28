using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Checks native submission, immediate failures and the generated side of the Blueprint lifetime contract.</summary>
[TestFixture]
public sealed class UEClientLifecycleTests
{
    /// <summary>Verifies that all client entry points consume a checked builder and leave failure completion to the runtime.</summary>
    /// <param name="required">Whether JSON serialization is unconditional after successful validation.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void NativeAndBlueprintCallsUseOneCheckedBuilderAndOneClientContinuation(bool required)
    {
        var (header, source) = Endpoint(required);
        var renderer = new CppAstRenderer();
        var send = Method(source, "SendWithRequestId");
        var blueprint = Method(source, "BuildRequestBuilder");
        foreach (var caller in new[] { send, blueprint })
        {
            var builder = caller.Body.Statements.OfType<VariableDeclarationStatementNode>()
                .Single(variable => variable.Name.Name == "RequestBuilder");
            caller.Body.Statements[0].Should().BeSameAs(builder);
            renderer.Render(builder).Should().Be("FValIORequestBuilder RequestBuilder = Build(Params);");
            renderer.Render(caller).Should().Contain("Build(Params)", Exactly.Once()).And.NotContain("Validate(");
        }

        renderer.Render(Method(source, "Send").Body.Statements.Single()).Should()
            .Be("return SendWithRequestId(Client, Params, FGuid(), nullptr);");
        InOrder(renderer.Render(blueprint), "RequestBuilder = Build(Params);", "UValIORequestBuilder::From(RequestBuilder)",
            "return BlueprintRequestBuilder;");
        var idGuard = send.Body.Statements.OfType<IfStatementNode>().Single();
        renderer.Render(idGuard.Condition).Should().Be("bIsRequestIdValid");
        renderer.Render(idGuard.ThenBlock.Statements.Single()).Should().Be("Request.Meta.RequestId = RequestId;");
        idGuard.ElseBlock.Should().BeNull();
        renderer.Render(send.Body.Statements.OfType<ReturnStatementNode>().Single()).Should().Be("return ResultFuture;");
        var dispatch = renderer.Render(send);
        InOrder(dispatch, "RequestBuilder = Build(Params);", "Request = RequestBuilder.Build();",
            "const bool bIsRequestIdValid = RequestId.IsValid();", "if (bIsRequestIdValid)", "Request.Meta.RequestId = RequestId;",
            "Request.StateObserver = MoveTemp(Observer);",
            "OutCancel ? Client->SendCancellable(MoveTemp(Request), *OutCancel) : Client->Send(Request)",
            "ResponseFuture.Next(&Parse)", "return ResultFuture;");
        dispatch.Should().Contain("MoveTemp(Observer)", Exactly.Once()).And.Contain("ResponseFuture.Next(", Exactly.Once())
            .And.NotContain("Observer(").And.NotContain("*OutCancel =").And.NotContain("Request.BodyBytes")
            .And.NotContain("Request.ContentType").And.NotContain("FGuid::NewGuid()");
        renderer.Render(header).Should().NotContain("BuildValidated");
        renderer.Render(source).Should().Contain("Validate(Params)", Exactly.Once()).And.NotContain("BuildValidated")
            .And.NotContain("LocalFailure(").And.NotContain("MakeFulfilledPromise").And.NotContain("request.body.serialization");
    }

    /// <summary>Ensures client validation and serialization diagnostics reach the result before HTTP status processing.</summary>
    [Test]
    public void ParserPreservesTheClientDiagnosticBeforeAnyHttpGuard()
    {
        var renderer = new CppAstRenderer();
        var parse = Method(Endpoint().Source, "Parse");
        InOrder(renderer.Render(parse), "Out.StatusCode = Response.StatusCode;", "Out.Response = Response;",
            "Out.ValidationError = Response.ValidationError;", "const bool bIsResponseSuccess = Response.IsSuccess();",
            "if (bIsResponseSuccess)", "if (Response.StatusCode == 204)", "return Out;");
        renderer.Render(parse.Body.Statements[^1]).Should().Be("return Out;");
        renderer.Render(parse).Should().Contain("Out.ValidationError = ", Exactly.Once());
    }

    /// <summary>Checks that an omitted optional value does not select JSON or invoke a serializer on the builder.</summary>
    [Test]
    public void OptionalPayloadSelectsItsContentTypeOnlyWhenSupplied()
    {
        var (_, source) = Endpoint(required: false);
        var renderer = new CppAstRenderer();
        var build = Method(source, "Build");
        var supplied = build.Body.Statements.OfType<IfStatementNode>().Single(branch =>
            renderer.Render(branch.Condition) == "Params.ValIOOptionalPresence_Body != EValIOFieldPresence::Missing");
        supplied.ElseBlock.Should().BeNull();
        var value = supplied.ThenBlock.Statements.Single().Should().BeOfType<IfStatementNode>().Which;
        renderer.Render(value.Condition).Should().Be("Params.ValIOOptionalPresence_Body != EValIOFieldPresence::Null");
        value.ElseBlock.Should().BeNull();
        InOrder(renderer.Render(value.ThenBlock), "RequestBuilder.SetJsonBodyFromProperty(",
            "RequestBuilder.SetContentType(TEXT(\"application/vnd.record+json\"));");
        renderer.Render(build).Should().Contain("SetJsonBodyFromProperty(", Exactly.Once()).And.Contain("SetContentType(", Exactly.Once());
    }

    /// <summary>Checks shared static trace labels and rejection before any path or payload formatting.</summary>
    [Test]
    public void RejectedAndAcceptedBuildersShareExactlyOneStaticTraceDeclaration()
    {
        var (header, source) = Endpoint(telemetry: true);
        var renderer = new CppAstRenderer();
        renderer.Render(header).Should().Contain("static void SetRequestMetadata(FValIORequestBuilder& RequestBuilder);");
        var metadata = renderer.Render(Method(source, "SetRequestMetadata"));
        metadata.Should().Contain("RequestBuilder.SetRequestName(TEXT(\"Save\"));")
            .And.Contain("RequestBuilder.SetTraceOperation(TEXT(\"StoreRecord\"), TEXT(\"/records/{id}\"));")
            .And.NotContain("Params.").And.NotContain("RequestBuilder.AddMetadata(");
        renderer.Render(source).Should().Contain("SetTraceOperation(", Exactly.Once());
        var build = Method(source, "Build");
        renderer.Render(build.Body.Statements[0]).Should().Be("const TCHAR* InputError = Validate(Params);");
        var rejected = build.Body.Statements[1].Should().BeOfType<IfStatementNode>().Which;
        renderer.Render(rejected.Condition).Should().Be("InputError");
        rejected.ElseBlock.Should().BeNull();
        rejected.ThenBlock.Statements.Select(statement => renderer.Render(statement)).Should().Equal(
            "FValIORequestBuilder Invalid = FValIORequestBuilder(EValIOHttpVerb::Post, FString());",
            "SetRequestMetadata(Invalid);", "Invalid.MarkInvalidRequest(InputError);", "return Invalid;");
        InOrder(renderer.Render(build), "return Invalid;", "BuildPathUrl(Params.Route)", "RequestBuilder.SetJsonBodyFromProperty(",
            "SetRequestMetadata(RequestBuilder);", "return RequestBuilder;");
        renderer.Render(Endpoint().Source).Should().NotContain("SetTraceOperation(");
    }

    /// <summary>Verifies that pre-activation cancellation and missing clients keep the proxy identity without owning a second continuation.</summary>
    [Test]
    public void BlueprintDelegatesLateDeliveryAndCancellationToTheRuntime()
    {
        var (header, source) = Endpoint();
        var renderer = new CppAstRenderer();
        var declaration = renderer.Render(header);
        InOrder(declaration, "return State.WorldContext.Get();", "return State.ClientName;",
            "virtual FValIORequestMeta GetLocalRequestMeta() const override", "Meta.RequestId = GetRequestId();",
            "Meta.RequestName = TEXT(\"Save\");", "return Meta;");
        declaration.Should().NotContain("checkf(");
        renderer.Render(Method(source, "Save")).Should()
            .Contain("return NewAsyncObject<URecordsSaveAsync>(WorldContextObject, ClientNameArg, Params);");
        var activate = renderer.Render(source.Children.OfType<CppAsyncActivateImplementationNode>().Single());
        InOrder(activate, "this->RunWithClientAndComplete<URecordsSaveAsync, FSaveResult>", "[this](FValIOClientRef Client)",
            "URecordsSaveLibrary::SendWithRequestId(Client, State.Params, this->GetRequestId(), &this->GetCancelHandle(), this->GetStateObserver())");
        activate.Should().NotContain(".Next(").And.NotContain("AsyncTask(").And.NotContain("Broadcast(");
        var complete = renderer.Render(source.Children.OfType<CppAsyncCompleteImplementationNode>().Single());
        InOrder(complete, "LastResult = Result;", "OnCompleted.Broadcast(Result);");
        renderer.Render(source).Should().Contain("OnCompleted.Broadcast(", Exactly.Once())
            .And.NotContain("SetReadyToDestroy(").And.NotContain("RegisterWithGameInstance(");
    }

    /// <summary>Locates one definition without matching calls or declarations from other methods.</summary>
    /// <param name="source">The generated endpoint implementation.</param>
    /// <param name="name">The exact native method name.</param>
    /// <returns>The method with its structured statements.</returns>
    /// <exception cref="InvalidOperationException">The method is absent or not unique.</exception>
    private static CppAsyncFactoryImplementationNode Method(CppSourceFileNode source, string name) =>
        source.Children.OfType<CppAsyncFactoryImplementationNode>().Single(method => method.MethodName.Name == name);

    /// <summary>Checks the order of instructions inside a single generated branch or method.</summary>
    /// <param name="source">The rendered scope to inspect.</param>
    /// <param name="parts">The required fragments in execution order.</param>
    internal static void InOrder(string source, params string[] parts)
    {
        var position = 0;
        foreach (var part in parts)
        {
            var found = source.IndexOf(part, position, StringComparison.Ordinal);
            found.Should().BeGreaterThanOrEqualTo(position, "the next fragment should be {0}", part);
            position = found + part.Length;
        }
    }

    /// <summary>Builds an operation with distinct trace and native names, a constrained path and a JSON payload.</summary>
    /// <param name="required">Whether the JSON body must be supplied.</param>
    /// <param name="telemetry">Whether the operation carries opt-in static trace labels.</param>
    /// <returns>The generated declaration and implementation ASTs.</returns>
    private static (CppHeaderFileNode Header, CppSourceFileNode Source) Endpoint(bool required = true, bool telemetry = false)
    {
        var operation = new IrOperation
        {
            MethodName = "Save", OriginalMethodName = "StoreRecord", Path = "/records/{id}", HttpMethod = "POST",
            PathParameters = [new()
            {
                Name = "id", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer },
                IsRequired = true, Constraints = new() { Min = 1 }
            }],
            QueryParameters = [], HeaderParameters = [],
            RequestBody = new()
            {
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
                ContentType = "application/vnd.record+json", IsRequired = required
            },
            Responses = [new() { StatusCode = "204" }]
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
        });
        return new CppAstBuilder(new CppGenerationOptions { EmitHttpTelemetry = telemetry }, context)
            .BuildEndpointFiles(client, operation);
    }
}
