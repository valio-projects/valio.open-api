using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.Java.Ast.Builders;
using ValIO.Generators.Java.Ast.Renderers;
using ValIO.Generators.Java.Options;
using ValIO.Generators.Java.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Java.Tests.Integration;

/// <summary>Verifies the opt-in OkHttp observer at the option and generated client boundaries.</summary>
[TestFixture]
public sealed class JavaTransportDiagnosticsTests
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
        Action generate = () => new OkHttpClientAstBuilder(new NamingConverter(), new JavaIrTypeMapper())
            .BuildSourceFile(client, "example");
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
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new JavaIrTypeMapper())
            .BuildSourceFile(client, "example", transportDiagnostics: true);
        var rendered = new JavaAstRenderer().Render(file);
        rendered.Should().NotContain("mapper.writeValueAsBytes(body)").And.NotContain("mapper.readValue(")
            .And.Contain("okhttp3.RequestBody.create(\"\", null)")
            .And.Contain(kind == IrPrimitiveKind.String ? "String.valueOf(body)" : "okhttp3.RequestBody.create(body,")
            .And.Contain(kind == IrPrimitiveKind.String ? "response.body().string()" : "response.body().bytes()");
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
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new JavaIrTypeMapper())
            .BuildSourceFile(client, "example", transportDiagnostics: true);
        var rendered = new JavaAstRenderer().Render(file);

        rendered.Should().Contain("_pathSegment0 = (\"\" + String.valueOf(id))")
            .And.Contain("addPathSegment(_pathSegment0)")
            .And.Contain("for (var _wireItem : tags)")
            .And.Contain("addQueryParameter(\"tag.value\", String.valueOf(_wireItem))")
            .And.Contain("new java.util.StringJoiner(\"|\")")
            .And.Contain("if ((token != null))")
            .And.Contain("header(\"X-API-Token\", String.valueOf(token))")
            .And.Contain("(response.code() == 204) || (response.code() == 205)")
            .And.Contain("return null;")
            .And.Contain("mapper.readValue(response.body().byteStream(), String.class)");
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
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new JavaIrTypeMapper())
            .BuildSourceFile(client, "example", transportDiagnostics: true);
        var rendered = new JavaAstRenderer().Render(file);
        rendered.Should().Contain("public void probe(").And.NotContain("mapper.readValue(");
    }

    /// <summary>Accepts JSON booleans and rejects malformed values without enabling diagnostics.</summary>
    [Test]
    public void DiagnosticsRequireExplicitBoolean()
    {
        var descriptor = new JavaOptionsDescriptor();
        var option = descriptor.GetOptionDescriptions().Single(o => o.Name == "transportDiagnostics");
        option.Kind.Should().Be(OptionKind.Bool);
        option.DefaultValue.Should().Be("false");
        foreach (var value in new object[] { true, "true", false, "false", 1 })
        {
            var parsed = descriptor.ParseOptions(new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement(value) },
                out var errors);
            parsed.Should().BeOfType<JavaGenerationOptions>().Which.TransportDiagnostics.Should().Be(value is true);
            if (value is not bool) errors.Should().ContainSingle().Which.Should().Contain("transportDiagnostics");
            else errors.Should().BeEmpty();
        }
    }

    /// <summary>Ensures the normal client requires neither an observer nor additional source files.</summary>
    /// <returns>The asynchronous pipeline assertions.</returns>
    [Test]
    public async Task DefaultClientHasNoDiagnosticDependency()
    {
        using var harness = new JavaPipelineTestHarness();
        var context = await harness.RunAsync(await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json"));
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath == "api/ValioCallDiagnostic.java" ||
            file.RelativePath == "api/ValioCallException.java");
        var client = context.GeneratedFiles.Single(file => file.RelativePath == "api/EntriesApi.java").Content;
        client.Should().NotContain("ValioCallDiagnostic").And.NotContain("_valio")
            .And.Contain("try (Response response = client.newCall(request).execute())");
    }

    /// <summary>Checks that added operation prefixes and fixed query or fragment values never enter metadata.</summary>
    /// <param name="suffix">The suffix to remove from the diagnostic path.</param>
    [TestCase("#private")]
    [TestCase("?secret=private#more")]
    public void MetadataUsesTheOriginalContractAndOnlyThePath(string suffix)
    {
        var operation = new IrOperation
        {
            MethodName = "PrefixedPing", OriginalMethodName = "Ping", HttpMethod = "get", Path = "/ping" + suffix,
            PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = []
        };
        var client = new IrClient { Name = "Example", Operations = [operation] };
        var file = new OkHttpClientAstBuilder(new NamingConverter(), new JavaIrTypeMapper())
            .BuildSourceFile(client, "example", transportDiagnostics: true);
        new JavaAstRenderer().Render(file).Should().Contain(
            "new ValioCallDiagnostic.Attempt(\"Ping\", \"GET\", \"/ping\", this.onValioDiagnostic)", Exactly.Times(2));
    }

    /// <summary>Checks that required input guards precede serialization and that Jackson finishes before dispatch.</summary>
    /// <returns>The asynchronous request phase assertions.</returns>
    [Test]
    public async Task SerializationIsObservedBeforeCreatingTheNativeCall()
    {
        using var harness = new JavaPipelineTestHarness();
        var context = await harness.RunAsync(await OpenApiFixture.LoadAsync("Transport/json-request-3.0.json"),
            new JavaGenerationOptions { TransportDiagnostics = true });
        var source = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("Api.java", StringComparison.Ordinal)).Content;
        var position = -1;
        foreach (var statement in new[] { "Required request body is null.", "_valio.serializing();",
            "mapper.writeValueAsBytes(body)", "_valio.transport(request);", "client.newCall(request)", "_valio.sent();" })
        {
            var next = source.IndexOf(statement, StringComparison.Ordinal);
            next.Should().BeGreaterThan(position, "the generated operation should reach {0} in order", statement);
            position = next;
        }
    }

    /// <summary>Checks that both operation overloads observe actual transport calls in the configured package.</summary>
    /// <returns>The asynchronous generated source assertions.</returns>
    [Test]
    public async Task ObserverUsesTemplateAndBothNativeCallOverloads()
    {
        using var harness = new JavaPipelineTestHarness();
        var context = await harness.RunAsync(await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json"),
            new JavaGenerationOptions { Package = "org.example", TransportDiagnostics = true });
        var client = context.GeneratedFiles.Single(file => file.RelativePath == "api/EntriesApi.java").Content;
        client.Should().Contain("public EntriesApi(OkHttpClient client, HttpUrl baseUrl, ObjectMapper mapper)")
            .And.Contain("this(client, baseUrl, mapper, null);")
            .And.Contain("ObjectMapper mapper, Consumer<ValioCallDiagnostic> onValioDiagnostic)")
            .And.Contain("new ValioCallDiagnostic.Attempt(\"getEntry\", \"GET\", \"/entries/{entry-id}\", this.onValioDiagnostic)", Exactly.Times(2))
            .And.Contain("_valio.sent();", Exactly.Times(8))
            .And.Contain("try (Response response = call.execute())", Exactly.Times(8))
            .And.Contain("_valio.received(response);", Exactly.Times(8))
            .And.Contain("throw _valio.failed(_valioFailure);", Exactly.Times(8));
        var exception = context.GeneratedFiles.Single(file => file.RelativePath == "api/ValioCallException.java").Content;
        exception.Should().Contain("class ValioCallException extends IOException")
            .And.Contain("class InvalidRequest extends IllegalArgumentException")
            .And.Contain("class Timeout extends SocketTimeoutException")
            .And.Contain("super(summary(diagnostic), cause);");
        var runtime = context.GeneratedFiles.Single(file => file.RelativePath == "api/ValioCallDiagnostic.java").Content;
        runtime.Should().StartWith("package org.example.api;")
            .And.Contain("public record ValioCallDiagnostic(")
            .And.Contain("public enum Code")
            .And.NotContain(".url()").And.NotContain(".body()").And.NotContain(".getMessage()");
    }
}
