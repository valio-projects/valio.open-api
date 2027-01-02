using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Nodes;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;
using static ValIO.Generators.Cpp.Tests.Builders.UEClientLifecycleTests;

namespace ValIO.Generators.Cpp.Tests.Builders;

/// <summary>Exercises the generated parser across status, media, header and payload boundaries.</summary>
[TestFixture]
public sealed class UEClientResultTests
{
    /// <summary>A byte string whose wire representation depends on the selected HTTP media type.</summary>
    private static readonly IrPrimitiveType Bytes = new() { PrimitiveKind = IrPrimitiveKind.ByteArray, Format = "byte" };

    /// <summary>Checks single representation contracts once per media group, including explicit profiles.</summary>
    [Test]
    public void SingleRepresentationRejectsConflictingTypesBeforeAnyBodyIsRead()
    {
        const string profile = "application/json; profile=full";
        var (_, _, parse, _) = Render([
            new() { StatusCode = "200", Type = Bytes, ContentTypes = [profile] },
            new() { StatusCode = "409", Type = Bytes, ContentTypes = [profile] },
            new() { StatusCode = "204" },
            new() { StatusCode = "default", Type = Bytes, ContentTypes = ["application/octet-stream"] }
        ]);

        parse.Should().Contain("Response.MatchesContentType(TEXT(\"application/json; profile=full\"), true)", Exactly.Once())
            .And.Contain("Response.MatchesContentType(TEXT(\"application/octet-stream\"), true)", Exactly.Once());
        InOrder(parse, "if (bIsResponseSuccess || bHasHttpError)", "Response.StatusCode == 200 || Response.StatusCode == 409",
            "response.header.Content-Type.unsupported_media_type", "if (bIsResponseSuccess)", "Response.GetBodyAsJsonValue()");
    }

    /// <summary>Checks that JSON media under text/* use the JSON codec in both directions, including header content.</summary>
    /// <param name="media">The exact declared media type with its original casing and parameters.</param>
    [TestCase("text/json; charset=utf-8")]
    [TestCase("Text/Vnd.Payload+JSON")]
    public void TextJsonMediaKeepJsonQuotingAndCheckBase64BeforePublishing(string media)
    {
        var (parameters, result, parse, source) = Render([
            new()
            {
                StatusCode = "200", Type = Bytes, ContentTypes = [media],
                Headers = [new() { Name = "X-Digest", Type = Bytes, IsRequired = true, ContentType = media }]
            }
        ], new() { Type = Bytes, ContentType = media, IsRequired = true });
        parameters.Should().Contain("FString Body;");
        result.Should().Contain("FString SuccessBody;");
        InOrder(source, "FValIOJsonSerializer::IsBase64(Params.Body)", "request.body.invalid_base64",
            "SetJsonBodyFromProperty(FindFProperty<FProperty>(Params.StaticStruct(), TEXT(\"Body\")), &Params.Body)",
            $"SetContentType(TEXT(\"{media}\"))", "::SendWithRequestId(", "RequestBuilder = Build(Params);",
            "Client->Send(Request)", "ResponseFuture.Next(&Parse)");
        InOrder(parse, "Out.Response = Response;", "Out.ValidationError = Response.ValidationError;",
            "const bool bIsResponseSuccess = Response.IsSuccess();",
            "ValuesHeaderXDigest = Response.GetHeaderValues(TEXT(\"X-Digest\"))",
            "response.header.X-Digest.repeated", "FValIOJsonValue::TryParse(ValuesHeaderXDigest[0], ParsedHeader)",
            "response.header.X-Digest.invalid_json", "response.header.X-Digest.expected_string",
            "FValIOJsonSerializer::IsBase64(HeaderValue->AsString())", "response.header.X-Digest.invalid_base64",
            "if (bIsResponseSuccess)", "Response.GetBodyAsJsonValue()", "response.SuccessBody.invalid_json",
            "response.SuccessBody.expected_string", "FValIOJsonSerializer::IsBase64(JsonValue->AsString())",
            "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.invalid_base64\"));",
            "JsonValueToProperty(JsonValue, BodyProperty, &DecodedBody)", "Out.SuccessBody = MoveTemp(DecodedBody);");
        source.Should().NotContain("SetPlainTextBody").And.NotContain("SetBinaryBody")
            .And.NotContain("Response.GetBodyAsString()").And.NotContain("Out.SuccessBody = Response.BodyBytes;");
    }

