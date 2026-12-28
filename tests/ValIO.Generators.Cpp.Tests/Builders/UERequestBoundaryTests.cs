using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Services;
using static ValIO.Generators.Cpp.Tests.Builders.UEClientLifecycleTests;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Checks validation of HTTP parameters before URL escaping, body serialization or client dispatch.</summary>
[TestFixture]
public sealed class UERequestBoundaryTests
{
    /// <summary>A required route component with no explicit minimum length in the source schema.</summary>
    private static readonly IrParameter Period = new()
    {
        Name = "Period", OriginalName = "period", IsRequired = true,
        Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String }
    };

    /// <summary>Checks the flat leaderboard route and both public entry points that consume its parameter struct.</summary>
    [Test]
    public void EmptyPeriodRejectsBothTheStandaloneBuilderAndTheTypedCall()
    {
        var source = Render(Period);
        InOrder(source, "::Validate(const FGetLeaderboardParams& Params)", "Params.Period.IsEmpty()",
            "return TEXT(\"request.path.period.empty\");", "return nullptr;",
            "::Build(const FGetLeaderboardParams& Params)", "const TCHAR* InputError = Validate(Params);", "if (InputError)",
            "SetRequestMetadata(Invalid);", "Invalid.MarkInvalidRequest(InputError);",
            "return Invalid;", "BuildPathUrl(Params)", "SetRequestMetadata(RequestBuilder);", "return RequestBuilder;",
            "::BuildRequestBuilder(", "RequestBuilder = Build(Params);", "::SendWithRequestId(",
            "RequestBuilder = Build(Params);", "Request = RequestBuilder.Build();", "Client->Send(Request)", "ResponseFuture.Next(&Parse)");
        source.Should().Contain("request.path.period.empty", Exactly.Once()).And.NotContain("Params.Period.Trim")
            .And.Contain("Validate(Params)", Exactly.Once()).And.NotContain("MakeFulfilledPromise")
            .And.Contain("Out.ValidationError = Response.ValidationError;");
    }

    /// <summary>Preserves the distinction between absent, null and empty path arguments without banning empty strings elsewhere.</summary>
    [Test]
    public void GroupedRouteRejectsEmptyOnlyAfterPresenceChecks()
    {
        var route = new IrParameter(Period) { Type = new IrNullableType { InnerType = Period.Type } };
        var source = Render(route, Period, Period, new() { Type = Period.Type, IsRequired = true, ContentType = "application/json" });
        InOrder(source, "request.path.period.missing", "request.path.period.null_not_representable",
            "Params.Route.Period.IsEmpty()", "request.path.period.empty");
        source.Should().NotContain("Params.Query.Period.IsEmpty()").And.NotContain("Params.Headers.Period.IsEmpty()")
            .And.NotContain("Params.Body.IsEmpty()").And.NotContain("request.body.empty");
    }

    /// <summary>Checks the encoded text once per supplied parameter, including distinct locals for equal reflected names.</summary>
    /// <param name="format">A byte-string format recognized by the IR reader.</param>
    [TestCase("byte")]
    [TestCase("byte-array")]
    [TestCase("byte[]")]
    public void ByteParametersApplyStringConstraintsBeforeEscaping(string format)
    {
        var digest = new IrParameter
        {
            Name = "Digest", OriginalName = "digest", IsRequired = true,
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.ByteArray, Format = format },
            Constraints = new() { MinLength = 4, MaxLength = 8, Pattern = "^[A-Za-z0-9+/]+={0,2}$" }
        };
        var source = Render(digest, new(digest) { IsRequired = false }, new(digest) { OriginalName = "X-Digest" });
        foreach (var (group, wire) in new[] { ("Route", "path.digest"), ("Query", "query.digest"), ("Headers", "header.X-Digest") })
        {
            var encoded = $"Encoded{group}_Digest";
            var length = $"{encoded}CodePoints";
            InOrder(source, $"const FString {encoded} = FBase64::Encode(Params.{group}.Digest);",
                $"const int32 {length} = FValIOJsonSerializer::CountCodePoints({encoded});",
                $"if ({length} < 4)", $"request.{wire}.min_length",
                $"if ({length} > 8)", $"request.{wire}.max_length",
                $"request.{wire}.pattern_unavailable", $"FRegexMatcher(FRegexPattern(TEXT(\"^[A-Za-z0-9+/]+={{0,2}}$\")), {encoded}).FindNext()",
                $"request.{wire}.pattern\"");
            source.Should().Contain($"CountCodePoints({encoded})", Exactly.Once())
                .And.NotContain($"Params.{group}.Digest.Num()").And.NotContain($"request.{wire}.invalid_base64");
        }
        InOrder(source, "Params.Query.ValIOOptionalPresence_Digest != EValIOFieldPresence::Missing",
            "Params.Query.ValIOOptionalPresence_Digest != EValIOFieldPresence::Null", "EncodedQuery_Digest = FBase64::Encode(");
        source.Should().Contain("FValIOQueryStringBuilder::EncodeComponent(FBase64::Encode(RouteParams.Digest))")
            .And.Contain("AddQueryParam(TEXT(\"digest\"), FBase64::Encode(Params.Query.Digest))")
            .And.Contain("SetHeader(TEXT(\"X-Digest\"), FBase64::Encode(Params.Headers.Digest))")
            .And.Contain("#include \"Internationalization/Regex.h\"");
    }

    /// <summary>Checks that unconstrained byte parameters incur no extra encoding and raw content retains octet bounds.</summary>
    [Test]
    public void UnconstrainedParametersAndBinaryBodiesKeepSeparateRepresentations()
    {
        var bytes = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.ByteArray, Format = "byte" };
        var parameter = new IrParameter(Period) { Type = bytes };
        var source = Render(parameter, parameter, parameter, new()
        {
            Type = bytes.WithConstraints(new() { MinLength = 1, MaxLength = 2 }),
            IsRequired = true, ContentType = "application/octet-stream"
        });
        InOrder(source, "Params.Route.Period.IsEmpty()", "request.path.period.empty",
            "const int32 ParamsBodyCount = Params.Body.Num();",
            "if (ParamsBodyCount < 1)", "request.body.min_length", "if (ParamsBodyCount > 2)", "request.body.max_length",
            "SetBinaryBody(MakeArrayView(Params.Body)");
        source.Should().Contain("FBase64::Encode(", Exactly.Times(3)).And.NotContain("FBase64::Encode(Params.Body)")
            .And.Contain("Params.Body.Num()", Exactly.Once())
            .And.NotContain("request.query.period.empty").And.NotContain("request.header.period.empty");
    }

    /// <summary>Renders an endpoint in isolation so direct schema limits remain visible in validation expressions.</summary>
    /// <param name="route">The required trailing route argument.</param>
    /// <param name="query">An optional query declaration.</param>
    /// <param name="header">An optional header declaration.</param>
    /// <param name="body">An optional request body used to verify isolation from parameter rules.</param>
    /// <returns>The generated implementation for the synthetic operation.</returns>
    private static string Render(IrParameter route, IrParameter? query = null, IrParameter? header = null, IrRequestBody? body = null)
    {
        var operation = new IrOperation
        {
            MethodName = "GetLeaderboard", Path = "/api/v1/me/progression/leaderboards/{" + route.OriginalName + "}",
            HttpMethod = body is null ? "GET" : "POST", PathParameters = [route],
            QueryParameters = query is null ? [] : [query], HeaderParameters = header is null ? [] : [header],
            RequestBody = body, Responses = [new() { StatusCode = "204" }]
        };
        var client = new IrClient { Name = "Progression", Operations = [operation] };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
        });
        var naming = new UENamingConvention();
        var mapper = new UETypeMapper(naming, context);
        var options = new CppGenerationOptions();
        var result = new UEResultAstBuilder(mapper, naming, options, context);
        var api = new UEApiAstBuilder(mapper, naming, options, result, context);
        return new CppAstRenderer().Render(api.BuildEndpoint(client, operation).Source);
    }
}
