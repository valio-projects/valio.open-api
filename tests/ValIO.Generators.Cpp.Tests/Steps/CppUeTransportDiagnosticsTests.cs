using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

namespace ValIO.Generators.Cpp.Tests.Steps;

/// <summary>Verifies the generated Unreal request labels consumed by the HTTP runtime.</summary>
[TestFixture]
public sealed class CppUeTransportDiagnosticsTests
{
    /// <summary>Checks that both options share one static hook for accepted and rejected builders.</summary>
    [Test]
    public void TransportDiagnosticsUsesTheExistingLiteralOnlyRuntimeHook()
    {
        var defaults = RenderEndpoint(new());
        var telemetry = RenderEndpoint(new() { EmitHttpTelemetry = true });
        var diagnostics = RenderEndpoint(new() { TransportDiagnostics = true });
        var both = RenderEndpoint(new() { TransportDiagnostics = true, EmitHttpTelemetry = true });

        defaults.Should().NotContain("SetTraceOperation(");
        diagnostics.Should().Be(telemetry).And.Be(both);
        diagnostics.Should().Contain("SetTraceOperation(", Exactly.Once())
            .And.Contain("RequestBuilder.SetTraceOperation(TEXT(\"StoreRecord\"), TEXT(\"/records/{id}\"));")
            .And.Contain("RequestBuilder.SetRequestName(TEXT(\"ClientStoreRecordAsync\"));")
            .And.Contain("EValIOHttpVerb::Post")
            .And.Contain("SetRequestMetadata(Invalid);")
            .And.Contain("SetRequestMetadata(RequestBuilder);")
            .And.Contain("RequestBuilder.AddQueryParam(")
            .And.Contain("RequestBuilder.SetHeader(")
            .And.Contain("RequestBuilder.SetJsonBodyFromProperty(");
    }

    /// <summary>Checks that unsafe labels are rejected without exposing their values.</summary>
    /// <param name="operationName">The original IR method name to validate.</param>
    /// <param name="route">The original IR route template to validate.</param>
    [TestCase("StoreRecord:private", "/records/{id}")]
    [TestCase("StoreRecord\nprivate", "/records/{id}")]
    [TestCase("StoreRecord", "https://private.example/records/{id}")]
    [TestCase("StoreRecord", "/records/{id}?token=private")]
    [TestCase("StoreRecord", "/records/683427")]
    [TestCase("StoreRecord", "/records/b7d5d35f-5623-48ca-a0f6-c9afa7aa3119")]
    public void TransportDiagnosticsRejectsUnsafeLabelsWithoutEchoingThem(string operationName, string route)
    {
        Action render = () => RenderEndpoint(new() { TransportDiagnostics = true }, operationName, route);

        render.Should().Throw<InvalidOperationException>().Which.Message.Should()
            .Contain("transportDiagnostics").And.NotContain(operationName).And.NotContain(route);
    }

    /// <summary>Renders a POST endpoint with distinct native and trace names and dynamic request values.</summary>
    /// <param name="options">The generation options applied to the endpoint.</param>
    /// <param name="operationName">The stable method name before language-specific affixes.</param>
    /// <param name="route">The route before parameter substitution.</param>
    /// <returns>The generated Unreal endpoint implementation.</returns>
    private static string RenderEndpoint(CppGenerationOptions options, string operationName = "StoreRecord", string route = "/records/{id}")
    {
        var textType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var operation = new IrOperation
        {
            MethodName = "ClientStoreRecordAsync",
            OriginalMethodName = operationName,
            Path = route,
            HttpMethod = "POST",
            PathParameters = [new()
            {
                Name = "id", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer },
                IsRequired = true, Constraints = new() { Min = 1 }
            }],
            QueryParameters = [new() { Name = "Filter", OriginalName = "filter", Type = textType, IsRequired = true }],
            HeaderParameters = [new() { Name = "Session", OriginalName = "X-Session", Type = textType, IsRequired = true }],
            RequestBody = new() { Type = textType, ContentType = "application/vnd.record+json", IsRequired = true },
            Responses = [new() { StatusCode = "204" }],
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var document = new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] },
        };
        var endpoint = new CppAstBuilder(options, new IrDocumentContext(document)).BuildEndpointFiles(client, operation);
        return new CppAstRenderer().Render(endpoint.Source);
    }
}
