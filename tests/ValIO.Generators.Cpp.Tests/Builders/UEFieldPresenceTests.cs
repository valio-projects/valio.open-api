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

/// <summary>Checks presence and wire-type validation on both sides of generated Unreal endpoints.</summary>
[TestFixture]
public sealed class UEFieldPresenceTests
{
    /// <summary>A regular string whose empty value is distinct from omission.</summary>
    private static readonly IrPrimitiveType Text = new() { PrimitiveKind = IrPrimitiveKind.String };

    /// <summary>A dynamic value that must preserve its JSON kind and integer tokens.</summary>
    private static readonly IrPrimitiveType Any = new() { PrimitiveKind = IrPrimitiveKind.Any };

    /// <summary>Verifies actual temporal validation before dispatch and before publishing the response.</summary>
    /// <param name="kind">The schema's underlying primitive.</param>
    /// <param name="format">The format used by the wire validator.</param>
    [TestCase(IrPrimitiveKind.Date, "date")]
    [TestCase(IrPrimitiveKind.Time, "time")]
    [TestCase(IrPrimitiveKind.DateTime, "date-time")]
    [TestCase(IrPrimitiveKind.String, "duration")]
    [TestCase(IrPrimitiveKind.String, "time-span")]
    [TestCase(IrPrimitiveKind.String, "timespan")]
    public void TemporalChecksRunBeforeSerializationAndAssignment(IrPrimitiveKind kind, string format)
    {
        var type = new IrPrimitiveType { PrimitiveKind = kind, Format = kind == IrPrimitiveKind.String ? format : null };
        var (parameters, result, source) = Render(type);
        parameters.Should().Contain("FString Body;");
        result.Should().Contain("FString SuccessBody;");
        var suffix = "invalid_" + format.Replace('-', '_');
        source.Should().Contain("#include \"Serialization/ValIOTemporal.h\"")
            .And.Contain($"FValIOTemporal::IsValid(Params.Body, TEXT(\"{format}\"))")
            .And.Contain($"FValIOTemporal::IsValid(JsonValue->AsString(), TEXT(\"{format}\"))");
        InOrder(source, "request.body." + suffix, "InputError = Validate(Params);", "Invalid.MarkInvalidRequest(InputError);",
            "return Invalid;", "RequestBuilder.SetJsonBodyFromProperty(", "::SendWithRequestId(", "Client->Send(Request)");
        InOrder(source, $"return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.{suffix}\"));",
            "FValIOJsonSerializer::JsonValueToProperty", "Out.SuccessBody = MoveTemp(DecodedBody);");
    }

