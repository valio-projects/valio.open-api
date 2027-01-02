using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using static ValIO.Generators.Cpp.Tests.Builders.UEClientLifecycleTests;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Protects response precedence, shared reads and existing Blueprint consumers during header factoring.</summary>
[TestFixture]
public sealed class UEHeaderPlanTests
{
    /// <summary>Repeated response contracts must not cause per-status wire reads or reference another operation.</summary>
    [Test]
    public void CommonScalarHeadersAreReadOnceAcrossSuccessAndFailure()
    {
        var statuses = new[] { "200", "400", "401", "403", "404", "409", "413", "415", "500", "503", "504" };
        var (source, rules, library) = Render(statuses.Select(code => new IrResponse
        {
            StatusCode = code, Headers = [ new() { Name = "X-Request-Id", Type = new IrPrimitiveType
                { PrimitiveKind = IrPrimitiveKind.Uuid } }, Trace() ]
        }).ToArray(), share: true);
        source.Should().Contain("Response.TryReadSingleHeader(TEXT(\"X-Request-Id\")", Exactly.Once())
            .And.Contain("Response.TryReadSingleHeader(TEXT(\"X-Trace-Id\")", Exactly.Once())
            .And.Contain("FGuid::ParseExact(", Exactly.Once()).And.Contain("FRegexMatcher(", Exactly.Once())
            .And.NotContain("MakeShared<FJsonValueString>").And.NotContain("GetHeaderValues(")
            .And.Contain("bResponseStatusMatches = Response.HasAnyStatus(", Exactly.Once())
            .And.Contain("if (bResponseStatusMatches)").And.NotContain("Response.StatusCode == 400 ||");
        InOrder(source, "if (bIsResponseSuccess || bHasHttpError)", "bReadHeaderXRequestId =",
            "if (!bReadHeaderXRequestId)", "response.header.X-Request-Id.invalid_guid",
            "FPROBERules::ResponseHeader_XTraceId_Pattern", "if (bIsResponseSuccess)", "if (bHasHttpError)");
        rules.Should().Contain("ResponseHeader_XTraceId_Pattern", Exactly.Once()).And.NotContain("_Header_XTraceId");
        library.Should().Contain("GetResponseHeader_XTraceIdRules()", Exactly.Once()).And.NotContain("_Header_XTraceId");
    }

