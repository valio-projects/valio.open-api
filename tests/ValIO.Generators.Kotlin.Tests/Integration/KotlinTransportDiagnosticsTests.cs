using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Services;
using ValIO.Generators.Kotlin.Ast.Builders;
using ValIO.Generators.Kotlin.Ast.Renderers;
using ValIO.Generators.Kotlin.Options;
using ValIO.Generators.Kotlin.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Kotlin.Tests.Integration;

/// <summary>Verifies the opt-in OkHttp observer at the generator entry point and inside its callback AST.</summary>
[TestFixture]
public sealed class KotlinTransportDiagnosticsTests
{
    /// <summary>Rejects a required request body that the OkHttp method cannot carry.</summary>
    /// <param name="verb">The case-insensitive HTTP method declared by the operation.</param>
    [TestCase("get")]
    [TestCase("HEAD")]
    public void RequiredBodyFailsGenerationWithOriginalOperationId(string verb)
    {
        var operation = new IrOperation
        {
            MethodName = "PrefixedProbe", OriginalMethodName = "probeStatus", HttpMethod = verb, Path = "/probe",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            RequestBody = new IrRequestBody
            {
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String },
                ContentType = "application/json", IsRequired = true
            },
            Responses = [new IrResponse { StatusCode = "204" }]
        };
        var client = new IrClient { Name = "Example", Operations = [operation] };
        Action generate = () => new OkHttpClientAstBuilder(new NamingConverter(), new KotlinIrTypeMapper())
            .BuildFile(client, "example.api", "example.models", new HashSet<string>());
        generate.Should().Throw<NotSupportedException>().WithMessage($"*probeStatus*OkHttp*{verb.ToUpperInvariant()}*");
    }

    /// <summary>Ensures optional non-JSON bodies use the corresponding native writer and reader.</summary>
    /// <param name="kind">The declared schema primitive.</param>
    /// <param name="media">The request and success media type.</param>
    [TestCase(IrPrimitiveKind.String, "text/plain")]
    [TestCase(IrPrimitiveKind.Binary, "application/octet-stream")]
    [TestCase(IrPrimitiveKind.File, "application/octet-stream")]
    public void NativeBodiesUseTheirDeclaredRepresentation(IrPrimitiveKind kind, string media)
    {
        var type = new IrPrimitiveType { PrimitiveKind = kind };
        var operation = new IrOperation
        {
            MethodName = "Send", HttpMethod = "post", Path = "/data",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            RequestBody = new IrRequestBody { Type = type, IsRequired = false, ContentType = media },
            Responses = [new IrResponse { StatusCode = "200", Type = type, ContentTypes = [media] }]
        };
        var client = new IrClient { Name = "Example", Operations = [operation] };
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new KotlinIrTypeMapper())
            .BuildFile(client, "example.api", "example.models", new HashSet<string>(), transportDiagnostics: true);
        var rendered = new KotlinAstRenderer().Render(file);
        rendered.Should().NotContain("json.encodeToString(").And.NotContain("json.decodeFromString")
            .And.Contain("if (body == null) \"\".toRequestBody() else ")
            .And.Contain(kind switch
            {
                IrPrimitiveKind.String => "body.toString().toRequestBody(",
                IrPrimitiveKind.File => "body.asRequestBody(",
                _ => "body.toRequestBody("
            })
            .And.Contain(kind == IrPrimitiveKind.String ? "response.body?.string()" : "response.body?.bytes()");
    }

    /// <summary>Checks original field names, optional arrays, nullable headers and mixed success payloads.</summary>
    [Test]
    public void RendersWireParametersAndBodylessSuccessBranches()
    {
        var scalar = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var array = new IrArrayType { ElementType = scalar };
        var operation = new IrOperation
        {
            MethodName = "Send", HttpMethod = "get", Path = "/items/{entry-id}",
            PathParameters = [new IrParameter { Name = "id", OriginalName = "entry-id", Type = scalar, IsRequired = true }],
            QueryParameters = [
                new IrParameter { Name = "tags", OriginalName = "tag.value", Type = array, IsRequired = false },
                new IrParameter { Name = "values", Type = array, IsRequired = false, Style = IrParameterStyle.PipeDelimited }
            ],
            HeaderParameters = [new IrParameter { Name = "token", OriginalName = "X-API-Token",
                Type = new IrNullableType { InnerType = scalar }, IsRequired = true }],
            Responses = [
                new IrResponse { StatusCode = "204" },
                new IrResponse { StatusCode = "205", Type = scalar },
                new IrResponse { StatusCode = "200", Type = scalar, ContentTypes = ["application/json"] }
            ],
        };
        var client = new IrClient { Name = "Example", Operations = [operation] };
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new KotlinIrTypeMapper())
            .BuildFile(client, "example.api", "example.models", new HashSet<string>(), transportDiagnostics: true);
        var rendered = new KotlinAstRenderer().Render(file);

        rendered.Should().Contain("_pathSegment0 = \"${id}\"")
            .And.Contain("addPathSegment(_pathSegment0)")
            .And.Contain("for (valioItem in tags)")
            .And.Contain("addQueryParameter(\"tag.value\", valioItem.toString())")
            .And.Contain("joinToString(\"|\")")
            .And.Contain("if (token != null)")
            .And.Contain("header(\"X-API-Token\", token.toString())")
            .And.Contain("if (response.code == 204 || response.code == 205)")
            .And.Contain("): String? = observeValioCall(")
            .And.Contain("json.decodeFromString<String>(raw)");
    }

    /// <summary>Ensures a HEAD success never enters the payload decoder, even with a declared JSON schema.</summary>
    [Test]
    public void HeadIgnoresDeclaredBody()
    {
        var operation = new IrOperation
        {
            MethodName = "Probe", HttpMethod = "head", Path = "/probe",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            Responses = [new IrResponse { StatusCode = "200", ContentTypes = ["application/json"],
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } }]
        };
        var client = new IrClient { Name = "Example", Operations = [operation] };
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new KotlinIrTypeMapper())
            .BuildFile(client, "example.api", "example.models", new HashSet<string>(), transportDiagnostics: true);
        var rendered = new KotlinAstRenderer().Render(file);
        rendered.Should().Contain("suspend fun probe(").And.NotContain("json.decodeFromString(");
    }

    /// <summary>Checks the disabled default, explicit flags and invalid configuration values.</summary>
    /// <param name="json">The raw plugin option object.</param>
    /// <param name="enabled">The expected option value.</param>
    /// <param name="valid">Whether the parser should accept the value.</param>
    [TestCase("{}", false, true)]
    [TestCase("{\"transportDiagnostics\":false}", false, true)]
    [TestCase("{\"transportDiagnostics\":true}", true, true)]
    [TestCase("{\"transportDiagnostics\":\"true\"}", false, false)]
    public void ParsesBooleanOption(string json, bool enabled, bool valid)
    {
        var descriptor = new KotlinOptionsDescriptor();
        var options = descriptor.ParseOptions(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!, out var errors);

        options.Should().BeOfType<KotlinGenerationOptions>().Which.TransportDiagnostics.Should().Be(enabled);
        if (valid) errors.Should().BeEmpty();
        else errors.Should().ContainSingle().Which.Should().Contain("transportDiagnostics");
        descriptor.GetOptionDescriptions().Should().ContainSingle(description => description.Name == "transportDiagnostics");
    }

    /// <summary>Checks that normal generation preserves the observer-free API unless explicitly enabled.</summary>
    /// <returns>A task completed after checking the generated files.</returns>
    [Test]
    public async Task OptInEmitsOneRuntimeAndPreservesLegacyOutputByDefault()
    {
        using var harness = new KotlinPipelineTestHarness();
        var source = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var baseline = await harness.RunAsync(source);
        var enabled = await harness.RunAsync(source, new KotlinGenerationOptions { TransportDiagnostics = true });

        var baselineClient = baseline.GeneratedFiles.Single(file => file.RelativePath.EndsWith("Api.kt", StringComparison.Ordinal));
        baseline.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith("ValioCallDiagnostic.kt", StringComparison.Ordinal));
        baselineClient.Content.Should().Contain("awaitResponse(request).use").And.NotContain("onValioDiagnostic");

        var client = enabled.GeneratedFiles.Single(file => file.RelativePath == baselineClient.RelativePath);
        client.Content.Should().Contain("onValioDiagnostic: Function1<com.example.generated.api.ValioCallDiagnostic, Unit>? = null")
            .And.Contain("observeValioCall(\"getUserById\", \"GET\", \"/users/{id}\", this.onValioDiagnostic)")
            .And.Contain("awaitResponse(request, valioObservation).use");

        var runtime = enabled.GeneratedFiles.Should().ContainSingle(file => file.RelativePath.EndsWith("ValioCallDiagnostic.kt",
            StringComparison.Ordinal)).Which;
        runtime.Content.Should().StartWith("package com.example.generated.api")
            .And.Contain("data class ValioCallDiagnostic(")
            .And.Contain("headers.safeId(\"x-response-id\")")
            .And.Contain("headers.retryAfterSeconds()")
            .And.Contain("observer?.invoke(event)")
            .And.Contain("enum class ValioCallCode")
            .And.Contain("class ValioCallException")
            .And.Contain("ValioCallException.Timeout(diagnostic, failure)")
            .And.Contain("ValioCallException.InvalidRequest(diagnostic, failure)")
            .And.Contain("else -> ValioCallException(diagnostic, failure)")
            .And.Contain("throw failure");
    }

    /// <summary>Checks that the generated hooks receive structured native values and survive operation-name collisions.</summary>
    [Test]
    public void PlacesDiagnosticPhasesAtTheNativeBoundaries()
    {
        var type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var operation = new IrOperation
        {
            MethodName = "SaveItemWithAffix",
            OriginalMethodName = "SaveItem",
            HttpMethod = "post",
            Path = "/items/{valioObservation}?fixed=private-value",
            PathParameters = [new IrParameter { Name = "valioObservation", Type = type, IsRequired = true }],
            QueryParameters = [],
            HeaderParameters = [],
            RequestBody = new IrRequestBody { Type = type, IsRequired = true, ContentType = "application/json" },
            Responses = [new IrResponse { StatusCode = "200", Type = type, ContentTypes = ["application/json"] }],
        };
        var client = new IrClient { Name = "items", Operations = [operation] };
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new KotlinIrTypeMapper())
            .BuildFile(client, "example.api", "example.models", new HashSet<string>(), transportDiagnostics: true);
        var rendered = new KotlinAstRenderer().Render(file);

        rendered.Should().Contain("observeValioCall(\"SaveItem\", \"POST\", \"/items/{valioObservation}\", this.onValioDiagnostic) { valioObservation_ ->")
            .And.Contain("valioObservation_?.enter(ValioDiagnosticPhase.REQUEST_SERIALIZATION)")
            .And.Contain("valioObservation_?.enter(ValioDiagnosticPhase.REQUEST_VALIDATION)")
            .And.Contain("valioObservation_?.enter(ValioDiagnosticPhase.HTTP)")
            .And.Contain("valioObservation_?.enter(ValioDiagnosticPhase.RESPONSE_JSON)")
            .And.Contain("valioObservation_?.decodingFailed(json, raw)")
            .And.Contain("observation?.nativeFailure(error, call.isCanceled())")
            .And.Contain("observation?.sending(call.request())")
            .And.Contain("observation?.receiving(response)")
            .And.Contain("continuation.resumeWith(Result.failure(error))");
        rendered.IndexOf("observation?.receiving(response)", StringComparison.Ordinal).Should()
            .BeLessThan(rendered.IndexOf("sourceBody.bytes()", StringComparison.Ordinal));
    }
}
