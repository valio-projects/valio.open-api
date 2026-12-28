using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using ValIO.Generators.Cpp.Services;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Exercises the generated Unreal request and response guards independently of the standard C++ profile.</summary>
[TestFixture]
public sealed class UEValidationTests
{
    /// <summary>References the fixture's response and request model.</summary>
    private static readonly IrModelReference Record = new() { ModelName = "Record" };

    /// <summary>Verifies that each request limit produces its own diagnostic before formatting any wire values.</summary>
    [Test, SetCulture("ru-RU")]
    public void RequestArgumentsFailIndependentlyBeforeDispatch()
    {
        var (_, source) = Render(Record);
        source.Should().Contain("if (Params.Route.Id < 1)")
            .And.Contain("if (Params.Route.Id > 100)")
            .And.Contain("if (Params.Query.Score <= 0.25)")
            .And.Contain("if (Params.Query.Score >= 9.75)")
            .And.Contain(" = FMath::IsFinite(Params.Query.Score);")
            .And.Contain(" = Params.Headers.Trace.Contains(TEXT(\"\\r\"));")
            .And.Contain(" = Params.Headers.Trace.Contains(TEXT(\"\\n\"));")
            .And.Contain("RequestBuilder.SetHeader(TEXT(\"X-Trace\"), Params.Headers.Trace)")
            .And.Contain("RequestBuilder.AddQueryParam(TEXT(\"search.score\"), FValIOJsonSerializer::FormatNumber(Params.Query.Score))")
            .And.Contain("FValIOJsonSerializer::CountCodePoints(Params.Body.Title)", Exactly.Once());
        CheckOrder(source, "const int32 ParamsBodyTitleCodePoints = FValIOJsonSerializer::CountCodePoints(Params.Body.Title);",
            "if (ParamsBodyTitleCodePoints < 2)", "return TEXT(\"request.body.title.min_length\");",
            "if (ParamsBodyTitleCodePoints > 40)", "return TEXT(\"request.body.title.max_length\");");
        var checks = new[]
        {
            "path.id.minimum", "path.id.maximum", "query.search.score.non_finite", "query.search.score.exclusive_minimum",
            "query.search.score.exclusive_maximum", "header.X-Trace.carriage_return", "header.X-Trace.line_feed",
            "body.title.min_length", "body.title.max_length", "body.detail.code.max_length",
            "body.details[].code.max_length", "body.limits{}.minimum"
        };
        foreach (var check in checks)
        {
            var assignment = $"return TEXT(\"request.{check}\");";
            source.Should().Contain(assignment, Exactly.Once());
            CheckOrder(source, assignment, "const TCHAR* InputError = Validate(Params);", "if (InputError)",
                "Invalid.MarkInvalidRequest(InputError);", "return Invalid;", "BuildPathUrl(Params.Route)",
                "RequestBuilder.SetJsonBodyFromStruct", "Client->Send(Request)");
        }
        CheckOrder(source, "::SendWithRequestId(", "RequestBuilder = Build(Params);", "Request = RequestBuilder.Build();",
            "Request.StateObserver = MoveTemp(Observer);", "Client->SendCancellable(", "Client->Send(Request)", "ResponseFuture.Next(&Parse)");
        source.Should().NotContain("MakeFulfilledPromise").And.NotContain("Request.BodyBytes.IsEmpty()");
    }