    /// <summary>Requires canonical GUID text without treating the all-zero value as an absent field.</summary>
    [Test]
    public void GuidsRequireCanonicalTextAndAllowZero()
    {
        var (_, _, source) = Render(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Uuid });
        source.Should().NotContain("Params.Body.IsValid()").And.NotContain("JsonValueGuid.IsValid()");
        InOrder(source, "response.SuccessBody.expected_string",
            "FGuid::ParseExact(JsonValue->AsString(), EGuidFormats::DigitsWithHyphens, JsonValueGuid)",
            "response.SuccessBody.invalid_guid", "FValIOJsonSerializer::JsonValueToProperty");
    }

    /// <summary>Checks quoted numeric inputs through a strict converter before applying exact bounds.</summary>
    /// <param name="kind">The target numeric type.</param>
    /// <param name="method">The native parser preserving the target range.</param>
    /// <param name="variable">The validated local variable used by the subsequent comparison.</param>
    [TestCase(IrPrimitiveKind.Integer, "TryGetInt32", "JsonValueInteger")]
    [TestCase(IrPrimitiveKind.Long, "TryGetInt64", "JsonValueInteger")]
    [TestCase(IrPrimitiveKind.Number, "TryGetDouble", "JsonValueNumber")]
    public void NumericStringsStillRequireParsingAndBounds(IrPrimitiveKind kind, string method, string variable)
    {
        var type = new IrPrimitiveType { PrimitiveKind = kind, AcceptsNumericString = true };
        var (_, _, source) = Render(type.WithConstraints(new() { Max = 100 }));
        InOrder(source, "JsonValue->Type != EJson::String", "JsonValue->Type != EJson::Number",
            $"FValIOJsonSerializer::{method}(JsonValue, {variable})", $"{variable} > 100", "response.SuccessBody.maximum");
        source.Should().Contain("Params.Body > 100").And.Contain("request.body.maximum");
    }

    /// <summary>Checks formats whose integer wire range is smaller than the reflected storage.</summary>
    /// <param name="format">The integer schema format.</param>
    /// <param name="min">The smallest admitted value.</param>
    /// <param name="max">The largest admitted value.</param>
    /// <param name="parser">The exact parser for the reflected storage width.</param>
    [TestCase("uint8", "MIN_uint8", "MAX_uint8", "TryGetInt32")]
    [TestCase("uint16", "MIN_uint16", "MAX_uint16", "TryGetInt32")]
    [TestCase("ushort", "MIN_uint16", "MAX_uint16", "TryGetInt32")]
    [TestCase("uint32", "MIN_uint32", "MAX_uint32", "TryGetInt64")]
    [TestCase("int8", "MIN_int8", "MAX_int8", "TryGetInt32")]
    [TestCase("sbyte", "MIN_int8", "MAX_int8", "TryGetInt32")]
    [TestCase("int16", "MIN_int16", "MAX_int16", "TryGetInt32")]
    [TestCase("short", "MIN_int16", "MAX_int16", "TryGetInt32")]
    public void IntegerFormatsEnforceBothEndsOfTheWireRange(string format, string min, string max, string parser)
    {
        var type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Format = format };
        var (_, _, source) = Render(type);
        InOrder(source, "Params.Body < " + min, "request.body.format_minimum",
            "Params.Body > " + max, "request.body.format_maximum");
        InOrder(source, parser + "(JsonValue, JsonValueInteger)", "JsonValueInteger < " + min,
            "response.SuccessBody.format_minimum", "JsonValueInteger > " + max, "response.SuccessBody.format_maximum");
        source.Should().NotContain("AsNumber()").And.NotContain("TruncToDouble");
    }

    /// <summary>Checks exact unsigned tokens in JSON and their decimal wire text in query parameters and headers.</summary>
    [Test]
    public void UnsignedLongKeepsAllBitsAndValidatesBeforeSerialization()
    {
        var type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long, Format = "uint64" };
        var bounded = type.WithConstraints(new() { Min = 9223372036854775808m, ExclusiveMax = ulong.MaxValue });
        var (parameters, result, source) = Render(bounded, parameters: [new() { Name = "offset", Type = type, IsRequired = true }]);
        parameters.Should().Contain("FValIOJsonValue Body;");
        result.Should().Contain("FValIOJsonValue SuccessBody;");
        InOrder(source, "Params.Body.GetValue()", "RequestJson0->Type != EJson::Number",
            "uint64 RequestJson0Integer", "TryGetUInt64(RequestJson0, RequestJson0Integer)",
            "RequestJson0Integer < 9223372036854775808ULL", "RequestJson0Integer >= 18446744073709551615ULL",
            "SetJsonBodyFromProperty");
        InOrder(source, "JsonValue->Type != EJson::Number", "TryGetUInt64(JsonValue, JsonValueInteger)",
            "JsonValueInteger < 9223372036854775808ULL", "JsonValueInteger >= 18446744073709551615ULL",
            "JsonValueToProperty");
        source.Should().Contain("AddQueryParam(TEXT(\"offset\"), Params.Query.Offset.ToWireString())")
            .And.Contain("SetHeader(TEXT(\"offset\"), Params.Headers.Offset.ToWireString())")
            .And.NotContain("AsNumber()").And.NotContain("TryGetInt64(").And.NotContain("JsonValue->Type != EJson::String");
        var quoted = Render(new IrPrimitiveType(type) { AcceptsNumericString = true }).Source;
        InOrder(quoted, "JsonValue->Type != EJson::String", "JsonValue->Type != EJson::Number", "TryGetUInt64(JsonValue, JsonValueInteger)");
    }

    /// <summary>Preserves exact fractional integer thresholds and rejects invalid floating point conversions.</summary>
    [Test]
    public void NumericParsingAvoidsRoundedDoubleAccess()
    {
        var type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long };
        var (_, _, source) = Render(type.WithConstraints(new() { Min = 9007199254740992.5m, Max = 9007199254740994.5m }));
        source.Should().Contain("JsonValueInteger < 9007199254740993").And.Contain("JsonValueInteger > 9007199254740994")
            .And.NotContain("AsNumber()").And.NotContain("TruncToDouble");
        var number = Render(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number }).Source;
        InOrder(number, "JsonValue->Type != EJson::Number", "TryGetDouble(JsonValue, JsonValueNumber)",
            "response.SuccessBody.invalid_number", "FMath::IsFinite(JsonValueNumber)");
        number.Should().NotContain("AsNumber()");
    }

    /// <summary>Checks exact decimal divisibility on native inputs and lossless JSON tokens.</summary>
    [Test, SetCulture("ru-RU")]
    public void DecimalAndIntegerMultiplesUseTheOriginalWireNumber()
    {
        var amount = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number, Constraints = new() { MultipleOf = 0.1m } };
        var count = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Constraints = new() { MultipleOf = 2m } };
        var (_, _, source) = Render(amount, parameters: [new() { Name = "count", Type = count, IsRequired = false }]);
        InOrder(source, "Params.Query.ValIOOptionalPresence_Count != EValIOFieldPresence::Missing",
            "IsMultipleOf(Params.Query.Count,", "request.query.count.multiple_of",
            "IsMultipleOf(Params.Body,", "request.body.multiple_of");
        InOrder(source, "TryGetDouble(JsonValue, JsonValueNumber)", "IsMultipleOf(JsonValue,",
            "response.SuccessBody.multiple_of", "JsonValueToProperty");
        source.Should().NotContain("IsMultipleOf(JsonValueNumber,").And.NotContain("0,1");
        Action invalid = () => Render(amount.WithConstraints(new() { MultipleOf = 0 }));
        invalid.Should().Throw<NotSupportedException>();
    }

    /// <summary>Requires array bounds and uniqueness before item-level validation in either direction.</summary>
    [Test]
    public void CollectionSizeUniquenessAndMemberConstraintsAreIndependent()
    {
        var samples = new IrArrayType
        {
            Constraints = new() { MinItems = 1, MaxItems = 4, UniqueItems = true },
            ElementType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Constraints = new() { Min = -20, Max = 20 } }
        };
        var (_, _, source) = Render(samples);
        source.Should().Contain("Params.Body.Num()", Exactly.Once()).And.Contain("JsonValue->AsArray().Num()", Exactly.Once());
        InOrder(source, "const int32 ParamsBodyCount = Params.Body.Num();",
            "if (ParamsBodyCount < 1)", "request.body.min_items", "if (ParamsBodyCount > 4)", "request.body.max_items",
            "HasUniqueItems(FindFProperty<FProperty>(Params.StaticStruct(), TEXT(\"Body\")), &Params.Body)",
            "request.body.unique_items", "request.body[].minimum", "request.body[].maximum");
        InOrder(source, "const int32 JsonValueCount = JsonValue->AsArray().Num();",
            "if (JsonValueCount < 1)", "response.SuccessBody.min_items", "if (JsonValueCount > 4)",
            "response.SuccessBody.max_items", "HasUniqueItems(JsonValue)", "response.SuccessBody.unique_items",
            "response.SuccessBody[].minimum", "response.SuccessBody[].maximum");
        source.Should().Contain("const bool bJsonValueHasUniqueItems = FValIOJsonSerializer::HasUniqueItems(JsonValue);")
            .And.Contain("if (!bJsonValueHasUniqueItems)").And.NotContain("if (true &&");
        Render(samples.WithConstraints(new() { UniqueItems = false })).Source.Should().NotContain("HasUniqueItems(");
    }

    /// <summary>Counts emitted keys independently of nullability in objects and containers.</summary>
    [Test]
    public void PropertyCountIncludesNullAndExcludesMissingMembers()
    {
        var model = new IrModel
        {
            Name = "Notes",
            Properties = [
                new() { Name = "Title", OriginalName = "title", Type = Text, IsRequired = true },
                new() { Name = "Note", OriginalName = "note", Type = new IrNullableType { InnerType = Text }, IsRequired = false }
            ]
        };
        var type = new IrModelReference { ModelName = model.Name, Constraints = new() { MinProperties = 1, MaxProperties = 2 } };
        var (_, _, source) = Render(type, model: model);
        source.Should().Contain("1 + (Params.Body.ValIOOptionalNullablePresenceX_6E6F7465_Note == EValIOFieldPresence::Missing ? 0 : 1)")
            .And.Contain("request.body.min_properties").And.Contain("request.body.max_properties");
        source.Should().Contain("JsonObject->Values.Num()", Exactly.Once());
        InOrder(source, "const int32 JsonObjectValuesCount = JsonObject->Values.Num();",
            "if (JsonObjectValuesCount < 1)", "response.SuccessBody.min_properties",
            "if (JsonObjectValuesCount > 2)", "response.SuccessBody.max_properties", "JsonObjectToStruct");
        var map = new IrDictionaryType { KeyType = Text, ValueType = Any, Constraints = type.Constraints };
        var mapped = Render(map).Source;
        mapped.Should().Contain("Params.Body.Num()", Exactly.Once()).And.Contain("JsonValueObject->Values.Num()", Exactly.Once());
        InOrder(mapped, "const int32 ParamsBodyCount = Params.Body.Num();",
            "if (ParamsBodyCount < 1)", "request.body.min_properties", "if (ParamsBodyCount > 2)", "request.body.max_properties");
        InOrder(mapped, "const int32 JsonValueObjectValuesCount = JsonValueObject->Values.Num();",
            "if (JsonValueObjectValuesCount < 1)", "response.SuccessBody.min_properties",
            "if (JsonValueObjectValuesCount > 2)", "response.SuccessBody.max_properties");
    }

    /// <summary>Ensures allOf inheritance keeps each declaration's object bounds on the emitted keys.</summary>
    [Test]
    public void ParentAndChildPropertyLimitsAreBothChecked()
    {
        var basis = new IrModel
        {
            Name = "BaseRecord", Constraints = new() { MinProperties = 1 },
            Properties = [new() { Name = "Title", OriginalName = "title", Type = Text, IsRequired = true }]
        };
        var child = new IrModel
        {
            Name = "ChildRecord", Constraints = new() { MaxProperties = 2 },
            Properties = [new() { Name = "Note", OriginalName = "note", Type = Text, IsRequired = false }],
            Composition = new() { Kind = IrCompositionKind.AllOf, Types = [new IrModelReference { ModelName = basis.Name }] }
        };
        var (_, _, source) = Render(new IrModelReference { ModelName = child.Name }, models: [basis, child]);
        foreach (var prefix in new[] { "request.body", "response.SuccessBody" })
            source.Should().Contain(prefix + ".min_properties", Exactly.Once()).And.Contain(prefix + ".max_properties", Exactly.Once());
    }

    /// <summary>Exercises limits declared alongside a composition while preserving unrelated JSON kinds.</summary>
    [Test]
    public void SiblingLimitsApplyOnlyToTheirRespectiveJsonKinds()
    {
        var type = new IrUnionType
        {
            Kind = IrUnionKind.AnyOf,
            Types = [Text, new IrArrayType { ElementType = Any }, new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long }],
            Constraints = new() { MinLength = 1, MaxItems = 5, Min = 9007199254740993m, MultipleOf = 2 }
        };
        var (_, _, source) = Render(type);
        InOrder(source, "Candidate->Type == EJson::String",
            "const int32 CandidateCodePoints = FValIOJsonSerializer::CountCodePoints(Candidate->AsString());",
            "if (CandidateCodePoints < 1)", "return false;", "Candidate->Type == EJson::Array",
            "const int32 CandidateCount = Candidate->AsArray().Num();", "if (CandidateCount > 5)", "return false;",
            "Candidate->Type == EJson::Number",
            "TryGetInt64(Candidate, SignedValue)", "IsMultipleOf(Candidate,", "TryGetUInt64(Candidate, UnsignedValue)",
            "TryGetDouble(Candidate, CandidateNumber)");
    }

    /// <summary>Checks that normal code generation references the shared schema definitions in both directions.</summary>
    [Test]
    public void EndpointUsesTheModuleRuleHeaderForRequestBodyResponseBodyAndHeaders()
    {
        var type = Text.WithConstraints(new() { MinLength = 2, MaxLength = 60, Pattern = "^hello" });
        var response = new IrResponse
        {
            StatusCode = "200",
            Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long, Constraints = new() { Min = 100, MultipleOf = 5 } },
            Headers = [new() { Name = "Limit",
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number, Constraints = new() { ExclusiveMax = 1.25m } } }]
        };
        var (_, _, source) = Render(type, sharedRules: true, responses: [response]);
        source.Should().Contain("#include \"Rules/MODULERules.h\"")
            .And.Contain("FMODULERules::Save_Body_MinLength")
            .And.Contain("FMODULERules::Save_Body_MaxLength")
            .And.Contain("FRegexPattern(FMODULERules::Save_Body_Pattern)")
            .And.Contain("FMODULERules::Save_Response200_Body_IntegerMin")
            .And.Contain("FMODULERules::Save_Response200_Body_MultipleOf")
            .And.Contain("FMODULERules::Save_Response200_Header_Limit_ExclusiveMax")
            .And.NotContain("TEXT(\"^hello\")");
    }

    /// <summary>Validates required and optional HTTP response fields before returning the success body.</summary>
    [Test]
    public void HeaderFailuresPreserveTransportAndRejectRepeatedScalars()
    {
        var (_, _, source) = Render(Text, headers: [
            new() { Name = "X-Sequence", IsRequired = true,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long, Format = "uint64", Constraints = new() { Min = 10 } } },
            new() { Name = "X-Enabled", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean } },
            new() { Name = "X-Note", Type = Text.WithConstraints(new() { MaxLength = 12 }) },
            new() { Name = "X-Date", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Date } }
        ]);
        InOrder(source, "Out.Response = Response;", "const bool bIsResponseSuccess = Response.IsSuccess();",
            "const bool bHasHttpError = Response.GetErrorType() == EValIOErrorType::HttpError;",
            "if (bIsResponseSuccess || bHasHttpError)", "if (Response.StatusCode == 200)",
            "ValuesHeaderXSequence = Response.GetHeaderValues(TEXT(\"X-Sequence\"))",
            "bIsValuesHeaderXSequenceEmpty = ValuesHeaderXSequence.IsEmpty();", "if (bIsValuesHeaderXSequenceEmpty)",
            "return ValIO::RejectResponse(Out, TEXT(\"response.header.X-Sequence.missing\"));",
            "const int32 ValuesHeaderXSequenceCount = ValuesHeaderXSequence.Num();", "if (ValuesHeaderXSequenceCount != 1)",
            "return ValIO::RejectResponse(Out, TEXT(\"response.header.X-Sequence.repeated\"));",
            "MakeShared<FJsonValueNumberString>(ValuesHeaderXSequence[0])",
            "TryGetUInt64(HeaderValue, HeaderValueInteger)", "response.header.X-Sequence.minimum",
            "response.header.X-Enabled.expected_boolean", "MakeShared<FJsonValueBoolean>",
            "bReadHeaderXNote = Response.TryReadSingleHeader(TEXT(\"X-Note\"), false, WireHeaderXNote, DiagnosticHeaderXNote);",
            "if (!bReadHeaderXNote)", "return ValIO::RejectResponse(Out, DiagnosticHeaderXNote);",
            "bIsWireHeaderXNoteSet = WireHeaderXNote.IsSet();", "if (bIsWireHeaderXNoteSet)",
            "const int32 WireHeaderXNoteCodePoints = FValIOJsonSerializer::CountCodePoints(WireHeaderXNote.GetValue());",
            "if (WireHeaderXNoteCodePoints < 0)", "response.header.X-Note.invalid_unicode",
            "if (WireHeaderXNoteCodePoints > 12)", "response.header.X-Note.max_length",
            "bReadHeaderXDate = Response.TryReadSingleHeader(TEXT(\"X-Date\"), false, WireHeaderXDate, DiagnosticHeaderXDate);",
            "if (!bReadHeaderXDate)", "return ValIO::RejectResponse(Out, DiagnosticHeaderXDate);",
            "bIsWireHeaderXDateSet = WireHeaderXDate.IsSet();", "if (bIsWireHeaderXDateSet)",
            "FValIOTemporal::IsValid(WireHeaderXDate.GetValue(), TEXT(\"date\"))", "response.header.X-Date.invalid_date",
            "if (bIsResponseSuccess)", "Response.GetBodyAsJsonValue()");
        source.Should().Contain("CountCodePoints(WireHeaderXNote.GetValue())", Exactly.Once())
            .And.NotContain("response.header.X-Note.missing").And.NotContain("response.header.X-Enabled.missing");
    }

    /// <summary>Combines repeated simple array fields before checking the size, uniqueness and individual members.</summary>
    [Test]
    public void ArrayHeadersValidateTheWholeListAndRejectUnsupportedObjectEncodings()
    {
        var array = new IrArrayType
        {
            ElementType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer, Format = "uint8" },
            Constraints = new() { MaxItems = 3, UniqueItems = true }
        };
        var (_, _, source) = Render(Text, headers: [
            new() { Name = "X-Indices", Type = array },
            new() { Name = "X-Shape", Type = new IrArrayType { ElementType = new IrDictionaryType { KeyType = Text, ValueType = Text } } }
        ]);
        InOrder(source, "ValuesHeaderXIndices = Response.GetHeaderValues(TEXT(\"X-Indices\"))", "for (const auto& Line : ValuesHeaderXIndices)",
            "Line.ParseIntoArray(HeaderParts, TEXT(\",\"), false)", "Part.TrimStartAndEnd()", "HeaderItems.Add(HeaderItem)",
            "MakeShared<FJsonValueArray>(MoveTemp(HeaderItems))", "response.header.X-Indices.max_items",
            "HasUniqueItems(HeaderValue)", "response.header.X-Indices.unique_items",
            "response.header.X-Indices[].format_maximum", "response.header.X-Shape.unsupported_type");
        source.Should().NotContain("response.header.X-Indices.repeated");
    }

    /// <summary>Checks simple object headers without depending on member order or an enum's reflected ordinal.</summary>
    /// <param name="explode">Whether the wire uses key=value rather than alternating comma tokens.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void ObjectHeadersCheckKeysAndDeclaredValuesBeforePublishing(bool explode)
    {
        var state = new IrEnum { Name = "State", BaseType = IrEnumBaseType.Integer, Values = [new() { Name = "Ready", Value = 404 }] };
        var description = new IrModel
        {
            Name = "Info",
            Properties = [
                new() { Name = "Modified", OriginalName = "modified", IsRequired = true,
                    Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Date } },
                new() { Name = "State", OriginalName = "state", IsRequired = true, Type = new IrModelReference { ModelName = state.Name } }
            ]
        };
        var (_, _, source) = Render(Text, model: description, enums: [state], headers: [
            new() { Name = "X-Info", Type = new IrModelReference { ModelName = description.Name }, Explode = explode }
        ]);
        if (explode)
            source.Should().Contain("Split(TEXT(\"=\"), &HeaderKey, &HeaderText)").And.NotContain("ExpectHeaderValue");
        else
            source.Should().Contain("if (ExpectHeaderValue)").And.Contain("ExpectHeaderValue = true;")
                .And.NotContain("Split(TEXT(\"=\"), &HeaderKey, &HeaderText)");
        InOrder(source, "Response.GetHeaderValues(TEXT(\"X-Info\"))", "MakeShared<FJsonObject>()",
            "response.header.X-Info.empty_key", "HeaderObject->HasField(HeaderKey)", "response.header.X-Info.duplicate_key",
            "HeaderKey.Equals(TEXT(\"modified\"), ESearchCase::CaseSensitive)", "MakeShared<FJsonValueString>(HeaderText)",
            "HeaderKey.Equals(TEXT(\"state\"), ESearchCase::CaseSensitive)", "MakeShared<FJsonValueNumberString>(HeaderText)",
            "HeaderObject->SetField(HeaderKey, HeaderMember)", "response.header.X-Info.unexpected_key",
            "MakeShared<FJsonValueObject>(HeaderObject)", "response.header.X-Info.modified.missing",
            "response.header.X-Info.modified.invalid_date", "JsonFieldStateEnum != 404",
            "response.header.X-Info.state.enum_value");
        source.Should().Contain("response.header.X-Info.malformed_object").And.NotContain("response.header.X-Info.unsupported_type");
    }

    /// <summary>Distinguishes simple string maps from headers declaring an actual JSON representation.</summary>
    [Test]
    public void MapHeadersAndJsonHeadersUseDifferentWireCodecs()
    {
        var map = new IrDictionaryType { KeyType = Text, ValueType = Text, Constraints = new() { MaxProperties = 4 } };
        var (_, _, source) = Render(Text, headers: [
            new() { Name = "X-Labels", Type = map },
            new() { Name = "X-Payload", Type = map, ContentType = "application/example+json" }
        ]);
        InOrder(source, "Response.GetHeaderValues(TEXT(\"X-Labels\"))", "HeaderObject->HasField(HeaderKey)",
            "HeaderObject->SetField(HeaderKey, HeaderMember)", "response.header.X-Labels.max_properties",
            "ValuesHeaderXPayload = Response.GetHeaderValues(TEXT(\"X-Payload\"))", "response.header.X-Payload.repeated",
            "FValIOJsonValue::TryParse(ValuesHeaderXPayload[0], ParsedHeader)", "response.header.X-Payload.invalid_json",
            "response.header.X-Payload.max_properties");
        source.Should().Contain("Line.ParseIntoArray(", Exactly.Once());
    }

    /// <summary>Checks raw text scalar spellings in both directions without treating them as quoted JSON strings.</summary>
    /// <param name="kind">The declared scalar kind.</param>
    /// <param name="wire">The expression producing the outgoing text.</param>
    /// <param name="check">The exact response check for this scalar.</param>
    [TestCase(IrPrimitiveKind.Uuid, "Params.Body.ToString(EGuidFormats::DigitsWithHyphens)", "FGuid::ParseExact")]
    [TestCase(IrPrimitiveKind.Boolean, "Params.Body ? TEXT(\"true\") : TEXT(\"false\")", "response.SuccessBody.expected_boolean")]
    [TestCase(IrPrimitiveKind.Long, "LexToString(Params.Body)", "TryGetInt64(JsonValue, JsonValueInteger)")]
    [TestCase(IrPrimitiveKind.Number, "FValIOJsonSerializer::FormatNumber(Params.Body)", "TryGetDouble(JsonValue, JsonValueNumber)")]
    public void PlainTextScalarsUseTheirActualWireSpelling(IrPrimitiveKind kind, string wire, string check)
    {
        var (_, _, source) = Render(new IrPrimitiveType { PrimitiveKind = kind },
            contentType: "text/plain; charset=utf-8", responseMedia: "text/plain");
        source.Should().Contain("SetPlainTextBody(").And.Contain(wire).And.Contain("SetContentType(TEXT(\"text/plain; charset=utf-8\"))")
            .And.NotContain("GetBodyAsJsonValue()").And.NotContain("SetJsonBodyFromProperty");
        InOrder(source, "!Response.BodyBytes.IsEmpty() && !Response.IsTextBody()", "response.SuccessBody.invalid_text",
            "Response.GetBodyAsString()", check, "JsonValueToProperty", "Out.SuccessBody = MoveTemp(DecodedBody);");
    }

    /// <summary>Retains arbitrary octets and byte bounds independently of other successful response kinds.</summary>
    [Test]
    public void BinaryAndTextStatusesUseIndependentDecoders()
    {
        var bytes = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary, Constraints = new() { MinLength = 1, MaxLength = 100 } };
        var (parameters, result, source) = Render(bytes, contentType: "application/octet-stream", responses: [
            new() { StatusCode = "200", Type = Text, ContentTypes = ["text/plain"] },
            new() { StatusCode = "201", Type = bytes, ContentTypes = ["application/octet-stream"] }
        ]);
        parameters.Should().Contain("TArray<uint8> Body;");
        result.Should().Contain("FString SuccessBody;").And.Contain("TArray<uint8> Body201;");
        InOrder(source, "const int32 ParamsBodyCount = Params.Body.Num();",
            "if (ParamsBodyCount < 1)", "request.body.min_length", "if (ParamsBodyCount > 100)",
            "request.body.max_length", "SetBinaryBody(MakeArrayView(Params.Body), TEXT(\"application/octet-stream\"))");
        InOrder(source, "Response.StatusCode == 201", "const int32 ResponseBodyBytesCount = Response.BodyBytes.Num();",
            "if (ResponseBodyBytesCount < 1)", "response.Body201.min_length",
            "if (ResponseBodyBytesCount > 100)", "response.Body201.max_length", "Out.Body201 = Response.BodyBytes;",
            "Response.StatusCode == 200", "Response.GetBodyAsString()", "Out.SuccessBody = MoveTemp(DecodedText)");
        source.Should().Contain("Params.Body.Num()", Exactly.Once()).And.Contain("Response.BodyBytes.Num()", Exactly.Once())
            .And.NotContain("GetBodyAsJsonValue()").And.NotContain("CountCodePoints(Params.Body)");
    }

    /// <summary>Dispatches compatible text and JSON to one slot and raw bytes to a distinct reflected field.</summary>
    [Test]
    public void MultipleRepresentationsUseTheSelectedMediaTypeOrFailExplicitly()
    {
        var (_, _, source) = Render(Text, responses: [new()
        {
            StatusCode = "200", Type = Text, ContentTypes = ["application/json", "text/plain", "application/octet-stream"],
            MediaTypes = [
                new() { Name = "application/json", Type = Text },
                new() { Name = "text/plain", Type = Text.WithConstraints(new() { MaxLength = 14 }) },
                new() { Name = "application/octet-stream", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Binary } }
            ]
        }]);
        InOrder(source, "Response.MatchesContentType(TEXT(\"application/json\"))", "Response.GetBodyAsJsonValue()",
            "Response.MatchesContentType(TEXT(\"text/plain\"))", "Response.GetBodyAsString()",
            "response.SuccessBody.max_length", "Response.MatchesContentType(TEXT(\"application/octet-stream\"))",
            "Out.Body200AsApplicationOctetStream = Response.BodyBytes;", "response.SuccessBody.unsupported_media_type");
        source.Should().NotContain("Out.SuccessBody = Response.BodyBytes;");
    }

    /// <summary>Distinguishes a mandatory profile response from a history endpoint allowing an empty 204.</summary>
    [Test]
    public void UndeclaredSuccessCannotPublishAnEmptyModel()
    {
        var envelope = new IrModel
        {
            Name = "Envelope", Properties = [new() { Name = "Result", OriginalName = "result", Type = Text, IsRequired = true }]
        };
        var payload = new IrModelReference { ModelName = envelope.Name };
        var ok = new IrResponse { StatusCode = "200", Type = payload, ContentTypes = ["application/json"] };
        var (_, profileResult, profile) = Render(payload, model: envelope, verb: "GET", responses: [ok]);
        profileResult.Should().Contain("return Response.IsSuccess();");
        InOrder(profile, "Out.StatusCode = Response.StatusCode;", "Out.Response = Response;",
            "const bool bIsResponseSuccess = Response.IsSuccess();", "if (bIsResponseSuccess)",
            "if (Response.StatusCode == 200)", "response.SuccessBody.result.missing", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "return Out;", "return ValIO::RejectResponse(Out, TEXT(\"response.unexpected_status\"));", "return Out;");
        profile.Should().NotContain("Response.StatusCode == 204");

        var (_, _, history) = Render(payload, model: envelope, verb: "GET", responses: [ok, new() { StatusCode = "204" }]);
        InOrder(history, "Out.Response = Response;", "const bool bIsResponseSuccess = Response.IsSuccess();",
            "if (bIsResponseSuccess)", "if (Response.StatusCode == 204)",
            "return Out;", "if (Response.StatusCode == 200)", "Out.SuccessBody = MoveTemp(DecodedBody);",
            "return Out;", "return ValIO::RejectResponse(Out, TEXT(\"response.unexpected_status\"));");
    }

    /// <summary>Checks bodyless operations and makes an explicit status override wider schema declarations.</summary>
    [Test]
    public void BodylessSuccessStillRequiresADeclaredStatus()
    {
        var empty = new IrResponse { StatusCode = "204" };
        var (_, _, revoke) = Render(Text, responses: [empty]);
        InOrder(revoke, "const bool bIsResponseSuccess = Response.IsSuccess();", "if (bIsResponseSuccess)",
            "if (Response.StatusCode == 204)", "return Out;",
            "return ValIO::RejectResponse(Out, TEXT(\"response.unexpected_status\"));");
        revoke.Should().NotContain("Response.GetBodyAs");

        var (_, _, range) = Render(Text, responses: [empty, new() { StatusCode = "2XX", Type = Text }]);
        InOrder(range, "if (Response.StatusCode == 204)", "return Out;", "if (Response.StatusCode / 100 == 2)",
            "Response.GetBodyAsJsonValue()", "Out.SuccessBody = MoveTemp(DecodedBody);");
        range.Should().NotContain("response.unexpected_status");

        var (_, _, fallback) = Render(Text, responses: [empty, new() { StatusCode = "default", Type = Text }]);
        InOrder(fallback, "const bool bIsResponseSuccess = Response.IsSuccess();",
            "const bool bHasHttpError = Response.GetErrorType() == EValIOErrorType::HttpError;",
            "if (bIsResponseSuccess)", "if (Response.StatusCode == 204)", "return Out;",
            "Out.BodyDefault = MoveTemp(DecodedBody);", "if (bHasHttpError)", "Out.BodyDefault = MoveTemp(DecodedBody);");
        fallback.Should().NotContain("response.unexpected_status");
    }

    /// <summary>Checks that success statuses retain their own schemas, including distinct payload storage.</summary>
    [Test]
    public void SuccessStatusSelectsTheCorrectBodyAndLimits()
    {
        var (_, result, source) = Render(Text, responses: [
            new() { StatusCode = "200", Type = Text.WithConstraints(new() { MinLength = 1 }) },
            new() { StatusCode = "201", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long, Constraints = new() { Min = 10 } } },
            new() { StatusCode = "2XX", Type = Text.WithConstraints(new() { MaxLength = 8 }) }
        ]);
        result.Should().Contain("FString SuccessBody;").And.Contain("int64 Body201").And.NotContain("Body2XX");
        source.Should().Contain("response.SuccessBody.min_length").And.Contain("response.SuccessBody.max_length")
            .And.Contain("response.Body201.minimum").And.Contain("Out.Body201 = MoveTemp(DecodedBody);");
        InOrder(source, "Response.StatusCode == 201", "TryGetInt64(JsonValue, JsonValueInteger)",
            "response.Body201.minimum", "Out.Body201 = MoveTemp(DecodedBody);",
            "Response.StatusCode / 100 == 2", "response.SuccessBody.max_length");
    }

    /// <summary>Checks bodyless responses and prioritizes exact status declarations over ranges and defaults.</summary>
    [Test]
    public void HeadResponseHeadersUseStatusPrecedenceWithoutReadingTheBody()
    {
        var (_, _, source) = Render(Text, verb: "HEAD", responses: [
            new() { StatusCode = "default", Headers = [new() { Name = "X-Fallback", IsRequired = true }] },
            new() { StatusCode = "2XX", Headers = [new() { Name = "X-Range", IsRequired = true }] },
            new() { StatusCode = "204", Headers = [new() { Name = "X-Exact", IsRequired = true }] }
        ]);
        InOrder(source, "if (bIsResponseSuccess || bHasHttpError)",
            "if (Response.StatusCode / 100 != 2)", "Response.GetHeaderValues(TEXT(\"X-Fallback\"))",
            "return ValIO::RejectResponse(Out, TEXT(\"response.header.X-Fallback.missing\"));",
            "Response.StatusCode == 204 ? false : Response.StatusCode / 100 == 2", "Response.GetHeaderValues(TEXT(\"X-Range\"))",
            "return ValIO::RejectResponse(Out, TEXT(\"response.header.X-Range.missing\"));",
            "if (Response.StatusCode == 204)", "Response.GetHeaderValues(TEXT(\"X-Exact\"))",
            "return ValIO::RejectResponse(Out, TEXT(\"response.header.X-Exact.missing\"));");
        source.Should().NotContain("GetBodyAs").And.NotContain("BodyBytes");
    }

    /// <summary>Checks that JSON omission, null and ordinary empty strings use distinct branches.</summary>
    [Test]
    public void NullableJsonRootCarriesPresenceThroughBothDirections()
    {
        var type = new IrNullableType { InnerType = new IrOptionalType { InnerType = Text } };
        var (parameters, result, source) = Render(type, required: false);
        parameters.Should().Contain("ValIOOptionalNullablePresence_Body");
        result.Should().Contain("Serialization/ValIOJsonValue.h")
            .And.Contain("ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Missing;");
        InOrder(source, "Params.ValIOOptionalNullablePresence_Body != EValIOFieldPresence::Missing",
            "Params.ValIOOptionalNullablePresence_Body != EValIOFieldPresence::Null",
            "SetJsonBodyFromProperty", "SetJsonBody(TEXT(\"null\"))");
        InOrder(source, "SetJsonBody(TEXT(\"null\"))", "::SendWithRequestId(", "RequestBuilder = Build(Params);",
            "Request = RequestBuilder.Build();", "Client->Send(Request)");
        source.Should().NotContain("Request.ContentType").And.NotContain("Request.BodyBytes.IsEmpty()");
        InOrder(source, "Response.BodyBytes.IsEmpty()", "return Out;", "Response.GetBodyAsJsonValue()", "JsonValue->IsNull()",
            "Out.ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Null;", "return Out;",
            "Out.SuccessBody = MoveTemp(DecodedBody);", "Out.ValIOOptionalNullablePresence_SuccessBody = EValIOFieldPresence::Value;");
        source.Should().NotContain("request.body.missing").And.NotContain("response.SuccessBody.empty");
    }

    /// <summary>Distinguishes a required nullable member from an optional non-null member inside a DTO.</summary>
    [Test]
    public void RequiredNullableStillMustBePresentAndOptionalNonNullStillRejectsNull()
    {
        var model = new IrModel
        {
            Name = "Envelope",
            Properties = [
                new() { Name = "Name", OriginalName = "name", Type = new IrNullableType { InnerType = Text }, IsRequired = true },
                new() { Name = "Note", OriginalName = "note", Type = Text, IsRequired = false },
                new() { Name = "Token", OriginalName = "token", Type = Any, IsRequired = true }
            ]
        };
        var (_, _, source) = Render(new IrModelReference { ModelName = model.Name }, model: model);
        foreach (var prefix in new[] { "request.body.", "response.SuccessBody." })
        {
            source.Should().Contain(prefix + "name.missing").And.NotContain(prefix + "name.null")
                .And.Contain(prefix + "note.null").And.NotContain(prefix + "note.missing")
                .And.Contain(prefix + "token.missing").And.Contain(prefix + "token.null");
        }
        source.Should().Contain("Params.Body.Token.IsSet()").And.Contain("Params.Body.Token.IsNull()");
    }

    /// <summary>Checks that scalar roots of arbitrary JSON type use a reflected JSON value even for explicit null.</summary>
    [Test]
    public void DynamicAndNullOnlyRootsRetainTheirKinds()
    {
        var (parameters, result, source) = Render(Any);
        parameters.Should().Contain("FValIOJsonValue Body;");
        result.Should().Contain("FValIOJsonValue SuccessBody;").And.Contain("ValIORequiredPresence_SuccessBody");
        source.Should().Contain("Params.Body.IsSet()").And.Contain("Params.Body.IsNull()")
            .And.Contain("request.body.missing").And.Contain("request.body.null")
            .And.Contain("response.SuccessBody.null").And.Contain("SetJsonBodyFromProperty")
            .And.Contain("FValIOJsonSerializer::JsonValueToProperty").And.NotContain("SetJsonBodyFromStruct");
        var explicitNull = Render(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null }).Source;
        explicitNull.Should().Contain("request.body.expected_null").And.Contain("response.SuccessBody.expected_null")
            .And.Contain("Out.SuccessBody = FValIOJsonValue::Null()").And.Contain("SetJsonBody(TEXT(\"null\"))");
    }

    /// <summary>Checks that collection aliases retain the real item model, includes and constraints in both directions.</summary>
    /// <param name="dictionary">Whether the alias represents a string-keyed map instead of an array.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void NamedCollectionAliasesKeepTheirItemShapeAndContainerChecks(bool dictionary)
    {
        var item = new IrModel
        {
            Name = "EntryDto", OriginalName = "Entry",
            Properties = [new() { Name = "Name", OriginalName = "name", Type = Text.WithConstraints(new() { MinLength = 1 }),
                IsRequired = true }]
        };
        var reference = new IrModelReference { ModelName = item.Name, OriginalModelName = item.OriginalName };
        var alias = new IrModel
        {
            Name = "Entries", Properties = [],
            ScalarType = dictionary ? new IrDictionaryType { KeyType = Text, ValueType = reference }
                : new IrArrayType { ElementType = reference },
            Constraints = dictionary ? new() { MinProperties = 1 } : new() { MinItems = 1, UniqueItems = true }
        };
        var (parameters, result, source) = Render(new IrModelReference { ModelName = alias.Name }, models: [item, alias]);
        var native = dictionary ? "TMap<FString, FEntryDto>" : "TArray<FEntryDto>";
        parameters.Should().Contain(native + " Body;").And.Contain("Entry.h\"").And.NotContain("Entries.h\"");
        result.Should().Contain(native + " SuccessBody;").And.Contain("Entry.h\"").And.NotContain("Entries.h\"");
        foreach (var owner in new[] { "request.body", "response.SuccessBody" })
            source.Should().Contain(owner + (dictionary ? ".min_properties" : ".min_items"))
                .And.Contain(owner + (dictionary ? "{}" : "[]") + ".name.min_length");
        source.Should().Contain("SetJsonBodyFromProperty").And.Contain("JsonValueToProperty")
            .And.NotContain("SetJsonBodyFromStruct<FEntries>");
    }

    /// <summary>Checks nested reflected values that cannot be represented directly by UHT containers.</summary>
    [Test]
    public void NullableCollectionElementsUseJsonValuesAndApplyTheElementContract()
    {
        var dates = new IrArrayType { ElementType = new IrNullableType
            { InnerType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Date } } };
        var (parameters, result, source) = Render(dates);
        parameters.Should().Contain("TArray<FValIOJsonValue> Body;");
        result.Should().Contain("TArray<FValIOJsonValue> SuccessBody;").And.Contain("Serialization/ValIOJsonValue.h");
        source.Should().Contain("RequestItem0.GetValue()").And.Contain("request.body[].missing")
            .And.Contain("request.body[].invalid_date").And.Contain("response.SuccessBody[].invalid_date")
            .And.NotContain("response.SuccessBody[].null").And.NotContain("FValIOTemporal::IsValid(RequestItem0,");
        var map = new IrDictionaryType { KeyType = Text, ValueType = dates };
        var nested = Render(map);
        nested.Result.Should().Contain("TMap<FString, FValIOJsonValue> SuccessBody;");
        nested.Source.Should().Contain("RequestItem0.Value.GetValue()").And.Contain("request.body{}[].invalid_date")
            .And.Contain("response.SuccessBody{}[].invalid_date");
    }

    /// <summary>Checks omission without treating empty strings, false or zero as absent values.</summary>
    [Test]
    public void NonJsonParametersGuardByPresenceAndRejectAnAmbiguousNull()
    {
        var (_, _, source) = Render(Text, parameters: [
            new() { Name = "count", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }, IsRequired = false },
            new() { Name = "enabled", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean }, IsRequired = false },
            new() { Name = "filter", Type = new IrNullableType { InnerType = Text }, IsRequired = false }
        ]);
        InOrder(source, "Params.Query.ValIOOptionalPresence_Count != EValIOFieldPresence::Missing",
            "AddQueryParam(TEXT(\"count\"), Params.Query.Count)",
            "Params.Query.ValIOOptionalPresence_Enabled != EValIOFieldPresence::Missing",
            "AddQueryParam(TEXT(\"enabled\"), Params.Query.Enabled)",
            "Params.Query.ValIOOptionalNullablePresence_Filter != EValIOFieldPresence::Missing",
            "AddQueryParam(TEXT(\"filter\"), Params.Query.Filter)");
        source.Should().Contain("request.query.filter.null_not_representable")
            .And.Contain("request.header.filter.null_not_representable")
            .And.NotContain("if (Params.Query.Count)").And.NotContain("if (Params.Query.Enabled)")
            .And.NotContain("Params.Query.Filter.IsEmpty()").And.NotContain("AddQueryParam(TEXT(\"filter\"), TEXT(\"null\"))");
    }

    /// <summary>Confirms state selectors and exact integer checks for a union with a single concrete branch.</summary>
    [Test]
    public void NullUnionKeepsTheConcreteIntegerAndExplicitNull()
    {
        var type = new IrUnionType { Types = [
            new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long },
            new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Null }
        ] };
        var (parameters, result, source) = Render(type);
        parameters.Should().Contain("int64 Body").And.Contain("ValIONullablePresence_Body");
        result.Should().Contain("int64 SuccessBody").And.Contain("ValIONullablePresence_SuccessBody");
        source.Should().Contain("FValIOJsonSerializer::TryGetInt64(JsonValue, JsonValueInteger)")
            .And.Contain("request.body.missing").And.NotContain("request.body.null")
            .And.Contain("SetJsonBody(TEXT(\"null\"))");
    }

    /// <summary>Verifies guarded form fields without treating a string containing the word null as a missing field.</summary>
    /// <param name="media">The selected form encoding.</param>
    /// <param name="writer">The expression adding a supplied form value.</param>
    [TestCase("multipart/form-data", "FormData.AddField")]
    [TestCase("application/x-www-form-urlencoded", "FormFields.Emplace")]
    public void OptionalFormFieldsKeepTheirWirePresence(string media, string writer)
    {
        var model = new IrModel
        {
            Name = "FormFields",
            Properties = [new() { Name = "Note", OriginalName = "note",
                Type = new IrNullableType { InnerType = Text }, IsRequired = false }]
        };
        var (_, _, source) = Render(new IrModelReference { ModelName = model.Name }, model: model, contentType: media);
        InOrder(source, "request.body.note.null_not_representable", "Invalid.MarkInvalidRequest(InputError);", "return Invalid;",
            "Params.Body.ValIOOptionalNullablePresenceX_6E6F7465_Note != EValIOFieldPresence::Missing",
            $"{writer}(TEXT(\"note\"), Params.Body.Note)");
        source.Should().NotContain("Params.Body.Note.IsEmpty()").And.NotContain($"{writer}(TEXT(\"note\"), TEXT(\"null\"))");
    }

    /// <summary>Checks temporal wire constraints for raw text without invoking the JSON decoder.</summary>
    [Test]
    public void TextDatesValidateBeforePublishingTheirPayload()
    {
        var (_, _, source) = Render(new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Date },
            contentType: "text/plain", responseMedia: "text/plain");
        InOrder(source, "Response.GetBodyAsString()", "FValIOTemporal::IsValid(DecodedText, TEXT(\"date\"))",
            "response.SuccessBody.invalid_date", "Out.SuccessBody = MoveTemp(DecodedText)");
        source.Should().Contain("request.body.invalid_date").And.Contain("SetPlainTextBody(Params.Body)")
            .And.NotContain("Response.GetBodyAsJsonValue()");
    }

    /// <summary>Requires an exact match count even when two alternatives are identical.</summary>
    [Test]
    public void OneOfCountsOccurrencesButSharesBranchCodeAndPreservesJson()
    {
        var type = new IrUnionType { Kind = IrUnionKind.OneOf, Types = [Text, Text, Any] };
        var (parameters, result, source) = Render(type);
        parameters.Should().Contain("FValIOJsonValue Body;");
        result.Should().Contain("FValIOJsonValue SuccessBody;");
        source.Should().Contain("bool URecordsSaveLibraryMatches0(", Exactly.Once())
            .And.Contain("bool URecordsSaveLibraryMatches1(", Exactly.Once())
            .And.Contain("(URecordsSaveLibraryMatches1(Candidate) ? 1 : 0)", Exactly.Times(2))
            .And.Contain("return Matches == 1;").And.NotContain("Internationalization/Regex.h");
        InOrder(source, "Params.Body.GetValue()", "const bool bRequestJson0MatchesSchema = URecordsSaveLibraryMatches0(RequestJson0);",
            "if (!bRequestJson0MatchesSchema)", "return TEXT(\"request.body.one_of\");", "SetJsonBodyFromProperty");
        InOrder(source, "GetBodyAsJsonValue()", "const bool bJsonValueMatchesSchema = URecordsSaveLibraryMatches0(JsonValue);",
            "if (!bJsonValueMatchesSchema)", "return ValIO::RejectResponse(Out, TEXT(\"response.SuccessBody.one_of\"));",
            "JsonValueToProperty", "Out.SuccessBody = MoveTemp(DecodedBody)");
    }

    /// <summary>Verifies nested inclusive and conjunctive compositions, including overlapping numeric limits.</summary>
    [Test]
    public void AnyOfShortCircuitsAndAllOfEnforcesBothBounds()
    {
        var integer = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Long };
        var intersection = new IrIntersectionType { Types = [
            integer.WithConstraints(new() { Min = 10 }), integer.WithConstraints(new() { Max = 20 })
        ] };
        var type = new IrUnionType { Kind = IrUnionKind.AnyOf, Types = [intersection, Text] };
        var (_, _, source) = Render(type);
        source.Should().Contain("CandidateInteger < 10").And.Contain("CandidateInteger > 20")
            .And.Contain("return URecordsSaveLibraryMatches2(Candidate) && URecordsSaveLibraryMatches3(Candidate);")
            .And.Contain("return URecordsSaveLibraryMatches1(Candidate) || URecordsSaveLibraryMatches4(Candidate);")
            .And.Contain("request.body.any_of").And.Contain("response.SuccessBody.any_of");
        var all = Render(intersection).Source;
        all.Should().Contain("request.body.all_of").And.Contain("response.SuccessBody.all_of");
    }

    /// <summary>Checks alias selection, implicit component tags, common fields and required branch fields together.</summary>
    [Test]
    public void NamedDiscriminatorRequiresAnExactStringAndMatchingObject()
    {
        var dog = new IrModel { Name = "DogDto", OriginalName = "Dog", Properties = [
            new() { Name = "Bark", OriginalName = "bark", Type = Text, IsRequired = true }
        ] };
        var cat = new IrModel { Name = "CatDto", OriginalName = "Cat", Properties = [
            new() { Name = "Purr", OriginalName = "purr", Type = Text, IsRequired = true }
        ] };
        var pet = new IrModel
        {
            Name = "Pet",
            Properties = [new() { Name = "Name", OriginalName = "name", Type = Text, IsRequired = true }],
            Composition = new()
            {
                Kind = IrCompositionKind.OneOf,
                Types = [new IrModelReference { ModelName = dog.Name }, new IrModelReference { ModelName = cat.Name }],
                DiscriminatorPropertyName = "kind", DiscriminatorMapping = new Dictionary<string, string> { ["dog"] = dog.Name }
            }
        };
        var (_, _, source) = Render(new IrModelReference { ModelName = pet.Name }, models: [dog, cat, pet]);
        source.Should().Contain("FValIOJsonSerializer::TryGetExactField(CandidateObject, TEXT(\"bark\"))")
            .And.Contain("FValIOJsonSerializer::TryGetExactField(CandidateObject, TEXT(\"purr\"))")
            .And.NotContain("->TryGetField(")
            .And.NotContain("Tag.Equals(TEXT(\"Dog\")").And.NotContain("Tag.Equals(TEXT(\"CatDto\")");
        InOrder(source, "FValIOJsonSerializer::TryGetExactField(VariantObject, TEXT(\"name\"))",
            "FValIOJsonSerializer::TryGetExactField(VariantObject, TEXT(\"kind\"))",
            "const bool bIsTagValueValid = TagValue.IsValid();", "if (!bIsTagValueValid)", "return false;",
            "TagValue->Type != EJson::String", "return false;", "TagValue->AsString()",
            "Tag.Equals(TEXT(\"dog\"), ESearchCase::CaseSensitive) ? URecordsSaveLibraryMatches1(Candidate) : false",
            "Tag.Equals(TEXT(\"Cat\"), ESearchCase::CaseSensitive) ? URecordsSaveLibraryMatches2(Candidate) : false",
            "return Matches == 1;");
    }

    /// <summary>Ensures a self-referencing variant checks every descendant with a finite set of helpers.</summary>
    [Test]
    public void RecursiveVariantEmitsOneForwardDeclarationAndReusesTheRootMatcher()
    {
        var reference = new IrModelReference { ModelName = "Tree" };
        var branch = new IrModel
        {
            Name = "Branch", Properties = [new() { Name = "Children", OriginalName = "children",
                Type = new IrArrayType { ElementType = reference }, IsRequired = true }]
        };
        var root = new IrModel
        {
            Name = reference.ModelName, Properties = [],
            Composition = new() { Kind = IrCompositionKind.OneOf, Types = [Text, new IrModelReference { ModelName = branch.Name }] }
        };
        var (_, _, source) = Render(reference, models: [branch, root]);
        source.Should().Contain("bool URecordsSaveLibraryMatches0(", Exactly.Times(2))
            .And.Contain("bool URecordsSaveLibraryMatches2(", Exactly.Once()).And.NotContain("LibraryMatches3(");
        InOrder(source, "bool URecordsSaveLibraryMatches0(", "Candidate);", "bool URecordsSaveLibraryMatches2(",
            "TryGetExactField(CandidateObject, TEXT(\"children\"))", "for (const auto& JsonFieldChildrenItem : JsonFieldChildren->AsArray())",
            "const bool bJsonFieldChildrenItemMatchesSchema = URecordsSaveLibraryMatches0(JsonFieldChildrenItem);",
            "if (!bJsonFieldChildrenItemMatchesSchema)", "return false;",
            "bool URecordsSaveLibraryMatches0(", "return Matches == 1;");
    }

    /// <summary>Ensures dynamic alternatives accept only exact enum values with their declared JSON types.</summary>
    [Test]
    public void DynamicEnumsMatchWireLiteralsWithoutNativeEnumDependencies()
    {
        var state = new IrEnum { Name = "State", BaseType = IrEnumBaseType.String,
            Values = [new() { Name = "InUse", Value = "in-use" }] };
        var code = new IrEnum { Name = "Code", BaseType = IrEnumBaseType.Integer,
            Values = [new() { Name = "Missing", Value = 404 }] };
        var type = new IrUnionType { Kind = IrUnionKind.OneOf, Types = [
            new IrModelReference { ModelName = state.Name }, new IrModelReference { ModelName = code.Name }
        ] };
        var (_, _, source) = Render(type, enums: [state, code]);
        InOrder(source, "Candidate->Type != EJson::String", "CandidateEnum.Equals(TEXT(\"in-use\"), ESearchCase::CaseSensitive)",
            "Candidate->Type != EJson::Number", "TryGetInt64(Candidate, CandidateEnum)", "CandidateEnum != 404");
        source.Should().NotContain("EState::").And.NotContain("ECode::");
    }

    /// <summary>Preserves non-ordinal numeric and non-identifier string values in standalone enum bodies.</summary>
    /// <param name="numeric">Whether the enum uses integer wire tokens.</param>
    [TestCase(true)]
    [TestCase(false)]
    public void CustomEnumBodiesCheckTheDeclaredValueBeforeDispatchAndConversion(bool numeric)
    {
        var state = new IrEnum
        {
            Name = "State", BaseType = numeric ? IrEnumBaseType.Integer : IrEnumBaseType.String,
            Values = [new() { Name = "InUse", Value = numeric ? 404 : "in-use" }]
        };
        var (parameters, result, source) = Render(new IrModelReference { ModelName = state.Name }, enums: [state]);
        parameters.Should().Contain("FValIOJsonValue Body;");
        result.Should().Contain("FValIOJsonValue SuccessBody;");
        var test = numeric ? "Enum != 404" : "Enum.Equals(TEXT(\"in-use\"), ESearchCase::CaseSensitive)";
        InOrder(source, "request.body.enum_type", "RequestJson0" + test, "request.body.enum_value", "SetJsonBodyFromProperty");
        InOrder(source, "response.SuccessBody.enum_type", "JsonValue" + test, "response.SuccessBody.enum_value", "JsonValueToProperty");
    }

    /// <summary>Uses schema constants for ICU patterns and checks initialization before constructing the matcher.</summary>
    [Test]
    public void PatternsAreEscapedSchemaLiteralsEvaluatedAtCallTime()
    {
        var constrained = Text.WithConstraints(new() { Pattern = "^\"\\d+\"$" });
        var (_, _, source) = Render(constrained);
        source.Should().Contain("#include \"Internationalization/Regex.h\"")
            .And.Contain("#include \"Internationalization/Internationalization.h\"")
            .And.Contain("FRegexPattern(TEXT(\"^\\\"\\\\d+\\\"$\"))", Exactly.Times(2));
        InOrder(source, "!UE_ENABLE_ICU || !FInternationalization::IsAvailable()", "request.body.pattern_unavailable",
            "FRegexMatcher(FRegexPattern(", "Params.Body).FindNext()", "request.body.pattern\"");
        InOrder(source, "response.SuccessBody.pattern_unavailable", "FRegexMatcher(FRegexPattern(",
            "JsonValue->AsString()).FindNext()", "response.SuccessBody.pattern\"");
        Action invalid = () => Render(Text.WithConstraints(new() { Pattern = "unsafe\0literal" }));
        invalid.Should().Throw<NotSupportedException>();
    }

    /// <summary>Checks that subsequent reads and assignments follow the earlier required guards.</summary>
    /// <param name="source">The rendered operation source.</param>
    /// <param name="parts">The fragments in their required order.</param>
    private static void InOrder(string source, params string[] parts)
    {
        var position = 0;
        foreach (var part in parts)
        {
            var next = source.IndexOf(part, position, StringComparison.Ordinal);
            next.Should().BeGreaterThanOrEqualTo(position, "the next fragment should be {0}", part);
            position = next + part.Length;
        }
    }

    /// <summary>Renders both directions for one synthetic payload and any additional parameters.</summary>
    /// <param name="type">The body and success schema.</param>
    /// <param name="required">Whether the operation requires its request payload.</param>
    /// <param name="model">An optional DTO referenced by the payload.</param>
    /// <param name="parameters">Optional query and header parameter fixtures.</param>
    /// <param name="contentType">The operation's request encoding.</param>
    /// <param name="responseMedia">The operation's response representation.</param>
    /// <param name="models">The declarations used by a composed payload.</param>
    /// <param name="enums">The declared string and integer enumerations.</param>
    /// <param name="headers">Response header declarations for the success code.</param>
    /// <param name="sharedRules">Whether to include the generated contract rule header or test standalone AST rendering.</param>
    /// <param name="verb">The operation verb, including bodyless HEAD.</param>
    /// <param name="responses">Optional exact, range and fallback status fixtures.</param>
    /// <returns>The parameter header, result header and native implementation.</returns>
    private static (string Parameters, string Result, string Source) Render(IrType type, bool required = true,
        IrModel? model = null, IrParameter[]? parameters = null, string contentType = "application/json",
        string responseMedia = "application/json", IrModel[]? models = null, IrEnum[]? enums = null,
        IrResponseHeader[]? headers = null, bool sharedRules = false, string verb = "POST", IrResponse[]? responses = null)
    {
        var operation = new IrOperation
        {
            MethodName = "Save", Path = "/records", HttpMethod = verb,
            PathParameters = [], QueryParameters = parameters ?? [], HeaderParameters = parameters ?? [],
            RequestBody = verb is "HEAD" or "GET" ? null : new() { Type = type, IsRequired = required, ContentType = contentType },
            Responses = responses ?? [new() { StatusCode = "200", Type = type, ContentTypes = [responseMedia], Headers = headers ?? [] }]
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        IrModel[] declarations = models ?? (model is null ? [] : [model]);
        var document = new IrDocument
        {
            Metadata = new(), Clients = [client], Enums = enums ?? [], Models = declarations,
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = declarations.Select(declaration => declaration.Name).ToArray() }
        };
        var context = new IrDocumentContext(document);
        var naming = new UENamingConvention();
        var mapper = new UETypeMapper(naming, context);
        var options = new CppGenerationOptions();
        var result = new UEResultAstBuilder(mapper, naming, options, context);
        var arguments = new UEParamsAstBuilder(mapper, naming, options, context);
        var api = new UEApiAstBuilder(mapper, naming, options, result, context);
        var source = sharedRules ? new CppAstBuilder(options, context).BuildEndpointFiles(client, operation).Source
            : api.BuildEndpoint(client, operation).Source;
        var renderer = new CppAstRenderer();
        return (renderer.Render(arguments.Build(operation, client.Name)),
            renderer.Render(result.Build(operation, client.Name)), renderer.Render(source));
    }
}