    /// <summary>Verifies that a partial transport status cannot trigger HTTP payload decoding or overwrite the raw error.</summary>
    [Test]
    public void ExactRangeAndDefaultDecodersRunOnlyForCompletedResponses()
    {
        var (_, result, parse, _) = Render([
            new() { StatusCode = "204" },
            new() { StatusCode = "2XX", Type = Bytes, ContentTypes = ["application/json"] },
            new() { StatusCode = "409", Type = Bytes, ContentTypes = ["application/problem+json"],
                Headers = [new() { Name = "X-Conflict", IsRequired = true }] },
            new() { StatusCode = "4XX", Type = Bytes, ContentTypes = ["application/octet-stream"] },
            new() { StatusCode = "default", ContentTypes = ["application/json", "application/problem+json"],
                MediaTypes = [new() { Name = "application/json" }, new() { Name = "application/problem+json" }] }
        ]);
        result.Should().Contain("FString SuccessBody;").And.Contain("FString Body409;")
            .And.Contain("TArray<uint8> Body4XX;").And.Contain("FString BodyDefault;")
            .And.Contain("bool IsSuccess() const { return Response.IsSuccess(); }");
        InOrder(parse, "Out.StatusCode = Response.StatusCode;", "Out.Response = Response;",
            "const bool bIsResponseSuccess = Response.IsSuccess();",
            "const bool bHasHttpError = Response.GetErrorType() == EValIOErrorType::HttpError;",
            "if (bIsResponseSuccess || bHasHttpError)", "if (Response.StatusCode == 409)",
            "return ValIO::RejectResponse(Out, TEXT(\"response.header.X-Conflict.missing\"));",
            "if (bIsResponseSuccess)", "if (Response.StatusCode == 204)", "return Out;",
            "if (Response.StatusCode / 100 == 2)", "response.SuccessBody.invalid_base64", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "if (bHasHttpError)", "if (Response.StatusCode == 409)", "response.Body409.invalid_json",
            "return ValIO::RejectResponse(Out, TEXT(\"response.Body409.invalid_base64\"));",
            "Out.Body409 = MoveTemp(DecodedBody);",
            "if (Response.StatusCode / 100 == 4)", "Out.Body4XX = Response.BodyBytes;",
            "Out.BodyDefault = Response.GetBodyAsString();");
        parse.Should().Contain("Out.Response = ", Exactly.Once()).And.NotContain("LocalFailure(")
            .And.Contain("Response.GetErrorType()", Exactly.Once()).And.NotContain("if (Response.StatusCode >= 300)")
            .And.NotContain("response.BodyDefault.incompatible_media_type").And.NotContain("response.Body4XX.invalid_base64")
            .And.NotContain("response.unexpected_status");
    }

    /// <summary>Checks that a declared bodyless status still validates its own response headers.</summary>
    /// <param name="status">The exact status for which HTTP forbids content.</param>
    [TestCase("204")]
    [TestCase("205")]
    [TestCase("304")]
    public void BodylessExactStatusHonorsHeaderContractWithoutReadingContent(string status)
    {
        var (_, result, parse, _) = Render([new()
        {
            StatusCode = status, Type = Bytes, ContentTypes = ["application/json"],
            Headers = [new() { Name = "X-Required", IsRequired = true }],
        }]);

        var outcome = status == "304" ? "bHasHttpError" : "bIsResponseSuccess";
        result.Should().NotContain(" SuccessBody;").And.NotContain($" Body{status};");
        InOrder(parse, "if (bIsResponseSuccess || bHasHttpError)", $"if (Response.StatusCode == {status})",
            "response.header.X-Required.missing", $"if ({outcome})", $"if (Response.StatusCode == {status})", "return Out;");
        parse.Should().NotContain("Response.MatchesContentType(").And.NotContain("Response.GetBodyAsJsonValue()");
    }

    /// <summary>Ensures an unreachable exact payload cannot choose the reflected success type for a range.</summary>
    /// <param name="status">A successful status forbidding a response body.</param>
    [TestCase("204")]
    [TestCase("205")]
    public void BodylessPayloadDoesNotDisplaceTheRangeSuccessField(string status)
    {
        var (_, result, parse, _) = Render([
            new()
            {
                StatusCode = status, Type = Bytes, ContentTypes = ["application/json", "application/octet-stream"],
                MediaTypes = [new() { Name = "application/json", Type = Bytes }, new() { Name = "application/octet-stream", Type = Bytes }]
            },
            new() { StatusCode = "2XX", Type = Bytes, ContentTypes = ["application/octet-stream"] },
            new() { StatusCode = "default", Type = Bytes, ContentTypes = ["application/json"] }
        ]);

        result.Should().Contain("TArray<uint8> SuccessBody;").And.Contain("FString BodyDefault;")
            .And.NotContain($" Body{status}").And.NotContain(" Body2XX");
        InOrder(parse, "if (bIsResponseSuccess)", $"if (Response.StatusCode == {status})", "return Out;",
            "if (Response.StatusCode / 100 == 2)", "Out.SuccessBody = Response.BodyBytes;", "return Out;",
            "if (bHasHttpError)", "response.BodyDefault.invalid_json", "Out.BodyDefault = MoveTemp(DecodedBody);");
        parse.Should().Contain("Out.BodyDefault = ", Exactly.Once()).And.NotContain("response.unexpected_status");
    }