    /// <summary>Checks that native builders, Blueprint builders and dispatch share one input validation pass per call.</summary>
    [Test]
    public void StandaloneBuilderCannotBypassARejectedSchema()
    {
        var source = Render(Record).Source;
        source.Should().Contain("Validate(Params)", Exactly.Once()).And.Contain("RequestBuilder = Build(Params);", Exactly.Times(2))
            .And.Contain("Invalid.MarkInvalidRequest(InputError);", Exactly.Once()).And.NotContain("BuildValidated");
        CheckOrder(source, "::Build(const FSaveParams& Params)", "const TCHAR* InputError = Validate(Params);", "if (InputError)",
            "SetRequestMetadata(Invalid);", "Invalid.MarkInvalidRequest(InputError);", "return Invalid;",
            "RequestBuilder.SetJsonBodyFromStruct", "SetRequestMetadata(RequestBuilder);", "return RequestBuilder;",
            "::BuildRequestBuilder(const FSaveParams& Params)", "RequestBuilder = Build(Params);",
            "UValIORequestBuilder::From(RequestBuilder)", "::SendWithRequestId(", "RequestBuilder = Build(Params);", "Client->Send(Request)");
    }

    /// <summary>Checks presence and type before accessing fields, including nullable and optional members.</summary>
    [Test]
    public void ModelFieldsHaveDistinctChecksAndNoPartialOutput()
    {
        var (_, source) = Render(Record);
        CheckOrder(source, "FSaveResult Out = {};", "Out.Response = Response;", "Out.ValidationError = Response.ValidationError;",
            "const bool bIsResponseSuccess = Response.IsSuccess();",
            "if (bIsResponseSuccess)", "if (Response.StatusCode == 204)", "return Out;", "if (Response.StatusCode == 200)",
            RejectBody("empty"), RejectBody("invalid_json_object"),
            "FValIOJsonSerializer::TryGetExactField(JsonObject, TEXT(\"title\"))", RejectBody("title.missing"),
            RejectBody("title.null"), RejectBody("title.expected_string"), RejectBody("title.min_length"), RejectBody("title.max_length"),
            RejectBody("count.missing"), RejectBody("count.invalid_integer"),
            RejectBody("note.expected_string"), RejectBody("detail.code.missing"),
            "FValIOJsonSerializer::JsonObjectToStruct", RejectBody("conversion"), "Out.SuccessBody = MoveTemp(DecodedBody);");
        source.Should().NotContain("response.SuccessBody.count.null")
            .And.NotContain("response.SuccessBody.note.missing")
            .And.NotContain("GetBodyAs<FRecord>")
            .And.NotContain("&&");
    }

    /// <summary>Checks nested container elements without including user-provided map keys in diagnostics.</summary>
    [Test]
    public void NestedFieldsAndCollectionsKeepStaticPaths()
    {
        var (_, source) = Render(Record);
        CheckOrder(source, "Params.Body.Detail.Code", "request.body.detail.code.max_length",
            "for (const auto& RequestItem0 : Params.Body.Details)", "RequestItem0.Code", "request.body.details[].code.max_length",
            "for (const auto& RequestItem0 : Params.Body.Limits)", "RequestItem0.Value < 1", "request.body.limits{}.minimum");
        CheckOrder(source, RejectBody("details[].code.max_length"), RejectBody("limits.expected_object"),
            RejectBody("limits{}.invalid_value"), RejectBody("limits{}.expected_number"),
            RejectBody("limits{}.minimum"), "FValIOJsonSerializer::JsonObjectToStruct");
        source.Should().Contain("JsonFieldDetailCode = FValIOJsonSerializer::TryGetExactField(JsonFieldDetailObject, TEXT(\"code\"))")
            .And.Contain("JsonFieldDetailsItemCode = FValIOJsonSerializer::TryGetExactField(JsonFieldDetailsItemObject, TEXT(\"code\"))")
            .And.Contain("FValIOJsonSerializer::TryGetInt32(JsonFieldLimitsValue, JsonFieldLimitsValueInteger)")
            .And.NotContain("JsonObjectField")
            .And.NotContain("->TryGetField(")
            .And.NotContain("Pair.Key");
    }