    /// <summary>Hoists the same named header across operations without sharing stricter per-operation constraints.</summary>
    [Test]
    public void RepeatedScalarValidatorsBelongToTheirOwnModuleAndRespectOverrides()
    {
        var operations = new[] { "List", "Accept", "Finalize" }.Select(name => new IrOperation
        {
            MethodName = name, Path = "/" + name, HttpMethod = "GET",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            Responses = [new() { StatusCode = "200", Headers = [Trace(required: name == "Finalize")] }]
        }).ToArray();
        var client = new IrClient { Name = "Records", Operations = operations };
        var builder = new CppAstBuilder(new CppGenerationOptions
        {
            ModuleApiMacro = "PROBE_API", ShareResponseHeaderRules = true
        }, new(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
        }));
        var renderer = new CppAstRenderer();
        var files = builder.BuildRules();
        const string helper = "PROBERulesCheckResponseHeader_XTraceId";
        var body = renderer.Render(files["Private/Rules/PROBERulesDecoders.cpp"]);
        body.Should().Contain("bool " + helper, Exactly.Once()).And.Contain("Response.TryReadSingleHeader(", Exactly.Once())
            .And.Contain("Diagnostic = TEXT(\"response.header.X-Trace-Id.pattern\")").And.Contain("return false;")
            .And.Contain("return true;").And.NotContain("Out.");
        renderer.Render(files["Private/Rules/PROBERulesDecoders.h"]).Should().Contain("bool " + helper);
        foreach (var operation in operations.Take(2))
        {
            renderer.Render(builder.BuildEndpointFiles(client, operation).Source).Should()
                .Contain($"const bool bReadHeaderXTraceId = {helper}(Response, DiagnosticHeaderXTraceId);", Exactly.Once())
                .And.Contain("#include \"Rules/PROBERulesDecoders.h\"").And.NotContain("FRegexMatcher(")
                .And.NotContain("Response.TryReadSingleHeader(");
        }
        renderer.Render(builder.BuildEndpointFiles(client, operations[2]).Source).Should()
            .Contain("Response.TryReadSingleHeader(TEXT(\"X-Trace-Id\"), true").And.NotContain(helper);
    }

    /// <summary>Default output still publishes the old rule accessors even when validation is shared.</summary>
    [Test]
    public void ExistingBlueprintAndNativeGetterNamesRemainAvailableByDefault()
    {
        var (source, rules, library) = Render([
            new() { StatusCode = "200", Headers = [Trace()] },
            new() { StatusCode = "403", Headers = [Trace()] }
        ]);
        source.Should().Contain("Response.TryReadSingleHeader(", Exactly.Once());
        foreach (var code in new[] { "200", "403" })
        {
            rules.Should().Contain($"List_Response{code}_Header_XTraceId_Pattern");
            library.Should().Contain($"GetList_Response{code}_Header_XTraceIdRules()");
        }
    }

    /// <summary>An exact override must exclude the range and the range must exclude the default.</summary>
    [Test]
    public void DefaultAndRangeSkipOverridesEvenWhenASpecificResponseHasNoHeaders()
    {
        var (source, _, _) = Render([
            new() { StatusCode = "default", Headers = [Trace()] },
            new() { StatusCode = "4XX", Headers = [Trace(required: true)] },
            new() { StatusCode = "403" },
            new() { StatusCode = "409", Headers = [Trace()] }
        ], share: true);
        source.Should().Contain("Response.TryReadSingleHeader(", Exactly.Twice())
            .And.Contain("Response.StatusCode == 409 ? true : Response.StatusCode / 100 != 4")
            .And.Contain("Response.StatusCode == 403 || Response.StatusCode == 409 ? false : Response.StatusCode / 100 == 4")
            .And.Contain("TEXT(\"X-Trace-Id\"), false, WireHeaderXTraceId,")
            .And.Contain("TEXT(\"X-Trace-Id\"), true, WireHeaderXTraceId_2,");
    }

    /// <summary>Two unequal constraints on the same field require separate runtime checks.</summary>
    [Test]
    public void DifferentLimitsDoNotCollapse()
    {
        var (source, rules, _) = Render([
            new() { StatusCode = "200", Headers = [Trace()] },
            new() { StatusCode = "400", Headers = [Trace(pattern: "^[A-Z]+$")] }
        ], share: true);
        source.Should().Contain("Response.TryReadSingleHeader(", Exactly.Twice()).And.Contain("FRegexMatcher(", Exactly.Twice());
        rules.Should().Contain("^[a-z]+$").And.Contain("^[A-Z]+$");
    }

    /// <summary>When two headers fail the first reported error follows that status's declared order.</summary>
    [Test]
    public void FirstErrorAndWireLocalNamesRemainUnambiguous()
    {
        var (source, _, _) = Render([
            new() { StatusCode = "200", Headers = [
                new() { Name = "Value", IsRequired = true, Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } },
                new() { Name = "X-Count", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer } }, Trace()] },
            new() { StatusCode = "400", Headers = [Trace()] }
        ]);
        InOrder(source, "TOptional<FString> WireHeaderValue;", "Response.TryReadSingleHeader(TEXT(\"Value\")",
            "Response.GetHeaderValues(TEXT(\"X-Count\"))", "TSharedPtr<FJsonValue> HeaderValue",
            "Response.TryReadSingleHeader(TEXT(\"X-Trace-Id\")");
        source.Should().Contain("Response.TryReadSingleHeader(TEXT(\"X-Trace-Id\")", Exactly.Once());
    }

    /// <summary>Conflicting header order can require separate checks, but no status reads a field twice.</summary>
    [Test]
    public void ReversedOrderDoesNotReorderDiagnosticsOrCreateAnUnboundedPlan()
    {
        var other = new IrResponseHeader { Name = "X-First", IsRequired = true };
        var (source, _, _) = Render([
            new() { StatusCode = "200", Headers = [Trace(), other] },
            new() { StatusCode = "400", Headers = [other, Trace()] }
        ]);
        InOrder(source, "if (Response.StatusCode == 200)", "Response.TryReadSingleHeader(",
            "Response.GetHeaderValues(TEXT(\"X-First\"))", "if (Response.StatusCode == 400)", "Response.TryReadSingleHeader(");
        source.Should().Contain("Response.GetHeaderValues(", Exactly.Once());
    }

    /// <summary>Builds a fresh scalar contract for each declaration, without relying on reference identity.</summary>
    /// <param name="required">Whether a missing header terminates parsing.</param>
    /// <param name="pattern">The declared wire constraint.</param>
    /// <returns>A response header used in the test document.</returns>
    private static IrResponseHeader Trace(bool required = false, string pattern = "^[a-z]+$") =>
        new() { Name = "X-Trace-Id", IsRequired = required, Type = new IrPrimitiveType
            { PrimitiveKind = IrPrimitiveKind.String, Constraints = new() { Pattern = pattern } } };

    /// <summary>Exercises the real endpoint and both types of contract rules.</summary>
    /// <param name="responses">The responses to publish.</param>
    /// <param name="share">Whether to use the module-wide response rule names.</param>
    /// <returns>Native implementation, public constants and reflected declarations.</returns>
    private static (string Source, string Rules, string Library) Render(IReadOnlyList<IrResponse> responses, bool share = false)
    {
        var operation = new IrOperation
        {
            MethodName = "List", Path = "/records", HttpMethod = "GET",
            PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = responses
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var builder = new CppAstBuilder(new CppGenerationOptions { ModuleApiMacro = "PROBE_API", ShareResponseHeaderRules = share },
            new(new IrDocument
            {
                Metadata = new(), Clients = [client], Models = [], Enums = [],
                TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
            }));
        var renderer = new CppAstRenderer();
        var rules = builder.BuildRules();
        return (renderer.Render(builder.BuildEndpointFiles(client, operation).Source),
            renderer.Render(rules["Public/Rules/PROBERules.h"]), renderer.Render(rules["Public/Rules/PROBERulesLibrary.h"]));
    }
}