    /// <summary>Confirms an empty success range cannot mask an exact JSON payload or borrow a default error schema.</summary>
    [Test]
    public void EmptyRangeDoesNotConsumeTheExactPayloadOrTheDefaultError()
    {
        var (_, result, parse, _) = Render([
            new() { StatusCode = "2XX" },
            new() { StatusCode = "205", Type = Bytes, ContentTypes = ["application/octet-stream"] },
            new() { StatusCode = "200", Type = Bytes, ContentTypes = ["application/json"] },
            new() { StatusCode = "default", Type = Bytes, ContentTypes = ["application/octet-stream"] }
        ]);
        result.Should().Contain("FString SuccessBody;").And.Contain("TArray<uint8> BodyDefault;")
            .And.NotContain(" Body205;").And.NotContain(" Body2XX;");
        InOrder(parse, "if (bIsResponseSuccess)", "if (Response.StatusCode == 200)", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "return Out;", "if (Response.StatusCode == 205)", "return Out;", "if (Response.StatusCode / 100 == 2)", "return Out;",
            "if (bHasHttpError)", "Out.BodyDefault = Response.BodyBytes;");
        parse.Should().Contain("Out.BodyDefault = ", Exactly.Once()).And.NotContain("response.unexpected_status");
    }

    /// <summary>Checks that a status range or default tests whether the matched status permits content.</summary>
    /// <param name="selector">A declaration that includes both body-bearing and bodyless statuses.</param>
    /// <param name="outcome">The completed exchange branch that uses the declaration.</param>
    /// <param name="field">The reflected result field for the selected body.</param>
    [TestCase("2XX", "bIsResponseSuccess", "SuccessBody")]
    [TestCase("3xx", "bHasHttpError", "Body3xx")]
    [TestCase("default", "bHasHttpError", "BodyDefault")]
    public void BroadStatusSelectsTheContractBeforeTestingForContent(string selector, string outcome, string field)
    {
        var (_, _, parse, _) = Render([new()
        {
            StatusCode = selector, Type = Bytes, ContentTypes = ["application/json"],
            Headers = [new() { Name = "X-Required", IsRequired = true }],
        }]);

        InOrder(parse, "response.header.X-Required.missing", "FValIOResponse::StatusAllowsBody(Response.StatusCode)",
            "Response.MatchesContentType(TEXT(\"application/json\"), true)", $"if ({outcome})",
            "if (!FValIOResponse::StatusAllowsBody(Response.StatusCode))", "return Out;", $"Out.{field} = MoveTemp(DecodedBody);");
    }

    /// <summary>Keeps the body predicate mandatory for every status sharing one media validation.</summary>
    [Test]
    public void SharedContentTypeValidationKeepsStatusAlternativesGrouped()
    {
        var (_, _, parse, _) = Render([
            new() { StatusCode = "2XX", Type = Bytes, ContentTypes = ["application/json"] },
            new() { StatusCode = "4XX", Type = Bytes, ContentTypes = ["application/json"] },
        ]);

        InOrder(parse, "if ((Response.StatusCode / 100 == 2 || Response.StatusCode / 100 == 4) && " +
            "FValIOResponse::StatusAllowsBody(Response.StatusCode))", "Response.MatchesContentType(TEXT(\"application/json\"), true)");
    }

    /// <summary>Checks that HTTP's body rules never accept an undocumented successful status.</summary>
    [Test]
    public void UndeclaredBodylessSuccessStillFailsStatusValidation()
    {
        var (_, _, parse, _) = Render([new() { StatusCode = "200", Type = Bytes, ContentTypes = ["application/json"] }]);

        InOrder(parse, "if (bIsResponseSuccess)", "if (Response.StatusCode == 200)", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "return ValIO::RejectResponse(Out, TEXT(\"response.unexpected_status\"));");
        parse.Should().NotContain("StatusAllowsBody(");
    }

    /// <summary>Checks that HEAD validates status and headers without dispatching a content decoder.</summary>
    [Test]
    public void HeadIgnoresRepresentationsButRetainsStatusAndHeaderChecks()
    {
        var (_, result, parse, _) = Render([new()
        {
            StatusCode = "200", Type = Bytes, ContentTypes = ["application/json"],
            Headers = [new() { Name = "X-Required", IsRequired = true }],
        }, new() { StatusCode = "409", Type = Bytes, ContentTypes = ["application/octet-stream"] }], httpMethod: "HEAD");

        result.Should().NotContain(" SuccessBody;").And.NotContain(" Body409;");
        InOrder(parse, "response.header.X-Required.missing", "if (bIsResponseSuccess)", "if (Response.StatusCode == 200)",
            "return Out;", "return ValIO::RejectResponse(Out, TEXT(\"response.unexpected_status\"));");
        parse.Should().NotContain("Response.MatchesContentType(").And.NotContain("Response.GetBodyAsJsonValue()");
    }

    /// <summary>Rejects malformed selectors before either header or body predicates are built.</summary>
    /// <param name="selector">The invalid response key supplied by the IR.</param>
    [TestCase("20")]
    [TestCase("600")]
    [TestCase("2XY")]
    [TestCase("ZXX")]
    public void InvalidStatusSelectorFailsBeforeHeaderAndBodyGeneration(string selector)
    {
        Action render = () => Render([new() { StatusCode = selector, Type = Bytes, ContentTypes = ["application/json"] }]);

        render.Should().Throw<NotSupportedException>().WithMessage("Unreal response declaration 1 needs an exact HTTP status*");
    }