    /// <summary>Checks reflected array decoding and distinct diagnostic paths for each status using a shared DTO decoder.</summary>
    [Test]
    public void ArrayElementsAndErrorResponsesKeepSeparatePaths()
    {
        var (header, source) = Render(new IrArrayType { ElementType = Record });
        header.Should().Contain("Record.h").And.Contain("TArray<FRecord> SuccessBody;");
        CheckOrder(source, "URecordsSaveLibraryDecodeDetail(const FValIOResponse& Response, FDetail& Destination)",
            "FValIOJsonSerializer::TryGetExactField(JsonObject, TEXT(\"code\"))", "return TEXT(\".code.missing\");",
            "FValIOJsonSerializer::JsonObjectToStruct(JsonObject, FDetail::StaticStruct(), &DecodedBody)",
            "return TEXT(\".conversion\");", "Destination = MoveTemp(DecodedBody);", "return nullptr;");
        CheckOrder(source, "const bool bHasHttpError = Response.GetErrorType() == EValIOErrorType::HttpError;",
            "if (bIsResponseSuccess)", "Response.GetBodyAsJsonValue()", RejectBody("expected_array"),
            "for (const auto& JsonValueItem : JsonValue->AsArray())",
            "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody[].expected_object\"));",
            "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody[].title.missing\"));",
            "FindFProperty<FProperty>(Out.StaticStruct(), TEXT(\"SuccessBody\"))",
            "FValIOJsonSerializer::JsonValueToProperty(JsonValue, BodyProperty, &DecodedBody)",
            "Out.SuccessBody = MoveTemp(DecodedBody);", "if (bHasHttpError)", "if (Response.StatusCode == 404)",
            "DecodeError = URecordsSaveLibraryDecodeDetail(Response, Out.Body404);",
            "return ValIO::FinishDecode(Out, TEXT(\"response.Body404\"), DecodeError);",
            "if (Response.StatusCode / 100 == 4)",
            "DecodeError = URecordsSaveLibraryDecodeDetail(Response, Out.Body4XX);",
            "return ValIO::FinishDecode(Out, TEXT(\"response.Body4XX\"), DecodeError);",
            "DecodeError = URecordsSaveLibraryDecodeDetail(Response, Out.BodyDefault);",
            "return ValIO::FinishDecode(Out, TEXT(\"response.BodyDefault\"), DecodeError);");
        source.Should().Contain("return TEXT(\".code.missing\");", Exactly.Once())
            .And.NotContain("GetBodyAs<TArray").And.NotContain("FJsonObjectConverter::JsonValueToUProperty");
    }

