#include "Modules/ModuleManager.h"

IMPLEMENT_MODULE(FDefaultModuleImpl, WireProof)

#if WITH_DEV_AUTOMATION_TESTS

#include "Misc/AutomationTest.h"
#include "Request/ValIORequestBuilder.h"
#include "Serialization/ValIOJsonSerializer.h"
#include "UObject/StructOnScope.h"
#include "UObject/UnrealType.h"
#include "Rules/WIREPROOFRules.h"
#include "Rules/WIREPROOFRulesLibrary.h"
#include "Endpoints/WireProofDelete/WireProofDelete.h"
#include "Endpoints/WireProofRead/WireProofRead.h"
#include "Endpoints/WireProofUpload/WireProofUpload.h"
#include "Endpoints/WireProofWrite/WireProofWrite.h"

namespace WireProof
{
	static FValIOResponse Reply(int32 Status, const FString& Body = {})
	{
		FValIOResponse Response;
		Response.RequestStatus = EHttpRequestStatus::Succeeded;
		Response.StatusCode = Status;
		if (!Body.IsEmpty())
		{
			Response.ContentType = TEXT("application/json");
			const FTCHARToUTF8 Bytes(*Body);
			Response.BodyBytes.Append(reinterpret_cast<const uint8*>(Bytes.Get()), Bytes.Length());
		}
		return Response;
	}