    /// <summary>Rejects equivalent status ranges that would produce duplicate checks and reflected fields.</summary>
    [Test]
    public void EquivalentStatusRangesCannotBeDeclaredTwice()
    {
        Action render = () => Render([new() { StatusCode = "4XX", Type = Bytes }, new() { StatusCode = "4xx", Type = Bytes }]);

        render.Should().Throw<NotSupportedException>().WithMessage("Unreal response declaration 2 duplicates an earlier HTTP status selector.");
    }

    /// <summary>Distinguishes omission from a supplied binary representation with independent reflected storage.</summary>
    /// <param name="optional">Whether the schema allows a missing payload.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void MultipleMediaTypesRespectPresenceAndKeepRawBytesOutOfStringFields(bool optional)
    {
        IrType type = optional ? new IrOptionalType { InnerType = Bytes } : Bytes;
        var (_, result, parse, _) = Render([new()
        {
            StatusCode = "200", Type = type, ContentTypes = ["application/json", "text/json", "application/octet-stream"],
            MediaTypes = [
                new() { Name = "application/json", Type = type },
                new() { Name = "text/json", Type = type },
                new() { Name = "application/octet-stream", Type = type }
            ]
        }]);
        const string binary = "Body200AsApplicationOctetStream";
        const string omitted = "const bool bResponseBodyOmitted = Response.GetContentType().IsEmpty() && Response.BodyBytes.IsEmpty();";
        result.Should().Contain("FString SuccessBody;").And.Contain($"TArray<uint8> {binary};")
            .And.NotContain("Body200AsTextJson");
        if (optional)
        {
            result.Should().Contain("ValIOOptionalPresence_SuccessBody = EValIOFieldPresence::Missing;")
                .And.Contain($"ValIOOptionalPresence_{binary} = EValIOFieldPresence::Missing;")
                .And.Contain("#include \"Serialization/ValIOJsonValue.h\"");
            InOrder(parse, omitted, "if (bResponseBodyOmitted)", "return Out;", "Response.MatchesContentType(");
            InOrder(parse, $"Out.{binary} = Response.BodyBytes;",
                $"Out.ValIOOptionalPresence_{binary} = EValIOFieldPresence::Value;");
        }
        else
        {
            parse.Should().NotContain(omitted);
            result.Should().NotContain("ValIOOptionalPresence_");
        }
        InOrder(parse, "Response.MatchesContentType(TEXT(\"application/json\")", "Response.GetBodyAsJsonValue()",
            "response.SuccessBody.invalid_base64", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "Response.MatchesContentType(TEXT(\"text/json\")", "Response.GetBodyAsJsonValue()",
            "response.SuccessBody.invalid_base64", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "Response.MatchesContentType(TEXT(\"application/octet-stream\")", $"Out.{binary} = Response.BodyBytes;",
            "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.unsupported_media_type\"));");
        parse.Should().NotContain("Out.SuccessBody = Response.BodyBytes;").And.NotContain("Response.GetBodyAsString()")
            .And.NotContain("incompatible_media_type");
    }

    /// <summary>Decodes a typed secondary representation without inventing a field for an untyped successful response.</summary>
    /// <param name="status">An exact success or the fallback used for both successes and HTTP errors.</param>
    /// <param name="field">The status-specific diagnostic path segment.</param>
    [TestCase("200", "Body200")]
    [TestCase("default", "BodyDefault")]
    public void UntypedFirstRepresentationDoesNotSwallowTheTypedAlternative(string status, string field)
    {
        var (_, result, parse, _) = Render([new()
        {
            StatusCode = status, ContentTypes = ["text/plain", "application/json"],
            MediaTypes = [new() { Name = "text/plain" }, new() { Name = "application/json", Type = Bytes }]
        }]);
        const string plain = "Response.MatchesContentType(TEXT(\"text/plain\"))";
        const string json = "Response.MatchesContentType(TEXT(\"application/json\"))";
        var typed = field + "AsApplicationJson";
        var invalid = $"return ValIO::RejectResponse(Out, TEXT(\"response.{typed}.invalid_base64\"));";
        var lookup = $"FindFProperty<FProperty>(Out.StaticStruct(), TEXT(\"{typed}\"))";
        var publish = $"Out.{typed} = MoveTemp(DecodedBody);";
        var unsupported = $"return ValIO::RejectResponse(Out, TEXT(\"response.{field}.unsupported_media_type\"));";
        result.Should().NotContain(" SuccessBody;").And.NotContain(" Body200;").And.Contain($"FString {typed};", Exactly.Once());
        parse.Should().NotContain("Out.SuccessBody").And.NotContain("Out.Body200 = ").And.NotContain("incompatible_media_type");
        InOrder(parse, "if (bIsResponseSuccess)", plain, "return Out;", json,
            invalid, lookup, "JsonValueToProperty(JsonValue, BodyProperty, &DecodedBody)", publish, unsupported);
        if (status == "default")
        {
            result.Should().Contain("FString BodyDefault;");
            InOrder(parse, unsupported, "if (bHasHttpError)", plain,
                "Out.BodyDefault = Response.GetBodyAsString();", json, invalid, lookup,
                "JsonValueToProperty(JsonValue, BodyProperty, &DecodedBody)", publish, unsupported);
            parse.Should().Contain("Out.BodyDefault = ", Exactly.Once()).And.NotContain("response.unexpected_status");
        }
        else
        {
            InOrder(parse, "if (Response.StatusCode == 200)", plain, unsupported,
                "return ValIO::RejectResponse(Out, TEXT(\"response.unexpected_status\"));");
            parse.Should().NotContain("Response.GetBodyAsString()");
        }
    }

