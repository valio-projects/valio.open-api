using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.Cpp.Ast.Builders;
using ValIO.Generators.Cpp.Ast.Renderers;
using ValIO.Generators.Cpp.Models;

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
        InOrder(source, "request.body." + suffix, "return MakeFulfilledPromise", "Client->Send(Request)");
        InOrder(source, "response.SuccessBody." + suffix, "Out.Response.MarkDeserializationError()", "Out.SuccessBody = MoveTemp");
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
    [TestCase("uint8", "0", "255", "TryGetInt32")]
    [TestCase("uint16", "0", "65535", "TryGetInt32")]
    [TestCase("ushort", "0", "65535", "TryGetInt32")]
    [TestCase("uint32", "0", "4294967295", "TryGetInt64")]
    [TestCase("int8", "-128", "127", "TryGetInt32")]
    [TestCase("sbyte", "-128", "127", "TryGetInt32")]
    [TestCase("int16", "-32768", "32767", "TryGetInt32")]
    [TestCase("short", "-32768", "32767", "TryGetInt32")]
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
        InOrder(source, "if (Request.ContentType != EValIOContentType::None)", "request.body.serialization");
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
        InOrder(source, "request.body.note.null_not_representable", "Invalid.MarkInvalidRequest()",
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
        InOrder(source, "Params.Body.GetValue()", "!URecordsSaveLibraryMatches0(RequestJson0)",
            "request.body.one_of", "SetJsonBodyFromProperty");
        InOrder(source, "GetBodyAsJsonValue()", "!URecordsSaveLibraryMatches0(JsonValue)",
            "response.SuccessBody.one_of", "JsonValueToProperty", "Out.SuccessBody = MoveTemp(DecodedBody)");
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
        source.Should().Contain("CandidateObject->TryGetField(TEXT(\"bark\"))")
            .And.Contain("CandidateObject->TryGetField(TEXT(\"purr\"))")
            .And.NotContain("Tag.Equals(TEXT(\"Dog\")").And.NotContain("Tag.Equals(TEXT(\"CatDto\")");
        InOrder(source, "VariantObject->TryGetField(TEXT(\"name\"))", "VariantObject->TryGetField(TEXT(\"kind\"))",
            "!TagValue.IsValid()", "TagValue->Type != EJson::String", "TagValue->AsString()",
            "Tag.Equals(TEXT(\"dog\"), ESearchCase::CaseSensitive) ? URecordsSaveLibraryMatches1(Candidate) : false",
            "Tag.Equals(TEXT(\"Cat\"), ESearchCase::CaseSensitive) ? URecordsSaveLibraryMatches2(Candidate) : false",
            "return Matches == 1;");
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
    /// <returns>The parameter header, result header and native implementation.</returns>
    private static (string Parameters, string Result, string Source) Render(IrType type, bool required = true,
        IrModel? model = null, IrParameter[]? parameters = null, string contentType = "application/json",
        string responseMedia = "application/json", IrModel[]? models = null, IrEnum[]? enums = null)
    {
        var operation = new IrOperation
        {
            MethodName = "Save", Path = "/records", HttpMethod = "POST",
            PathParameters = [], QueryParameters = parameters ?? [], HeaderParameters = parameters ?? [],
            RequestBody = new() { Type = type, IsRequired = required, ContentType = contentType },
            Responses = [new() { StatusCode = "200", Type = type, ContentTypes = [responseMedia] }]
        };
        var client = new IrClient { Name = "Records", Operations = [operation] };
        IrModel[] declarations = models ?? (model is null ? [] : [model]);
        var document = new IrDocument
        {
            Metadata = new(), Clients = [client], Enums = enums ?? [], Models = declarations,
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(),
                TopologicalOrder = declarations.Select(declaration => declaration.Name).ToArray() }
        };
        var builder = new CppAstBuilder(new CppGenerationOptions(), new IrDocumentContext(document));
        var renderer = new CppAstRenderer();
        return (renderer.Render(builder.BuildParamsHeader(operation, client.Name)),
            renderer.Render(builder.BuildResultHeader(operation, client.Name)),
            renderer.Render(builder.BuildEndpointFiles(client, operation).Source));
    }
}