	static FString Entry()
	{
		return TEXT(R"json({
			"key":"12345678-9abc-4def-8123-456789abcdef",
			"day":"2024-02-29", "timestamp":"2024-02-29T00:15:02.1234567+05:30",
			"interval":"PT0.0000001S", "ratio":1.0000000000000002,
			"step":0.75, "mode":"in-use", "code":404,
			"serial":18446744073709551615, "extra":{"nested":[null,false,"007"]},
			"samples":[-20,0,20], "choice":7, "selection":false, "note":null
		})json");
	}
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofArguments, "ValIO.Http.Generated.Arguments",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofArguments::RunTest(const FString&)
{
	FWireProofReadParams Params{};
	Params.Route.Key = TEXT("a/b?#");
	Params.Query.Tag = {TEXT("a b"), TEXT("a+b"), TEXT("a b")};
	Params.Headers.Proof = TEXT("READY");
	auto Build = [&Params]() { return UProbeWireProofReadLibrary::Build(Params).Build(); };
	TestEqual(TEXT("Schema default"), Params.Query.Limit, 8);
	TestTrue(TEXT("Optional default starts omitted"),
		Params.Query.ValIOOptionalPresence_Limit == EValIOFieldPresence::Missing && !Build().GetFullUrl().Contains(TEXT("limit=")));
	Params.Query.ValIOOptionalPresence_Limit = EValIOFieldPresence::Value;
	TestTrue(TEXT("Explicitly send the default"), Build().GetFullUrl().Contains(TEXT("limit=8")));
	Params.Query.ValIOOptionalPresence_Limit = EValIOFieldPresence::Missing;
	const auto Request = Build();
	TestTrue(TEXT("Request accepted"), Request.Validate() == EValIOErrorType::None);
	TestEqual(TEXT("Escaped segment, repeated tags in order, omitted limit"), Request.GetFullUrl(),
		FString(TEXT("/v1/records/a%2Fb%3F%23?tag=a%20b&tag=a%2Bb&tag=a%20b")));
	TestEqual(TEXT("Declared header"), Request.GetHeader(TEXT("Proof")), FString(TEXT("READY")));
	TestEqual(TEXT("Stable operation"), Request.TraceOperationId.ToString(), FString(TEXT("WireProofRead")));
	TestEqual(TEXT("Unexpanded template"), Request.TraceRouteTemplate.ToString(), FString(TEXT("/v1/records/{key}")));

	Params.Query.ValIOOptionalPresence_Limit = EValIOFieldPresence::Null;
	TestTrue(TEXT("No JSON null in query"), Build().Validate() == EValIOErrorType::InvalidRequest);
	Params.Query.ValIOOptionalPresence_Limit = EValIOFieldPresence::Value;
	Params.Query.Limit = 0;
	TestTrue(TEXT("Explicit zero"), Build().GetFullUrl().Contains(TEXT("limit=0")));
	for (const int32 Limit : {-2, 3, 102})
	{
		Params.Query.Limit = Limit;
		TestTrue(FString::Printf(TEXT("Reject limit %d"), Limit), Build().Validate() == EValIOErrorType::InvalidRequest);
	}
	Params.Query.Limit = 100;
	TestTrue(TEXT("Inclusive maximum"), Build().Validate() == EValIOErrorType::None);
	for (const TCHAR* Header : {TEXT("AB"), TEXT("ABCDEFGHIJ"), TEXT("Abc")})
	{
		Params.Headers.Proof = Header;
		TestTrue(FString::Printf(TEXT("Reject header %s"), Header), Build().Validate() == EValIOErrorType::InvalidRequest);
	}
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofRoundTrip, "ValIO.Http.Generated.RoundTrip",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofRoundTrip::RunTest(const FString&)
{
	const auto Result = UProbeWireProofReadLibrary::Parse(WireProof::Reply(200, WireProof::Entry()));
	if (!TestTrue(TEXT("Decode response DTO"), Result.IsSuccess())) return false;
	const auto& Body = Result.SuccessBody;
	uint64 Serial = 0;
	TestTrue(TEXT("Exact JSON integer"), Body.Serial.TryGetUInt64(Serial) && Serial == MAX_uint64);
	TestTrue(TEXT("Double precision"), Body.Ratio == 1.0000000000000002);
	TestTrue(TEXT("Array order"), Body.Samples == TArray<int32>{-20, 0, 20});
	TestTrue(TEXT("Dynamic object"), Body.Extra.GetType() == EValIOJsonType::Object);
	TestTrue(TEXT("oneOf integer"), Body.Choice.GetType() == EValIOJsonType::Number);
	TestTrue(TEXT("anyOf boolean"), Body.Selection.GetType() == EValIOJsonType::Boolean);
	TestEqual(TEXT("Punctuated enum"), Body.Mode.ToWireString(), FString(TEXT("in-use")));
	TestEqual(TEXT("Numeric enum"), Body.Code.ToJsonString(), FString(TEXT("404")));

	FWireProofWriteParams Write{};
	TestEqual(TEXT("Model default"), Write.Body.Label, FString(TEXT("ready")));
	TestTrue(TEXT("Optional model default starts omitted"),
		Write.Body.ValIOOptionalPresenceX_6C6162656C_Label == EValIOFieldPresence::Missing);
	Write.Body = Body;
	const auto Request = UProbeWireProofWriteLibrary::Build(Write).Build();
	if (!TestTrue(TEXT("Encode response DTO"), Request.Validate() == EValIOErrorType::None)) return false;
	const auto Json = FValIOJsonSerializer::ParseObject(Request.BodyBytes);
	if (!TestTrue(TEXT("Serialized object"), Json.IsValid())) return false;
	TestTrue(TEXT("Absent optional overrides default"), !Json->HasField(TEXT("label")));
	TestTrue(TEXT("Explicit null"), Json->HasTypedField<EJson::Null>(TEXT("note")));
	TestEqual(TEXT("No companion fields on wire"), Json->Values.Num(), 14);
	Serial = 0;
	TestTrue(TEXT("Exact unsigned wire number"),
		FValIOJsonSerializer::TryGetUInt64(Json->TryGetField(TEXT("serial")), Serial) && Serial == MAX_uint64);
	double Ratio = 0;
	TestTrue(TEXT("Double precision on wire"),
		FValIOJsonSerializer::TryGetDouble(Json->TryGetField(TEXT("ratio")), Ratio) && Ratio == Body.Ratio);
	FString Text;
	TestTrue(TEXT("String enum on wire"), Json->TryGetStringField(TEXT("mode"), Text) && Text == TEXT("in-use"));
	TestTrue(TEXT("Integer enum on wire"), Json->HasTypedField<EJson::Number>(TEXT("code")) &&
		Json->GetNumberField(TEXT("code")) == 404);
	TestTrue(TEXT("Hyphenated UUID"), Json->TryGetStringField(TEXT("key"), Text) &&
		Text == TEXT("12345678-9abc-4def-8123-456789abcdef"));
	TestTrue(TEXT("Calendar date"), Json->TryGetStringField(TEXT("day"), Text) && Text == TEXT("2024-02-29"));
	TestTrue(TEXT("Timestamp with offset"), Json->TryGetStringField(TEXT("timestamp"), Text) &&
		Text == TEXT("2024-02-29T00:15:02.1234567+05:30"));
	TestTrue(TEXT("Duration at tick precision"), Json->TryGetStringField(TEXT("interval"), Text) && Text == TEXT("PT0.0000001S"));
	bool Selection = true;
	TestTrue(TEXT("Boolean false preserved"), Json->TryGetBoolField(TEXT("selection"), Selection) && !Selection);
	TestTrue(TEXT("Dynamic child array"), Json->HasTypedField<EJson::Object>(TEXT("extra")) &&
		Json->GetObjectField(TEXT("extra"))->HasTypedField<EJson::Array>(TEXT("nested")));
	Write.Body.Label = FWIREPROOFRules::WireProofEntry_Label_DefaultValue;
	Write.Body.ValIOOptionalPresenceX_6C6162656C_Label = EValIOFieldPresence::Value;
	const auto Explicit = UProbeWireProofWriteLibrary::Build(Write).Build();
	const auto WithDefault = FValIOJsonSerializer::ParseObject(Explicit.BodyBytes);
	TestTrue(TEXT("Explicitly serialize the model default"), WithDefault &&
		WithDefault->TryGetStringField(TEXT("label"), Text) && Text == TEXT("ready"));

	FWireProofDeleteParams Delete{};
	Delete.Key = Body.Key;
	const auto Removal = UProbeWireProofDeleteLibrary::Build(Delete).Build();
	TestEqual(TEXT("UUID in route"), Removal.GetFullUrl(), TEXT("/v1/records/") + Body.Key.ToString(EGuidFormats::DigitsWithHyphens));
	TestTrue(TEXT("No-content operation"), UProbeWireProofDeleteLibrary::Parse(WireProof::Reply(204)).IsSuccess());
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofValidation, "ValIO.Http.Generated.Validation",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofValidation::RunTest(const FString&)
{
	const FValIOResponse Empty = WireProof::Reply(204);
	TestTrue(TEXT("Declared empty response is accepted"), UProbeWireProofReadLibrary::Parse(Empty).IsSuccess());
	const auto Undeclared = UProbeWireProofReadLibrary::Parse(WireProof::Reply(202));
	TestTrue(TEXT("Undocumented success cannot return an empty model"),
		!Undeclared.IsSuccess() && Undeclared.StatusCode == 202 &&
		Undeclared.ValidationError == TEXT("response.unexpected_status"));
	TestFalse(TEXT("A 204-only endpoint also checks the status"),
		UProbeWireProofDeleteLibrary::Parse(WireProof::Reply(200)).IsSuccess());
	auto Parse = [](const FString& Text) { return UProbeWireProofReadLibrary::Parse(WireProof::Reply(200, Text)); };
	const auto Alternate = Parse(WireProof::Entry()
		.Replace(TEXT("\"choice\":7"), TEXT("\"choice\":\"7\""))
		.Replace(TEXT("\"selection\":false"), TEXT("\"selection\":\"false\""))
		.Replace(TEXT("\"note\":null"), TEXT("\"note\":\"\", \"label\":\"ok\"")));
	if (!TestTrue(TEXT("Alternate union branches"), Alternate.IsSuccess())) return false;
	FWireProofWriteParams Write{};
	Write.Body = Alternate.SuccessBody;
	const auto Encoded = UProbeWireProofWriteLibrary::Build(Write).Build();
	const auto Json = FValIOJsonSerializer::ParseObject(Encoded.BodyBytes);
	if (!TestTrue(TEXT("Encode alternate representation"), Json.IsValid())) return false;
	FString Text;
	TestTrue(TEXT("Empty string retained"), Json->TryGetStringField(TEXT("note"), Text) && Text.IsEmpty());
	TestTrue(TEXT("oneOf string retained"), Json->TryGetStringField(TEXT("choice"), Text) && Text == TEXT("7"));
	TestTrue(TEXT("anyOf string retained"), Json->TryGetStringField(TEXT("selection"), Text) && Text == TEXT("false"));

	// Each mutation starts with the same valid DTO. Replacing the body must not clear a schema error.
	auto Reject = [this, &Alternate](const TCHAR* Name, auto Mutate)
	{
		FWireProofWriteParams Invalid{};
		Invalid.Body = Alternate.SuccessBody;
		Mutate(Invalid.Body);
		auto Builder = UProbeWireProofWriteLibrary::Build(Invalid);
		TestTrue(Name, Builder.SetJsonBody(TEXT("{}")).Build().Validate() == EValIOErrorType::InvalidRequest);
	};
	Reject(TEXT("exclusiveMinimum"), [](auto& Value) { Value.Ratio = 0.0; });
	Reject(TEXT("multipleOf"), [](auto& Value) { Value.Step = 0.375; });
	Reject(TEXT("minLength"), [](auto& Value) { Value.Label = TEXT("x"); });
	Reject(TEXT("minItems"), [](auto& Value) { Value.Samples.Reset(); });
	Reject(TEXT("maxItems"), [](auto& Value) { Value.Samples = {1, 2, 3, 4, 5}; });
	Reject(TEXT("uniqueItems"), [](auto& Value) { Value.Samples = {1, 2, 1}; });
	Reject(TEXT("Array element range"), [](auto& Value) { Value.Samples = {21}; });
	Reject(TEXT("Invalid calendar date"), [](auto& Value) { Value.Day = TEXT("2023-02-29"); });
	Reject(TEXT("Invalid duration"), [](auto& Value) { Value.Interval = TEXT("PT"); });
	Reject(TEXT("Invalid anyOf"), [](auto& Value) { Value.Selection = FValIOJsonValue::FromInt64(42); });

	struct FMutation { const TCHAR* Original; const TCHAR* Replacement; };
	for (const FMutation Change : {
		FMutation{TEXT("\"day\""), TEXT("\"missing\"")},
		FMutation{TEXT("18446744073709551615"), TEXT("18446744073709551616")},
		FMutation{TEXT("0.75"), TEXT("0.375")},
		FMutation{TEXT("in-use"), TEXT("invalid-mode")},
		FMutation{TEXT("404"), TEXT("\"404\"")},
		FMutation{TEXT("[-20,0,20]"), TEXT("[1,1]")},
		FMutation{TEXT("\"choice\":7"), TEXT("\"choice\":{}")},
		FMutation{TEXT("\"selection\":false"), TEXT("\"selection\":5")}})
	{
		const auto Invalid = Parse(WireProof::Entry().Replace(Change.Original, Change.Replacement));
		TestTrue(FString::Printf(TEXT("Reject response field %s"), Change.Original),
			!Invalid.IsSuccess() && Invalid.Response.GetErrorType() == EValIOErrorType::DeserializationError &&
			!Invalid.ValidationError.IsEmpty() && Invalid.StatusCode == 200);
	}
	TestFalse(TEXT("Empty 200 cannot supply a DTO"), Parse(TEXT("")).IsSuccess());
	TestTrue(TEXT("Declared 204 skips the 200 decoder"), UProbeWireProofReadLibrary::Parse(WireProof::Reply(204)).IsSuccess());
	const auto Failure = UProbeWireProofReadLibrary::Parse(WireProof::Reply(400,
		TEXT(R"json({"error":{"code":"BAD_FILTER","message":"Unknown tag"}})json")));
	TestTrue(TEXT("Typed HTTP error"), !Failure.IsSuccess() && Failure.StatusCode == 400 &&
		Failure.Response.GetErrorType() == EValIOErrorType::HttpError && Failure.ValidationError.IsEmpty() &&
		Failure.Body400.Error.Code == TEXT("BAD_FILTER") && Failure.Body400.Error.Message == TEXT("Unknown tag"));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofMultipart, "ValIO.Http.Generated.Multipart",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofMultipart::RunTest(const FString&)
{
	FWireProofUploadParams Params{};
	Params.Route.Key = TEXT("a/b");
	Params.Form.File = {0, 0xff, 13, 10, 0x7f};
	Params.Form.FileName = TEXT("proof.bin");
	Params.Form.MimeType = TEXT("application/x-wireproof");
	Params.Form.Caption = TEXT("x + & y");
	const auto Request = UProbeWireProofUploadLibrary::Build(Params).Build();
	if (!TestTrue(TEXT("Valid multipart"), Request.Validate() == EValIOErrorType::None)) return false;
	TestEqual(TEXT("Upload route"), Request.GetFullUrl(), FString(TEXT("/v1/records/a%2Fb/file")));
	const auto Caption = UWIREPROOFRulesLibrary::GetWireProofUploadFormModel_CaptionRules();
	TestTrue(TEXT("Multipart caption length exposed in Blueprint"), Caption.bHasMaxLength &&
		Caption.MaxLength == FWIREPROOFRules::WireProofUploadFormModel_Caption_MaxLength && Caption.MaxLength == 12);
	Params.Form.Caption = FString::ChrN(Caption.MaxLength + 1, 'a');
	TestTrue(TEXT("Multipart caption uses the same limit"),
		UProbeWireProofUploadLibrary::Build(Params).Build().Validate() == EValIOErrorType::InvalidRequest);
	FString Boundary = Request.GetContentTypeString();
	if (!TestTrue(TEXT("Boundary parameter"), Boundary.RemoveFromStart(TEXT("multipart/form-data; boundary=")) &&
		!Boundary.IsEmpty())) return false;

	// Binary data can contain both embedded NULs and invalid UTF-8. Match framed bytes directly.
	const auto& Bytes = Request.BodyBytes;
	auto Contains = [&Bytes](const FString& Prefix, const TArray<uint8>& Payload = {})
	{
		const FTCHARToUTF8 Header(*Prefix);
		const int32 Size = Header.Length() + Payload.Num();
		for (int32 Offset = 0; Offset <= Bytes.Num() - Size; ++Offset)
		{
			if (FMemory::Memcmp(Bytes.GetData() + Offset, Header.Get(), Header.Length()) == 0 &&
				(Payload.IsEmpty() || FMemory::Memcmp(Bytes.GetData() + Offset + Header.Length(),
					Payload.GetData(), Payload.Num()) == 0)) return true;
		}
		return false;
	};
	TestTrue(TEXT("File metadata and unmodified bytes"), Contains(TEXT("--") + Boundary +
		TEXT("\r\nContent-Disposition: form-data; name=\"file\"; filename=\"proof.bin\"\r\n")
		TEXT("Content-Type: application/x-wireproof\r\n\r\n"), Params.Form.File));
	TestTrue(TEXT("Text field"), Contains(TEXT("name=\"caption\"\r\n")) && Contains(TEXT("\r\n\r\nx + & y\r\n")));
	TestTrue(TEXT("Closing delimiter"), Contains(TEXT("\r\n--") + Boundary + TEXT("--\r\n")));
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofGeneratedRulesTest, "ValIO.Http.Generated.Rules",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofGeneratedRulesTest::RunTest(const FString&)
{
	using FNative = FWIREPROOFRules;
	using FNodes = UWIREPROOFRulesLibrary;
	TestEqual(TEXT("Label constant"), FString(FNative::WireProofEntry_Label_DefaultValue), FString(TEXT("ready")));
	TestTrue(TEXT("Query constant"), FNative::WireProofRead_Query_Limit_DefaultValue == 8);
	TestEqual(TEXT("Typed Blueprint pin for query limit"), FNodes::GetWireProofRead_Query_LimitDefaultValue(), 8);
	TestTrue(TEXT("Typed Blueprint pin for model label"),
		FNodes::GetWireProofEntry_LabelDefaultValue() == FNative::WireProofEntry_Label_DefaultValue);
	TestNotNull(TEXT("The default getter is reflected"),
		FNodes::StaticClass()->FindFunctionByName(TEXT("GetWireProofRead_Query_LimitDefaultValue")));
	TestEqual(TEXT("Header constant"), FString(FNative::WireProofRead_Header_Proof_Pattern), FString(TEXT("^[A-Z]+$")));

	const auto Priority = FNodes::GetWireProofEntry_PriorityRules();
	TestTrue(TEXT("Wire bounds and schema restrictions remain independent"), Priority.bHasFormatRange &&
		Priority.FormatMin == MIN_uint16 && Priority.FormatMax == MAX_uint16 &&
		Priority.bHasMin && Priority.Min == 1 && !Priority.bHasMax);
	const auto Note = FNodes::GetWireProofEntry_NoteRules();
	TestTrue(TEXT("Explicit JSON null differs from no declared default"), Note.bNullable &&
		Note.bHasDefault && Note.DefaultValue.IsNull() && FNodes::GetWireProofEntry_NoteDefaultValue().IsNull());
	const auto Visible = FNodes::GetWireProofEntry_VisibleRules();
	bool bVisible = true;
	TestTrue(TEXT("False is a typed default"), Visible.bHasDefault &&
		UValIOFieldRulesLibrary::TryGetDefaultBool(Visible, bVisible) && !bVisible &&
		!FNodes::GetWireProofEntry_VisibleDefaultValue());
	const auto Caption = FNodes::GetWireProofEntry_CaptionRules();
	TestTrue(TEXT("Empty text is an explicit default"), Caption.bHasDefault &&
		FNodes::GetWireProofEntry_CaptionDefaultValue().IsEmpty());
	TestTrue(TEXT("Typed UUID default"), FNodes::GetWireProofEntry_ExternalIdDefaultValue() ==
		FGuid(0x12345678u, 0x9abc4defu, 0x81234567u, 0x89abcdefu));
	TestTrue(TEXT("Exact signed limit and default"), FNodes::GetWireProofEntry_SequenceDefaultValue() == MIN_int64 &&
		FNodes::GetWireProofEntry_SequenceRules().MinExact == TEXT("-9223372036854775808"));
	uint64 Revision = 0;
	TestTrue(TEXT("Unsigned max stays exact through JSON"), FNodes::GetWireProofEntry_RevisionRules().MaxExact ==
		TEXT("18446744073709551615") && FNodes::GetWireProofEntry_RevisionDefaultValue().TryGetUInt64(Revision) &&
		Revision == MAX_uint64);
	TestEqual(TEXT("Array default preserves order"), FNodes::GetWireProofEntry_SamplesPresetDefaultValue().ToJsonString(),
		FString(TEXT("[0,7]")));

	const auto Label = FNodes::GetWireProofEntry_LabelRules();
	FString Text;
	TestTrue(TEXT("Blueprint string default"), Label.Name == TEXT("label") && !Label.bRequired && !Label.bNullable &&
		Label.bHasMinLength && Label.MinLength == 2 && Label.bHasMaxLength && Label.MaxLength == 8 &&
		UValIOFieldRulesLibrary::TryGetDefaultString(Label, Text) && Text == FNative::WireProofEntry_Label_DefaultValue);
	const auto PathKey = FNodes::GetWireProofRead_Path_KeyRules();
	TestTrue(TEXT("Plain route value exposes required independently of format and range"),
		PathKey.Name == TEXT("key") && PathKey.bRequired && !PathKey.bNullable && !PathKey.bHasDefault &&
		!PathKey.bHasMinLength && !PathKey.bHasMaxLength);
	const auto Tags = FNodes::GetWireProofRead_Query_TagRules();
	TestTrue(TEXT("Required collection needs no synthetic item limit"),
		Tags.bRequired && !Tags.bNullable && !Tags.bHasMinItems && !Tags.bHasMaxItems);
	const auto Proof = FNodes::GetWireProofRead_Header_ProofRules();
	TestTrue(TEXT("Blueprint required header"), Proof.Name.Equals(TEXT("Proof"), ESearchCase::CaseSensitive) &&
		Proof.bRequired && !Proof.bHasDefault && Proof.bHasPattern && Proof.Pattern == FNative::WireProofRead_Header_Proof_Pattern);
	const auto Limit = FNodes::GetWireProofRead_Query_LimitRules();
	int64 Default = 0;
	TestTrue(TEXT("Blueprint query bounds and default"), Limit.Name == TEXT("limit") && Limit.Format == TEXT("int32") &&
		Limit.bHasMin && Limit.Min == 0.0 && Limit.bHasMax && Limit.Max == 100.0 &&
		Limit.bHasMultipleOf && Limit.MultipleOfExact == TEXT("2") &&
		UValIOFieldRulesLibrary::TryGetDefaultInt64(Limit, Default) && Default == FNative::WireProofRead_Query_Limit_DefaultValue);

	// Execute the UHT thunk as a Blueprint call would, using the reflected return property.
	UClass* Library = FNodes::StaticClass();
	UFunction* Getter = Library->FindFunctionByName(TEXT("GetWireProofRead_Query_LimitRules"));
	if (!TestTrue(TEXT("Pure native rule getter"), Getter && Getter->NumParms == 1 &&
		Getter->HasAllFunctionFlags(FUNC_Static | FUNC_BlueprintPure | FUNC_Native))) return false;
	const auto* Result = CastField<FStructProperty>(Getter->GetReturnProperty());
	if (!TestTrue(TEXT("Rule return type"), Result && Result->Struct == FValIOFieldRules::StaticStruct())) return false;
	FStructOnScope Arguments(Getter);
	Library->GetDefaultObject()->ProcessEvent(Getter, Arguments.GetStructMemory());
	const auto* Reflected = Result->ContainerPtrToValuePtr<FValIOFieldRules>(Arguments.GetStructMemory());
	Default = 0;
	TestTrue(TEXT("Default survives reflection"), Reflected->Name == Limit.Name &&
		UValIOFieldRulesLibrary::TryGetDefaultInt64(*Reflected, Default) && Default == 8);
	return true;
}

#endif // WITH_DEV_AUTOMATION_TESTS