    /// <summary>Checks that a typed fallback validates both transport outcomes and isolates untyped alternate text.</summary>
    [Test]
    public void TypedDefaultNeverStoresUntypedTextInItsDecodedField()
    {
        var (_, result, parse, _) = Render([
            new() { StatusCode = "204" },
            new()
            {
                StatusCode = "default", Type = Bytes, ContentTypes = ["application/json", "text/plain"],
                MediaTypes = [new() { Name = "application/json", Type = Bytes }, new() { Name = "text/plain" }]
            }
        ]);
        result.Should().Contain("FString BodyDefault;").And.NotContain(" SuccessBody;")
            .And.Contain("FString BodyDefaultAsTextPlain;", Exactly.Once());
        InOrder(parse, "if (bIsResponseSuccess)", "if (Response.StatusCode == 204)", "return Out;",
            "Response.MatchesContentType(", "Out.BodyDefault = MoveTemp(DecodedBody);",
            "if (bHasHttpError)", "Response.MatchesContentType(", "Out.BodyDefault = MoveTemp(DecodedBody);");
        var errorStart = parse.IndexOf("if (bHasHttpError)", StringComparison.Ordinal);
        foreach (var branch in new[] { parse[..errorStart], parse[errorStart..] })
        {
            InOrder(branch, "Response.MatchesContentType(TEXT(\"application/json\")",
                "return ValIO::RejectResponse(Out, TEXT(\"response.BodyDefault.invalid_base64\"));",
                "JsonValueToProperty(JsonValue, BodyProperty, &DecodedBody)", "Out.BodyDefault = MoveTemp(DecodedBody);",
                "Response.MatchesContentType(TEXT(\"text/plain\")",
                "Out.BodyDefaultAsTextPlain = Response.GetBodyAsString();",
                "return ValIO::RejectResponse(Out, TEXT(\"response.BodyDefault.unsupported_media_type\"));");
        }
        parse.Should().NotContain("Out.BodyDefault = Response.GetBodyAsString()").And.NotContain("response.unexpected_status")
            .And.NotContain("incompatible_media_type");
    }

    /// <summary>Checks that a negotiated text error is decoded using the same media classification as the plugin.</summary>
    /// <param name="selector">The error range or fallback reached after a successful range is excluded.</param>
    /// <param name="media">The selected non-JSON representation advertised by the HTTP service.</param>
    /// <param name="field">The reflected text destination for this error representation.</param>
    [TestCase("default", "Application/Problem+XML; charset=utf-8", "BodyDefaultAsApplicationProblemXml")]
    [TestCase("4XX", "application/javascript", "Body4XXAsApplicationJavascript")]
    [TestCase("4XX", "application/x-www-form-urlencoded", "Body4XXAsApplicationXWwwFormUrlencoded")]
    public void AlternateTextErrorsNeverEnterTheJsonDecoder(string selector, string media, string field)
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var (_, result, parse, _) = Render([
            new() { StatusCode = "2XX" },
            new()
            {
                StatusCode = selector, Type = Bytes, ContentTypes = ["application/octet-stream", media],
                MediaTypes = [new() { Name = "application/octet-stream", Type = Bytes }, new() { Name = media, Type = text }]
            }
        ]);

