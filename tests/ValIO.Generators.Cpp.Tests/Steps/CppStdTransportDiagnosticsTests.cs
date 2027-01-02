using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Options;

namespace ValIO.Generators.Cpp.Tests.Steps;

/// <summary>Checks standalone transport diagnostics configuration and generated client wiring.</summary>
[TestFixture]
public sealed class CppStdTransportDiagnosticsTests
{
    /// <summary>Checks that the option defaults to false and accepts only JSON booleans.</summary>
    /// <param name="flag">The JSON representation of the option, or null when omitted.</param>
    /// <param name="enabled">Whether diagnostics should be enabled.</param>
    /// <param name="invalid">Whether option parsing should reject the supplied value.</param>
    [TestCase(null, false, false)]
    [TestCase("false", false, false)]
    [TestCase("true", true, false)]
    [TestCase("\"true\"", false, true)]
    public void TransportDiagnosticsRequiresABoolean(string? flag, bool enabled, bool invalid)
    {
        var options = ReadOptions(flag, out var errors);

        options.TransportDiagnostics.Should().Be(enabled);
        if (invalid)
            errors.Should().Equal("Option 'transportDiagnostics' must be a boolean");
        else
            errors.Should().BeEmpty();
    }

    /// <summary>Checks opt-in runtime files and the shared sync and async request implementation.</summary>
    /// <returns>The asynchronous pipeline test.</returns>
    [Test]
    public async Task TransportDiagnosticsAddsOneCallBeforeRequestConstruction()
    {
        var document = CreateDocument();
        var defaults = await GenerateAsync(document, ReadOptions(null, out _));
        var disabled = await GenerateAsync(document, ReadOptions("false", out _));
        var enabled = await GenerateAsync(document, ReadOptions("true", out _));
        string[] diagnosticFiles = [
            "Runtime/ValIODiagnostics.h", "Runtime/ValIOHttpBase.h", "Runtime/ValIOJsonBase.h"
        ];

        disabled.Should().BeEquivalentTo(defaults);
        defaults.Keys.Intersect(diagnosticFiles).Should().BeEmpty();
        enabled.Keys.Should().BeEquivalentTo(defaults.Keys.Concat(diagnosticFiles));
        enabled["Runtime/ValIOHttp.h"].Should()
            .Contain("#include \"ValIODiagnostics.h\"").And.Contain("#include \"ValIOHttpBase.h\"");
        enabled["Runtime/ValIOJson.h"].Should()
            .Contain("#include \"ValIODiagnostics.h\"").And.Contain("#include \"ValIOJsonBase.h\"");

        const string sourceFile = "Clients/Impl/StoreClient.cpp";
        const string startCall = "ValIO::CallDiagnostics diagnostics = _http->StartCall(\"OriginalMethodName\", \"GET\", GetOrderByIdPath);";
        const string buildPath = "std::string path = std::string(GetOrderByIdPath);";
        var implementation = enabled[sourceFile];
        implementation.Should().Contain("_http->StartCall(", Exactly.Once())
            .And.Contain(startCall).And.Contain(buildPath)
            .And.Contain("StoreClient::GetOrderByIdAsync(")
            .And.Contain("_http->SendWithDiagnostics(httpRequest, cancellationToken, &diagnostics)", Exactly.Once())
            .And.Contain("ValIO::ParseWithDiagnostics<Order>(response.Body, ValIO::JsonStringFormat::Plain, &diagnostics)", Exactly.Once());
        implementation.IndexOf(startCall, StringComparison.Ordinal).Should()
            .BeLessThan(implementation.IndexOf(buildPath, StringComparison.Ordinal));

        defaults[sourceFile].Should().NotContain("StartCall(").And.NotContain("&diagnostics")
            .And.Contain("_http->Send(httpRequest, cancellationToken)")
            .And.Contain("ValIO::Parse<Order>(response.Body, ValIO::JsonStringFormat::Plain)");
        defaults["Runtime/ValIOHttp.h"].Should().NotContain("ValIODiagnostics.h").And.NotContain("ValIOHttpBase.h");
        defaults["Runtime/ValIOJson.h"].Should().NotContain("ValIODiagnostics.h").And.NotContain("ValIOJsonBase.h");
    }