    /// <summary>Checks that typed scalar failures return individually while binary and HEAD responses bypass JSON.</summary>
    [Test]
    public void ScalarsUseReflectionAndBodylessResponsesSkipConversion()
    {
        CheckOrder(Render(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }).Source,
                "response.SuccessBody.invalid_json", "response.SuccessBody.expected_number",
                "FValIOJsonSerializer::TryGetInt32(JsonValue, JsonValueInteger)",
                "response.SuccessBody.invalid_integer", "response.SuccessBody.conversion");
        Render(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary }).Source.Should()
            .Contain("Out.SuccessBody = Response.BodyBytes;").And.NotContain("response.SuccessBody.invalid_json");
        Render(Record, "HEAD").Source.Should().NotContain("Response.GetBodyAs").And.NotContain("Response.BodyBytes")
            .And.NotContain("JsonObjectToStruct").And.NotContain("MarkDeserializationError").And.NotContain("ValIO::RejectResponse");
    }

    /// <summary>Checks that int64 bounds use the parsed integer without passing it through double precision.</summary>
    [Test]
    public void LongBoundsUseTheParsedInteger()
    {
        var number = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long };
        var source = Render(number.WithConstraints(new() { Min = 9007199254740993m })).Source;
        CheckOrder(source, "Response.GetBodyAsJsonValue()", "FValIOJsonSerializer::TryGetInt64(JsonValue, JsonValueInteger)",
            "JsonValueInteger < 9007199254740993", "response.SuccessBody.minimum",
            "FValIOJsonSerializer::JsonValueToProperty", "Out.SuccessBody = MoveTemp(DecodedBody);");
    }

    /// <summary>Requires a body failure to return through the plugin's typed response adapter.</summary>
    /// <param name="diagnostic">The relative field path and failed check.</param>
    /// <returns>The complete return statement for the success body.</returns>
    private static string RejectBody(string diagnostic) =>
        $"return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.{diagnostic}\"));";

    /// <summary>Checks that earlier failure branches precede dependent reads and final assignments.</summary>
    /// <param name="source">The generated endpoint implementation.</param>
    /// <param name="parts">The fragments in their required order.</param>
    private static void CheckOrder(string source, params string[] parts)
    {
        var position = 0;
        foreach (var part in parts)
        {
            var found = source.IndexOf(part, position, StringComparison.Ordinal);
            found.Should().BeGreaterThanOrEqualTo(position, "the next fragment should be {0}", part);
            position = found + part.Length;
        }
    }

    /// <summary>Renders an operation with grouped arguments, a request body and multiple response schemas.</summary>
    /// <param name="success">The type of the successful response body.</param>
    /// <param name="verb">The operation verb for bodyless response checks.</param>
    /// <returns>The reflected result header and operation source.</returns>
    private static (string Header, string Source) Render(IrType success, string verb = "POST")
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var integer = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer };
        var detail = new IrModelReference { ModelName = "Detail" };
        var operation = new IrOperation
        {
            MethodName = "Save", Path = "/records/{id}", HttpMethod = verb,
            PathParameters = [new() { Name = "id", Type = integer, IsRequired = true, Constraints = new() { Min = 1, Max = 100 } }],
            QueryParameters = [new()
            {
                Name = "score", OriginalName = "search.score", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number },
                IsRequired = true, Constraints = new() { ExclusiveMin = 0.25m, ExclusiveMax = 9.75m }
            }],
            HeaderParameters = [new() { Name = "trace", OriginalName = "X-Trace", Type = text, IsRequired = true }],
            RequestBody = new() { Type = Record, IsRequired = true, ContentType = "application/json" },
            Responses = [
                new() { StatusCode = "200", Type = success }, new() { StatusCode = "204" },
                new() { StatusCode = "default", Type = detail }, new() { StatusCode = "4XX", Type = detail },
                new() { StatusCode = "404", Type = detail }
            ]
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        var document = new IrDocument
        {
            Metadata = new(), Enums = [], Clients = [client],
            Models = [
                new() { Name = "Detail", Properties = [
                    new() { Name = "Code", OriginalName = "code", Type = text, IsRequired = true, Constraints = new() { MaxLength = 12 } }
                ] },
                new() { Name = "Record", Properties = [
                    new() { Name = "Title", OriginalName = "title", Type = text, IsRequired = true,
                        Constraints = new() { MinLength = 2, MaxLength = 40 } },
                    new() { Name = "Count", OriginalName = "count", Type = new IrNullableType { InnerType = integer }, IsRequired = true },
                    new() { Name = "Note", OriginalName = "note", Type = text, IsRequired = false },
                    new() { Name = "Detail", OriginalName = "detail", Type = detail, IsRequired = true },
                    new() { Name = "Details", OriginalName = "details", IsRequired = false, Type = new IrArrayType { ElementType = detail } },
                    new() { Name = "Limits", OriginalName = "limits", IsRequired = false, Type = new IrDictionaryType
                    {
                        KeyType = text, ValueType = integer.WithConstraints(new() { Min = 1 })
                    } }
                ] }
            ],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = ["Detail", "Record"] }
        };
        var context = new IrDocumentContext(document);
        var naming = new UENamingConvention();
        var mapper = new UETypeMapper(naming, context);
        var options = new CppGenerationOptions();
        var result = new UEResultAstBuilder(mapper, naming, options, context);
        var api = new UEApiAstBuilder(mapper, naming, options, result, context);
        var renderer = new CppAstRenderer();
        return (renderer.Render(result.Build(operation, client.Name)), renderer.Render(api.BuildEndpoint(client, operation).Source));
    }
}