        result.Should().Contain($"FString {field};");
        InOrder(parse, "if (bIsResponseSuccess)", "if (Response.StatusCode / 100 == 2)", "return Out;",
            "if (bHasHttpError)", $"Response.MatchesContentType(TEXT(\"{media}\"))",
            "!Response.BodyBytes.IsEmpty() && !Response.IsTextBody()", $"response.{field}.invalid_text",
            "Response.GetBodyAsString()", $"Out.{field} = MoveTemp(DecodedText);");
        parse.Should().NotContain("GetBodyAsJson").And.NotContain(".invalid_json")
            .And.Contain("Response.GetBodyAsString()", Exactly.Once()).And.Contain(".unsupported_media_type");
    }

    /// <summary>Routes JSON objects, raw files and text to distinct reflected fields even when the file is declared first.</summary>
    /// <param name="binaryFirst">Whether the file occupies the existing success field.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void JsonObjectBinaryAndTextKeepTheirOwnDecodersAndIncludes(bool binaryFirst)
    {
        var text = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var model = new IrModel
        {
            Name = "RecordDto", OriginalName = "Record",
            Properties = [new() { Name = "Title", OriginalName = "title", Type = text, IsRequired = true }]
        };
        var json = new IrResponseMediaType
        {
            Name = "Application/JSON; charset=utf-8",
            Type = new IrModelReference { ModelName = model.Name, OriginalModelName = model.OriginalName }
        };
        var binary = new IrResponseMediaType
        {
            Name = "application/octet-stream", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary }
        };
        var plain = new IrResponseMediaType { Name = "text/plain", Type = text };
        IrResponseMediaType[] media = binaryFirst ? [binary, json, plain] : [json, binary, plain];
        var (_, result, parse, _) = Render([new()
        {
            StatusCode = "200", Type = media[0].Type, MediaTypes = media, ContentTypes = media.Select(item => item.Name).ToArray()
        }], models: [model]);
        var dto = binaryFirst ? "Body200AsApplicationJson" : "SuccessBody";
        var file = binaryFirst ? "SuccessBody" : "Body200AsApplicationOctetStream";
        InOrder(result, "#include \"../../Models/Record.h\"", "#include \"TransferResult.generated.h\"",
            "UPROPERTY(BlueprintReadOnly", "FString Body200AsTextPlain;");
        result.Should().Contain($"FRecordDto {dto};").And.Contain($"TArray<uint8> {file};")
            .And.Contain("UPROPERTY(BlueprintReadOnly", Exactly.Times(6)).And.NotContain("Models/RecordDto.h");
        InOrder(parse, "Response.MatchesContentType(TEXT(\"Application/JSON; charset=utf-8\"))",
            "Response.GetBodyAsJson()", $"response.{dto}.title.missing",
            "JsonObjectToStruct(JsonObject, FRecordDto::StaticStruct(), &DecodedBody)",
            $"response.{dto}.conversion", $"Out.{dto} = MoveTemp(DecodedBody);");
        InOrder(parse, "Response.MatchesContentType(TEXT(\"application/octet-stream\")", $"Out.{file} = Response.BodyBytes;");
        InOrder(parse, "Response.MatchesContentType(TEXT(\"text/plain\")", "response.Body200AsTextPlain.invalid_text",
            "Response.GetBodyAsString()", "Out.Body200AsTextPlain = MoveTemp(DecodedText);",
            "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.unsupported_media_type\"));");
        parse.Should().NotContain($"Out.{dto} = Response.BodyBytes;").And.NotContain($"Out.{file} = MoveTemp(DecodedBody);")
            .And.NotContain("incompatible_media_type");
    }

    /// <summary>Resolves MIME identifier collisions independently of declaration order and status.</summary>
    /// <param name="dotFirst">Whether the dotted vendor name precedes its hyphenated counterpart.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void CollidingMediaNamesRetainTheirStatusAndStorageWhenReordered(bool dotFirst)
    {
        var raw = new IrResponseMediaType { Name = "application/octet-stream", Type = Bytes };
        var dotted = new IrResponseMediaType { Name = "application/vnd.foo+json", Type = Bytes };
        var hyphenated = new IrResponseMediaType
        {
            Name = "application/vnd-foo+json", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }
        };
        IrResponseMediaType[] media = dotFirst ? [raw, dotted, hyphenated] : [raw, hyphenated, dotted];
        var range = new IrResponse
        {
            StatusCode = "2XX", Type = raw.Type, MediaTypes = media, ContentTypes = media.Select(item => item.Name).ToArray()
        };
        var (_, result, parse, _) = Render([range, new IrResponse(range) { StatusCode = "409" }]);
        result.Should().Contain("TArray<uint8> SuccessBody;").And.Contain("TArray<uint8> Body409;");
        foreach (var status in new[] { "2XX", "409" })
        {
            var number = $"Body{status}AsApplicationVndFooJson";
            var digest = number + "_2";
            result.Should().Contain($"int32 {number} = 0;", Exactly.Once()).And.Contain($"FString {digest};", Exactly.Once());
            InOrder(parse, "Response.MatchesContentType(TEXT(\"application/vnd-foo+json\")", $"response.{number}.expected_number",
                $"FindFProperty<FProperty>(Out.StaticStruct(), TEXT(\"{number}\"))", $"Out.{number} = MoveTemp(DecodedBody);");
            InOrder(parse, "Response.MatchesContentType(TEXT(\"application/vnd.foo+json\")", $"response.{digest}.invalid_base64",
                $"FindFProperty<FProperty>(Out.StaticStruct(), TEXT(\"{digest}\"))", $"Out.{digest} = MoveTemp(DecodedBody);");
        }
        parse.Should().NotContain("incompatible_media_type").And.Contain(".unsupported_media_type", Exactly.Times(2));
    }

    /// <summary>Keeps JSON byte aliases in one result field across exact and range statuses while isolating raw downloads.</summary>
    [Test]
    public void EquivalentByteFormatsShareTheSuccessFieldOnlyForJson()
    {
        var named = new IrPrimitiveType(Bytes) { Format = "byte-array" };
        var brackets = new IrPrimitiveType(Bytes) { Format = "byte[]" };
        var (_, result, parse, _) = Render([
            new() { StatusCode = "200", Type = Bytes, ContentTypes = ["application/json"] },
            new() { StatusCode = "201", Type = named, ContentTypes = ["application/vnd.record+json"] },
            new() { StatusCode = "202", Type = brackets, ContentTypes = ["application/octet-stream"] },
            new() { StatusCode = "2XX", Type = brackets, ContentTypes = ["text/json"] }
        ]);
        result.Should().Contain("FString SuccessBody;", Exactly.Once()).And.Contain("TArray<uint8> Body202;")
            .And.NotContain("Body201").And.NotContain("Body2XX");
        InOrder(parse, "if (Response.StatusCode == 202)", "Out.Body202 = Response.BodyBytes;",
            "if (Response.StatusCode == 201)", "response.SuccessBody.invalid_base64", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "if (Response.StatusCode == 200)", "response.SuccessBody.invalid_base64", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "if (Response.StatusCode / 100 == 2)", "response.SuccessBody.invalid_base64", "Out.SuccessBody = MoveTemp(DecodedBody);");
        parse.Should().Contain("FValIOJsonSerializer::IsBase64(JsonValue->AsString())", Exactly.Times(3))
            .And.NotContain("Out.SuccessBody = Response.BodyBytes;").And.NotContain("response.Body202.invalid_base64")
            .And.NotContain("Out.Body201").And.NotContain("Out.Body2XX");
    }

    /// <summary>Verifies compatible byte formats through response wrappers and collection elements in negotiated JSON.</summary>
    /// <param name="suffix">The diagnostic path from the root payload to a byte string.</param>
    /// <param name="storage">The expected reflected storage without presence metadata.</param>
    [TestCase("", "FString")]
    [TestCase("[]", "TArray<FString>")]
    [TestCase("{}", "TMap<FString, FString>")]
    public void JsonByteAliasesPreservePresenceAndValidateEverySelectedRepresentation(string suffix, string storage)
    {
        var primary = WrappedBytes("byte", suffix);
        var (_, result, parse, _) = Render([new()
        {
            StatusCode = "200", Type = primary, ContentTypes = ["application/json", "text/json", "application/vnd.record+json"],
            MediaTypes = [
                new() { Name = "application/json", Type = primary },
                new() { Name = "text/json", Type = WrappedBytes("byte-array", suffix) },
                new() { Name = "application/vnd.record+json", Type = WrappedBytes("byte[]", suffix) }
            ]
        }]);
        result.Should().Contain($"{storage} SuccessBody;")
            .And.Contain("ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Missing;");
        parse.Should().NotContain("incompatible_media_type").And.Contain("FValIOJsonSerializer::IsBase64(", Exactly.Times(3))
            .And.Contain("Out.SuccessBody = MoveTemp(DecodedBody);", Exactly.Times(3));
        var expected = new List<string>();
        foreach (var media in new[] { "application/json", "text/json", "application/vnd.record+json" })
        {
            expected.AddRange([
                $"Response.MatchesContentType(TEXT(\"{media}\")", "Response.GetBodyAsJsonValue()",
                "Out.ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Null;", "return Out;",
                $"response.SuccessBody{suffix}.expected_string", "FValIOJsonSerializer::IsBase64(",
                $"return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody{suffix}.invalid_base64\"));",
                "JsonValueToProperty(JsonValue, BodyProperty, &DecodedBody)", "Out.SuccessBody = MoveTemp(DecodedBody);",
                "Out.ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Value;"
            ]);
        }
        InOrder(parse, expected.ToArray());
    }

    /// <summary>Creates an optional and nullable JSON payload for one spelling of the byte format.</summary>
    /// <param name="format">The original format supplied by the contract reader.</param>
    /// <param name="suffix">An empty string for a scalar, square brackets for an array or braces for a dictionary.</param>
    /// <returns>A wrapped schema with one byte string at the specified depth.</returns>
    private static IrOptionalType WrappedBytes(string format, string suffix)
    {
        var bytes = new IrPrimitiveType(Bytes) { Format = format };
        IrType type = suffix switch
        {
            "[]" => new IrArrayType { ElementType = bytes },
            "{}" => new IrDictionaryType { KeyType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String }, ValueType = bytes },
            _ => bytes
        };
        return new IrOptionalType { InnerType = new IrNullableType { InnerType = type } };
    }

    /// <summary>Specific profiles must win over the generic media type and its wildcards.</summary>
    [Test]
    public void NegotiatedContentChecksProfilesBeforeUnqualifiedRepresentations()
    {
        var binary = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary };
        var media = new[] { "*/*", "application/*", "application/json", "application/json; profile=full", "application/json; profile=lite" };
        var (_, _, parse, _) = Render([new()
        {
            StatusCode = "200", Type = binary, ContentTypes = media,
            MediaTypes = media.Select((value, index) => new IrResponseMediaType
                { Name = value, Type = index < 2 ? binary : Bytes }).ToArray()
        }]);
        InOrder(parse, "Response.MatchesContentType(TEXT(\"application/json; profile=full\"))",
            "Response.MatchesContentType(TEXT(\"application/json; profile=lite\"))",
            "Response.MatchesContentType(TEXT(\"application/json\"))",
            "Response.MatchesContentType(TEXT(\"application/*\"))",
            "Response.MatchesContentType(TEXT(\"*/*\"))", "response.SuccessBody.unsupported_media_type");
        parse.Should().NotContain(".Split(").And.Contain("Response.MatchesContentType(", Exactly.Times(5));
    }

    /// <summary>Verifies shared model parsing is module-scoped and local constraints stay local.</summary>
    [Test]
    public void DistinctEndpointsShareOnlyTheUnconstrainedDtoDecoder()
    {
        var model = new IrModel
        {
            Name = "RecordDto", OriginalName = "WireRecord",
            Properties = [new() { Name = "Title", OriginalName = "title", Type = new IrPrimitiveType
                { PrimitiveKind = IrPrimitiveKind.String }, IsRequired = true }]
        };
        var reference = new IrModelReference { ModelName = model.Name, OriginalModelName = model.OriginalName };
        string[] names = ["List", "Save", "Restricted"];
        var operations = names.Select(name => new IrOperation
        {
            MethodName = name, Path = "/" + name, HttpMethod = "GET",
            PathParameters = [], QueryParameters = [], HeaderParameters = [],
            Responses = [new() { StatusCode = "200", ContentTypes = ["application/json"],
                Type = name == "Restricted" ? reference.WithConstraints(new() { MinProperties = 1 }) : reference }]
        }).ToArray();
        var client = new IrClient { Name = "Catalog", Operations = operations };
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = [model], Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [model.Name] }
        });
        var builder = new CppAstBuilder(new CppGenerationOptions { ModuleApiMacro = "BOOK_API" }, context);
        var files = builder.BuildRules();
        var renderer = new CppAstRenderer();
        var implementation = renderer.Render(files["Private/Rules/BOOKRulesDecoders.cpp"]);
        implementation.Should().Contain("Models/WireRecord.h").And.Contain("BOOKRulesDecodeRecordDto(", Exactly.Once())
            .And.Contain("FRecordDto::StaticStruct()", Exactly.Once()).And.Contain("const bool bJsonObjectConverted =")
            .And.Contain("return TEXT(\".title.missing\");");
        renderer.Render(files["Private/Rules/BOOKRulesDecoders.h"]).Should().Contain("struct FRecordDto;")
            .And.Contain("const FValIOResponse& Response, FRecordDto& Destination);").And.NotContain("UFUNCTION(");
        foreach (var operation in operations.Take(2))
        {
            var source = renderer.Render(builder.BuildEndpointFiles(client, operation).Source);
            source.Should().Contain("Rules/BOOKRulesDecoders.h").And.NotContain("JsonObjectToStruct(")
                .And.Contain("BOOKRulesDecodeRecordDto(Response, Out.SuccessBody);")
                .And.Contain("return ValIO::FinishDecode(Out, TEXT(\"response.SuccessBody\"), DecodeError);");
        }
        renderer.Render(builder.BuildEndpointFiles(client, operations[2]).Source).Should()
            .NotContain("BOOKRulesDecodeRecordDto(").And.Contain("FRecordDto::StaticStruct()");
    }

    /// <summary>Builds one operation through the shared projection and isolates the parser from request and Blueprint helpers.</summary>
    /// <param name="responses">The ordered declarations for exact codes, status ranges and fallback.</param>
    /// <param name="body">The optional request contract for symmetric codec checks.</param>
    /// <param name="models">The DTO declarations referenced by the response representations.</param>
    /// <param name="httpMethod">An explicit HTTP method for responses whose body rules depend on it.</param>
    /// <returns>The reflected input and output headers, the parser and the entire endpoint source.</returns>
    /// <exception cref="InvalidOperationException">The operation does not define exactly one parser.</exception>
    private static (string Parameters, string Result, string Parse, string Source) Render(
        IReadOnlyList<IrResponse> responses, IrRequestBody? body = null, IReadOnlyList<IrModel>? models = null, string? httpMethod = null)
    {
        var operation = new IrOperation
        {
            MethodName = "Transfer", Path = "/records", HttpMethod = httpMethod ?? (body is null ? "GET" : "POST"),
            PathParameters = [], QueryParameters = [], HeaderParameters = [], RequestBody = body, Responses = responses
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        models ??= [];
        var context = new IrDocumentContext(new IrDocument
        {
            Metadata = new(), Clients = [client], Models = models, Enums = [],
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = models.Select(model => model.Name).ToArray() }
        });
        var builder = new CppAstBuilder(new CppGenerationOptions(), context);
        var source = builder.BuildEndpointFiles(client, operation).Source;
        var parse = source.Children.OfType<CppAsyncFactoryImplementationNode>().Single(method => method.MethodName.Name == "Parse");
        var renderer = new CppAstRenderer();
        return (renderer.Render(builder.BuildParamsHeader(operation, client.Name)),
            renderer.Render(builder.BuildResultHeader(operation, client.Name)), renderer.Render(parse), renderer.Render(source));
    }
}