    /// <summary>Checks native failure handling stays attached to the original transport, parser and typed codec.</summary>
    /// <returns>The asynchronous pipeline test.</returns>
    [Test]
    public async Task DiagnosticEventsFollowTheActualAttemptAndKeepNativeErrors()
    {
        var files = await GenerateAsync(CreateDocument(), ReadOptions("true", out _));
        var implementation = files["Clients/Impl/StoreClient.cpp"];
        implementation.Should().Contain("diagnostics.Failed(sendResult.error().What);")
            .And.Contain("ValIO::ReportHttpError(diagnostics, response.Body);")
            .And.Contain("ValIO::ErrorFromStatus(response.StatusCode, response.Body)")
            .And.Contain("diagnostics.ProcessingFailed();")
            .And.Contain("diagnostics.JsonRequestFailed(exception.id);")
            .And.Contain("diagnostics.ValidationFailed();")
            .And.Contain("error.Message = exception.what();");

        var transport = files["Runtime/ValIOHttp.cpp"].Split('\n', StringSplitOptions.TrimEntries);
        transport.Should().ContainInOrder("if (diagnostics) diagnostics->RecordSend();", "const auto result = Client->send(wire);",
            "if (diagnostics && PlainClient && PlainClient->DeadlineExpired) diagnostics->TimedOut();",
            "else if (diagnostics && result.error() == httplib::Error::Read) diagnostics->ReadFailed();");
        transport.Should().ContainInOrder("if (diagnostics) diagnostics->BeginAttempt(current.Headers);",
            "pipeline.BeforeSend(current, cancellationToken);", "if (diagnostics) diagnostics->Dispatching(current.Headers);",
            "auto result = _impl->Dispatch(current, cancellationToken, diagnostics);", "if (diagnostics) diagnostics->FlushSend();",
            "diagnostics->Received();", "pipeline.AfterReceive(current, *result, cancellationToken);", "++retries;");

        var codec = files["Runtime/ValIOJsonBase.h"];
        codec.Split('\n', StringSplitOptions.TrimEntries).Should().ContainInOrder(
            "const nlohmann::json parsed = nlohmann::json::parse(body);", "if (diagnostics) diagnostics->Envelope(parsed);",
            "return ReadJson<T>(parsed, format);", "if (decoded) diagnostics->InvalidResponse();",
            "else diagnostics->InvalidJson();", "error.Body = std::string(body);", "return MakeError<T>(error);");
        codec.Should().Contain("return ParseWithDiagnostics<T>(body, format, nullptr);");
    }

    /// <summary>Verifies that the observer contract cannot expose request or response content.</summary>
    /// <returns>The asynchronous pipeline test.</returns>
    [Test]
    public async Task DiagnosticContractCarriesOnlyLabelsStatusAndValidatedIdentifiers()
    {
        var files = await GenerateAsync(CreateDocument(), ReadOptions("true", out _));
        var source = files["Runtime/ValIODiagnostics.h"];
        var start = source.IndexOf("struct CallDiagnostic {", StringComparison.Ordinal);
        var end = source.IndexOf("};", start, StringComparison.Ordinal);
        var contract = source[start..end];
        contract.Should().Contain("OperationId").And.Contain("Method").And.Contain("Path")
            .And.Contain("Stage").And.Contain("Code").And.Contain("Status").And.Contain("RequestId")
            .And.Contain("ResponseId").And.Contain("TraceId");
        contract.Should().NotContainAny(["Body", "Header", "Message", "Error", "Url", "Query"]);
        source.Should().Contain("if (IsUuid(requestId))").And.Contain("if (IsUuid(responseId))")
            .And.Contain("if (IsTrace(trace))").And.Contain("(*Observer)(snapshot);");
        source.Should().NotContainAny(["Authorization", "Cookie", ".what()", ".Message", ".Body"]);
    }

    /// <summary>Parses standalone options through the C++ configuration descriptor.</summary>
    /// <param name="flag">The JSON representation of the diagnostics option, or null when omitted.</param>
    /// <param name="errors">The configuration errors reported by the descriptor.</param>
    /// <returns>The standalone options for both client styles.</returns>
    private static CppGenerationOptions ReadOptions(string? flag, out IReadOnlyList<string> errors)
    {
        var raw = new Dictionary<string, JsonElement>
        {
            ["runtime"] = JsonSerializer.SerializeToElement("std"),
            ["apiStyle"] = JsonSerializer.SerializeToElement("both"),
        };
        if (flag is not null)
        {
            using var json = JsonDocument.Parse(flag);
            raw["transportDiagnostics"] = json.RootElement.Clone();
        }

        return (CppGenerationOptions)new CppOptionsDescriptor().ParseOptions(raw, out errors)!;
    }

    /// <summary>Creates a typed operation whose source name differs from the generated method name.</summary>
    /// <returns>The standalone document fixture.</returns>
    private static IrDocument CreateDocument()
    {
        var order = new IrModel
        {
            Name = "Order",
            Properties = [new()
            {
                Name = "Id", OriginalName = "id", IsRequired = true,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long },
            }],
        };
        var operation = new IrOperation
        {
            MethodName = "GetOrderById",
            OriginalMethodName = "OriginalMethodName",
            HttpMethod = "GET",
            Path = "/v2/store/order/{orderId}",
            PathParameters = [new()
            {
                Name = "orderId", IsRequired = true, Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long },
            }],
            QueryParameters = [],
            HeaderParameters = [],
            Responses = [new() { StatusCode = "200", Type = new IrModelReference { ModelName = "Order" } }],
        };
        return new IrDocument
        {
            Metadata = new(), Models = [order], Enums = [],
            Clients = [new IrClient { Name = "Store", Operations = [operation] }],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = ["Order"] },
        };
    }

    /// <summary>Runs the C++ generation pipeline and collects its rendered output.</summary>
    /// <param name="document">The standalone API being generated.</param>
    /// <param name="options">The parsed C++ generator options.</param>
    /// <returns>The generated files keyed by relative path.</returns>
    private static async Task<Dictionary<string, string>> GenerateAsync(IrDocument document, CppGenerationOptions options)
    {
        using var services = new ServiceCollection()
            .AddSingleton<ICppAstRenderer, CppAstRenderer>()
            .BuildServiceProvider();
        var pipeline = new CppGeneratorPlugin().CreatePipeline(services);
        var context = new GenerationContext
        {
            IrDocument = document,
            Configuration = new GenerationConfiguration { LanguageId = "cpp", PluginOptions = options },
            PluginOptions = options,
        };
        await pipeline.ExecuteAsync(context);
        return context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
    }
}
