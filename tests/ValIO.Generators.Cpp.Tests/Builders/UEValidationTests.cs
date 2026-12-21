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

    /// <summary>Verifies that each request limit returns a completed failure before the transport is called.</summary>
    [Test, SetCulture("ru-RU")]
    public void RequestArgumentsFailIndependentlyBeforeDispatch()
    {
        var (_, source) = Render(Record);
        source.Should().Contain("if (Params.Route.Id < 1)")
            .And.Contain("if (Params.Route.Id > 100)")
            .And.Contain("if (Params.Query.Score <= 0.25)")
            .And.Contain("if (Params.Query.Score >= 9.75)")
            .And.Contain("if (!FMath::IsFinite(Params.Query.Score))")
            .And.Contain("if (Params.Headers.Trace.Contains(TEXT(\"\\r\")))")
            .And.Contain("if (Params.Headers.Trace.Contains(TEXT(\"\\n\")))")
            .And.Contain("RequestBuilder.SetHeader(TEXT(\"X-Trace\"), Params.Headers.Trace)")
            .And.Contain("RequestBuilder.AddQueryParam(TEXT(\"search.score\"), FValIOJsonSerializer::FormatNumber(Params.Query.Score))")
            .And.Contain("if (FValIOJsonSerializer::CountCodePoints(Params.Body.Title) < 2)")
            .And.Contain("if (FValIOJsonSerializer::CountCodePoints(Params.Body.Title) > 40)");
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
            CheckOrder(source, assignment,
                "return MakeFulfilledPromise<FSaveResult>(Invalid).GetFuture();", "Client->Send(Request)");
        }
        CheckOrder(source, "InputError = Validate(Params);", "Invalid.ValidationError = InputError;",
            "RequestBuilder = BuildValidated(Params);", "if (Request.BodyBytes.IsEmpty())",
            "Invalid.ValidationError = TEXT(\"request.body.serialization\");");
    }

    /// <summary>Checks that native builders, Blueprint builders and dispatch share one input validation pass per call.</summary>
    [Test]
    public void StandaloneBuilderCannotBypassARejectedSchema()
    {
        var source = Render(Record).Source;
        source.Should().Contain("Validate(Params)", Exactly.Times(2))
            .And.Contain("Invalid.MarkInvalidRequest();", Exactly.Once());
        CheckOrder(source, "::Build(const FSaveParams& Params)", "if (Validate(Params))",
            "Invalid.MarkInvalidRequest();", "return Invalid;", "return BuildValidated(Params);",
            "::BuildValidated(const FSaveParams& Params)", "RequestBuilder.SetJsonBodyFromStruct",
            "::BuildRequestBuilder(const FSaveParams& Params)", "RequestBuilder = Build(Params);",
            "::SendWithRequestId(", "InputError = Validate(Params);", "if (InputError)",
            "EValIOErrorType::InvalidRequest", "RequestBuilder = BuildValidated(Params);", "Client->Send(Request)");
    }

    /// <summary>Checks presence and type before accessing fields, including nullable and optional members.</summary>
    [Test]
    public void ModelFieldsHaveDistinctChecksAndNoPartialOutput()
    {
        var (_, source) = Render(Record);
        CheckOrder(source, "FSaveResult Out = {};", "Out.Response = Response;", "if (Response.IsSuccess())",
            "Response.StatusCode == 204", "return Out;", "Response.StatusCode == 200",
            "response.SuccessBody.empty", "response.SuccessBody.invalid_json_object",
            "FValIOJsonSerializer::TryGetExactField(JsonObject, TEXT(\"title\"))", "response.SuccessBody.title.missing", "return Out;",
            "response.SuccessBody.title.null", "return Out;", "response.SuccessBody.title.expected_string", "return Out;",
            "response.SuccessBody.title.min_length", "response.SuccessBody.title.max_length",
            "response.SuccessBody.count.missing", "response.SuccessBody.count.invalid_integer",
            "response.SuccessBody.note.expected_string", "response.SuccessBody.detail.code.missing",
            "FValIOJsonSerializer::JsonObjectToStruct", "response.SuccessBody.conversion", "Out.SuccessBody = MoveTemp(DecodedBody);");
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
        CheckOrder(source, "response.SuccessBody.details[].code.max_length", "response.SuccessBody.limits.expected_object",
            "response.SuccessBody.limits{}.invalid_value", "response.SuccessBody.limits{}.expected_number",
            "response.SuccessBody.limits{}.minimum", "return Out;", "FValIOJsonSerializer::JsonObjectToStruct");
        source.Should().Contain("JsonObjectField4ObjectField1 = FValIOJsonSerializer::TryGetExactField(JsonObjectField4Object,")
            .And.Contain("JsonObjectField5ItemObjectField1 = FValIOJsonSerializer::TryGetExactField(JsonObjectField5ItemObject,")
            .And.NotContain("->TryGetField(")
            .And.NotContain("Pair.Key");
    }

    /// <summary>Ensures reflected collections do not instantiate a UStruct-only codec on the array itself.</summary>
    [Test]
    public void ArrayElementsAndErrorResponsesKeepSeparatePaths()
    {
        var (header, source) = Render(new IrArrayType { ElementType = Record });
        header.Should().Contain("Record.h").And.Contain("TArray<FRecord> SuccessBody;");
        CheckOrder(source, "Response.GetBodyAsJsonValue()", "response.SuccessBody.expected_array", "for (const auto& JsonValueItem : JsonValue->AsArray())",
            "response.SuccessBody[].expected_object", "response.SuccessBody[].title.missing",
            "FindFProperty<FProperty>(Out.StaticStruct(), TEXT(\"SuccessBody\"))",
            "FValIOJsonSerializer::JsonValueToProperty(JsonValue, BodyProperty, &DecodedBody)",
            "Out.SuccessBody = MoveTemp(DecodedBody);", "if (Response.StatusCode >= 300)",
            "if (Response.GetErrorType() == EValIOErrorType::HttpError)", "if (Response.StatusCode == 404)",
            "response.Body404.code.missing", "if (Response.StatusCode / 100 == 4)", "response.Body4XX.code.missing",
            "response.BodyDefault.code.missing");
        source.Should().NotContain("GetBodyAs<TArray").And.NotContain("FJsonObjectConverter::JsonValueToUProperty");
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
        Render(Record, "HEAD").Source.Should().NotContain("Response.GetBodyAsJson()").And.NotContain("MarkDeserializationError()");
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
