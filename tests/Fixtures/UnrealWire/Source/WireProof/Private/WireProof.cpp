#include "Modules/ModuleManager.h"

IMPLEMENT_MODULE(FDefaultModuleImpl, WireProof)

#if WITH_DEV_AUTOMATION_TESTS

#include "Blueprint/UValIORequestBuilder.h"
#include "Blueprint/ValIOBlueprintLibrary.h"
#include "Client/ValIOClient.h"
#include "Client/ValIOClientBuilder.h"
#include "Interceptor/IValIOInterceptor.h"
#include "Interceptor/ValIOInterceptorChain.h"
#include "Misc/AutomationTest.h"
#include "Request/ValIORequestBuilder.h"
#include "Serialization/ValIOJsonSerializer.h"
#include "Trace/ValIOOpenTelemetry.h"
#include "Transport/ValIOMockTransport.h"
#include "UObject/StructOnScope.h"
#include "UObject/UnrealType.h"
#include "Rules/WIREPROOFRules.h"
#include "Rules/WIREPROOFRulesLibrary.h"
#include "Endpoints/WireProofDelete/WireProofDelete.h"
#include "Endpoints/WireProofExport/WireProofExport.h"
#include "Endpoints/WireProofFields/WireProofFields.h"
#include "Endpoints/WireProofRead/WireProofRead.h"
#include "Endpoints/WireProofText/WireProofText.h"
#include "Endpoints/WireProofUpload/WireProofUpload.h"
#include "Endpoints/WireProofWrite/WireProofWrite.h"

namespace WireProof
{
	static TArray<uint8> Utf8(const FString& Text)
	{
		const FTCHARToUTF8 Bytes(*Text, Text.Len() + 1);
		return TArray<uint8>(reinterpret_cast<const uint8*>(Bytes.Get()), Bytes.Length());
	}

	static FValIOResponse Reply(int32 Status, const FString& Body = {})
	{
		FValIOResponse Response;
		Response.RequestStatus = EHttpRequestStatus::Succeeded;
		Response.StatusCode = Status;
		if (!Body.IsEmpty())
		{
			Response.ContentType = TEXT("application/json");
			Response.BodyBytes = Utf8(Body);
		}
		return Response;
	}

	static FValIOResponse ExportReply(int32 Status)
	{
		auto Response = Reply(Status);
		Response.AddHeader(TEXT("x-request-id"), TEXT("12345678-9abc-4def-8123-456789abcdef"));
		Response.AddHeader(TEXT("X-TRACE-ID"), TEXT("a123456789abcdef"));
		if (Status == 200)
		{
			Response.ContentType = TEXT("application/octet-stream");
			Response.BodyBytes = {0, 0xff, '\r', '\n', 0x80, 0};
		}
		else
		{
			if (Status == 409) Response.AddHeader(TEXT("X-Conflict"), TEXT("pending"));
			Response.ContentType = TEXT("application/problem+json");
			Response.BodyBytes = Utf8(FString::Printf(
				TEXT("{\"code\":\"NotReady\",\"title\":\"Try later\",\"status\":%d}"), Status));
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
	Params.Query.Folder = TEXT("a b+c&d");
	Params.Headers.XUploadId = FGuid(0x12345678u, 0x9abc4defu, 0x81234567u, 0x89abcdefu);
	Params.Form.File = {0, 0xff, 13, 10, 0x7f};
	Params.Form.FileName = TEXT("proof.bin");
	Params.Form.MimeType = TEXT("application/x-wireproof");
	Params.Form.Caption = TEXT("x + & y");
	const auto Request = UProbeWireProofUploadLibrary::Build(Params).Build();
	if (!TestTrue(TEXT("Valid multipart"), Request.Validate() == EValIOErrorType::None)) return false;
	TestEqual(TEXT("Upload route"), Request.Url, FString(TEXT("/v1/records/a%2Fb/file")));
	TestEqual(TEXT("Upload query"), Request.GetFullUrl(), FString(TEXT("/v1/records/a%2Fb/file?folder=a%20b%2Bc%26d")));
	TestEqual(TEXT("Upload header"), Request.GetHeader(TEXT("X-Upload-Id")), Params.Headers.XUploadId.ToString(EGuidFormats::DigitsWithHyphens));
	const auto Receipt = WireProof::Reply(201, TEXT("{\"key\":\"12345678-9abc-4def-8123-456789abcdef\",\"size\":5}"));
	const auto Mock = MakeShared<FValIOMockTransport>();
	Mock->Expect([&](const FValIORequest& Input)
	{
		return Input.Verb == EValIOHttpVerb::Post && Input.GetFullUrl() == Request.GetFullUrl() &&
			Input.GetHeader(TEXT("x-upload-id")) == Request.GetHeader(TEXT("X-Upload-Id")) &&
			Input.GetContentTypeString().StartsWith(TEXT("multipart/form-data; boundary=")) && !Input.BodyBytes.IsEmpty();
	}, Receipt);
	const auto Client = FValIOClientBuilder().SetTransport(Mock).Build();
	auto Pending = UProbeWireProofUploadLibrary::Send(Client, Params);
	if (!TestTrue(TEXT("Generated multipart send"), Pending.IsReady() && Mock->VerifyExpectations().IsEmpty())) return false;
	const auto Created = Pending.Get();
	TestTrue(TEXT("JSON receipt for the unmodified upload"), Created.IsSuccess() && Created.StatusCode == 201 &&
		Created.SuccessBody.Key == Params.Headers.XUploadId && Created.SuccessBody.Size == Params.Form.File.Num());
	TestTrue(TEXT("Upload still accepts no content"), UProbeWireProofUploadLibrary::Parse(WireProof::Reply(204)).IsSuccess());
	auto InvalidReceipt = Receipt;
	InvalidReceipt.BodyBytes = WireProof::Utf8(TEXT("{\"key\":\"12345678-9abc-4def-8123-456789abcdef\",\"size\":-1}"));
	const auto Rejected = UProbeWireProofUploadLibrary::Parse(InvalidReceipt);
	TestTrue(TEXT("Invalid receipt does not partially assign its key"),
		!Rejected.IsSuccess() && Rejected.ValidationError == TEXT("response.SuccessBody.size.minimum") &&
		!Rejected.SuccessBody.Key.IsValid());
	Params.Query.Folder.Reset();
	TestTrue(TEXT("Upload validates its query before serializing multipart"),
		UProbeWireProofUploadLibrary::Build(Params).Build().Validate() == EValIOErrorType::InvalidRequest);
	Params.Query.Folder = TEXT("a b+c&d");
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

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofExportTest, "ValIO.Http.Generated.JsonToBinary",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofExportTest::RunTest(const FString&)
{
	const auto Read = UProbeWireProofReadLibrary::Parse(WireProof::Reply(200, WireProof::Entry()));
	if (!TestTrue(TEXT("Export source DTO"), Read.IsSuccess())) return false;
	FWireProofExportParams Params{};
	Params.Body = Read.SuccessBody;
	const auto Download = WireProof::ExportReply(200);
	const auto Mock = MakeShared<FValIOMockTransport>();
	Mock->Expect([](const FValIORequest& Input)
	{
		const auto Object = FValIOJsonSerializer::ParseObject(Input.BodyBytes);
		uint64 Serial = 0;
		return Input.Verb == EValIOHttpVerb::Post && Input.GetFullUrl() == TEXT("/v1/export") &&
			Input.ContentType == EValIOContentType::Json && Object && Object->Values.Num() == 14 &&
			Object->HasTypedField<EJson::Null>(TEXT("note")) &&
			FValIOJsonSerializer::TryGetUInt64(Object->TryGetField(TEXT("serial")), Serial) && Serial == MAX_uint64;
	}, Download);
	const auto Client = FValIOClientBuilder().SetTransport(Mock).Build();
	auto Pending = UProbeWireProofExportLibrary::Send(Client, Params);
	if (!TestTrue(TEXT("Generated client sent the JSON representation"),
		Pending.IsReady() && Mock->VerifyExpectations().IsEmpty())) return false;
	const auto Result = Pending.Get();
	TestTrue(TEXT("Raw binary response survives the generated client without text conversion"),
		Result.IsSuccess() && Result.StatusCode == 200 && Result.ValidationError.IsEmpty() &&
		Result.SuccessBody == Download.BodyBytes && Result.Response.BodyBytes == Download.BodyBytes &&
		Result.Response.GetBodyAsString().IsEmpty() && Result.Response.GetRequestId() == Params.Body.Key);
	// The same success status can return an entirely different representation.
	auto Receipt = WireProof::ExportReply(200);
	Receipt.ContentType = TEXT("Application/Json; charset=utf-8");
	Receipt.BodyBytes = WireProof::Utf8(WireProof::Entry());
	const auto JsonReceipt = UProbeWireProofExportLibrary::Parse(Receipt);
	TestTrue(TEXT("JSON is decoded only into its reflected receipt slot"),
		JsonReceipt.IsSuccess() && JsonReceipt.SuccessBody.IsEmpty() &&
		JsonReceipt.Body200AsApplicationJson.Key == Params.Body.Key && JsonReceipt.Body200AsTextPlain.IsEmpty());
	auto Notice = WireProof::ExportReply(200);
	Notice.ContentType = TEXT("text/plain; charset=utf-8");
	Notice.BodyBytes = WireProof::Utf8(TEXT("ready"));
	const auto TextNotice = UProbeWireProofExportLibrary::Parse(Notice);
	TestTrue(TEXT("Text has a separate reflected slot"), TextNotice.IsSuccess() &&
		TextNotice.Body200AsTextPlain == TEXT("ready") && TextNotice.SuccessBody.IsEmpty());
	auto Unknown = WireProof::ExportReply(200);
	Unknown.ContentType = TEXT("image/png");
	const auto InvalidMedia = UProbeWireProofExportLibrary::Parse(Unknown);
	TestTrue(TEXT("An unknown media type keeps its bytes without publishing a typed result"),
		!InvalidMedia.IsSuccess() && InvalidMedia.Response.BodyBytes == Download.BodyBytes &&
		InvalidMedia.SuccessBody.IsEmpty() && InvalidMedia.ValidationError == TEXT("response.SuccessBody.unsupported_media_type"));
	auto Interrupted = Download;
	Interrupted.FailureReason = EHttpFailureReason::TimedOut;
	Interrupted.Headers.Reset();
	const auto Partial = UProbeWireProofExportLibrary::Parse(Interrupted);
	TestTrue(TEXT("Interrupted status bypasses header validation and typed body delivery"),
		!Partial.IsSuccess() && Partial.StatusCode == 200 && Partial.Response.ToError().IsTimeout() &&
		Partial.ValidationError.IsEmpty() && Partial.SuccessBody.IsEmpty() && Partial.Response.BodyBytes == Download.BodyBytes);
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofHeadersTest, "ValIO.Http.Generated.StatusHeaders",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofHeadersTest::RunTest(const FString&)
{
	using Endpoint = UProbeWireProofExportLibrary;
	for (const int32 Status : {200, 409, 422, 503})
	{
		const auto Valid = WireProof::ExportReply(Status);
		auto ExpectRejection = [this, Status](const FValIOResponse& Input, const FString& Diagnostic)
		{
			const auto Result = Endpoint::Parse(Input);
			const auto Error = Result.Response.ToError();
			TestTrue(FString::Printf(TEXT("HTTP %d rejects %s before assigning a payload"), Status, *Diagnostic),
				!Result.IsSuccess() && Result.StatusCode == Status && Error.StatusCode == Status &&
				Error.Type == (Status == 200 ? EValIOErrorType::DeserializationError : EValIOErrorType::HttpError) &&
				Result.ValidationError.Equals(Diagnostic, ESearchCase::CaseSensitive) &&
				Result.Response.ValidationError == Diagnostic && Error.ValidationError == Diagnostic &&
				Result.SuccessBody.IsEmpty() && Result.Body409.Code.IsEmpty() && Result.Body4XX.Code.IsEmpty() &&
				Result.BodyDefault.Code.IsEmpty() && Result.Response.BodyBytes == Input.BodyBytes);
		};
		for (const FString& Header : {FString(TEXT("X-Request-Id")), FString(TEXT("X-Trace-Id"))})
		{
			const FString Prefix = TEXT("response.header.") + Header;
			auto Missing = Valid;
			Missing.Headers.Remove(Header);
			ExpectRejection(Missing, Prefix + TEXT(".missing"));
			auto Repeated = Valid;
			Repeated.AddHeader(Header, Valid.GetHeader(Header));
			ExpectRejection(Repeated, Prefix + TEXT(".repeated"));
		}
		auto BadGuid = Valid;
		BadGuid.Headers.Add(TEXT("X-Request-Id"), TEXT("123456789abc4def8123456789abcdef"));
		ExpectRejection(BadGuid, TEXT("response.header.X-Request-Id.invalid_guid"));
		auto BadTrace = Valid;
		BadTrace.Headers.Add(TEXT("X-Trace-Id"), TEXT("a123456789abcdeg"));
		ExpectRejection(BadTrace, TEXT("response.header.X-Trace-Id.pattern"));
		if (Status == 200) continue;

		if (Status == 409)
		{
			auto MissingConflict = Valid;
			MissingConflict.Headers.Remove(TEXT("X-Conflict"));
			ExpectRejection(MissingConflict, TEXT("response.header.X-Conflict.missing"));
		}
		const auto Result = Endpoint::Parse(Valid);
		const auto& Problem = Status == 409 ? Result.Body409 : Status == 422 ? Result.Body4XX : Result.BodyDefault;
		TestTrue(FString::Printf(TEXT("HTTP %d selects exactly one problem field"), Status),
			Result.Response.ToError().IsHttpError() && Result.ValidationError.IsEmpty() &&
			Problem.Code == TEXT("NotReady") && Problem.Title == TEXT("Try later") && Problem.Status == Status &&
			Result.Body409.Code.IsEmpty() == (Status != 409) && Result.Body4XX.Code.IsEmpty() == (Status != 422) &&
			Result.BodyDefault.Code.IsEmpty() == (Status != 503));
		auto BadProblem = Valid;
		BadProblem.BodyBytes = WireProof::Utf8(TEXT("{\"code\":\"NotReady\",\"title\":\"Try later\",\"status\":399}"));
		const TCHAR* Field = Status == 409 ? TEXT("Body409") : Status == 422 ? TEXT("Body4XX") : TEXT("BodyDefault");
		ExpectRejection(BadProblem, FString::Printf(TEXT("response.%s.status.minimum"), Field));
	}
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofFormAndTextTest, "ValIO.Http.Generated.FormAndText",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofFormAndTextTest::RunTest(const FString&)
{
	FWireProofFieldsParams Fields{};
	Fields.Body.Tag = {TEXT("a b+c&="), TEXT(""), TEXT("\u0416")};
	Fields.Body.Active = false;
	Fields.Body.Count = 0;
	const auto Form = UProbeWireProofFieldsLibrary::Build(Fields).Build();
	TestTrue(TEXT("URL-encoded form preserves repeated names, spaces, plus, empty, false and zero"),
		Form.Validate() == EValIOErrorType::None && Form.GetFullUrl() == TEXT("/v1/fields") &&
		Form.GetContentTypeString() == TEXT("application/x-www-form-urlencoded") &&
		Form.BodyBytes == WireProof::Utf8(TEXT("tag=a+b%2Bc%26%3D&tag=&tag=%D0%96&active=false&count=0")));
	Fields.Body.Count = -1;
	TestTrue(TEXT("Invalid form number rejected before encoding"),
		UProbeWireProofFieldsLibrary::Build(Fields).Build().Validate() == EValIOErrorType::InvalidRequest);

	FWireProofTextParams Text{};
	Text.Body = TEXT("a+b = 1\r\n\u0416\U0001F680");
	auto* Builder = UProbeWireProofTextLibrary::BuildRequestBuilder(Text);
	if (!TestNotNull(TEXT("Generated Blueprint builder"), Builder)) return false;
	const auto Request = Builder->Build();
	TestTrue(TEXT("Raw UTF-8 text request is neither quoted nor URL-encoded"),
		Request.Validate() == EValIOErrorType::None && Request.ContentType == EValIOContentType::PlainText &&
		Request.GetFullUrl() == TEXT("/v1/text") && Request.BodyBytes == WireProof::Utf8(Text.Body));
	auto Echo = WireProof::Reply(200);
	Echo.ContentType = TEXT("text/plain; charset=utf-8");
	Echo.BodyBytes = Request.BodyBytes;
	const auto Summary = UProbeWireProofFieldsLibrary::Parse(Echo);
	const auto Result = UProbeWireProofTextLibrary::Parse(Echo);
	TestTrue(TEXT("Both generated text decoders preserve the complete value"), Summary.IsSuccess() && Result.IsSuccess() &&
		Summary.SuccessBody.Equals(Text.Body, ESearchCase::CaseSensitive) && Result.SuccessBody.Equals(Text.Body, ESearchCase::CaseSensitive));
	FValIOResponse WrongType = Echo;
	WrongType.ContentType = TEXT("application/octet-stream");
	const auto Mismatch = UProbeWireProofTextLibrary::Parse(WrongType);
	TestTrue(TEXT("A single declared representation still rejects an explicit different type"),
		!Mismatch.IsSuccess() && Mismatch.ValidationError == TEXT("response.header.Content-Type.unsupported_media_type") &&
		Mismatch.SuccessBody.IsEmpty() && Mismatch.Response.BodyBytes == Echo.BodyBytes);
	Echo.BodyBytes.Reset();
	const auto Empty = UProbeWireProofTextLibrary::Parse(Echo);
	TestTrue(TEXT("Zero-length text is valid"), Empty.IsSuccess() && Empty.SuccessBody.IsEmpty());
	Echo.BodyBytes = {0xc3, 0x28};
	const auto Invalid = UProbeWireProofTextLibrary::Parse(Echo);
	TestTrue(TEXT("Malformed UTF-8 keeps raw diagnostics without a lossy text result"), !Invalid.IsSuccess() &&
		Invalid.ValidationError == TEXT("response.SuccessBody.invalid_text") && Invalid.SuccessBody.IsEmpty() &&
		Invalid.Response.GetErrorType() == EValIOErrorType::DeserializationError && Invalid.Response.BodyBytes == Echo.BodyBytes);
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

namespace WireProof
{
	struct FCountMiddleware final : IValIOInterceptor
	{
		int32 Calls = 0;
		virtual FString GetName() const override { return TEXT("WireProof"); }
		virtual TFuture<FValIOResponse> Intercept(FValIORequest Request, const FValIOInterceptorChain& Chain) override
		{
			++Calls;
			return Chain.Proceed(MoveTemp(Request));
		}
	};

	struct FOperation final : IValIOClientOperation
	{
		FValIOClientSpanStart Labels;
		FValIOClientSpanResult Result;
		int32 Starts = 0;
		int32 ReportedAttempts = INDEX_NONE;
		int32 Ends = 0;

		virtual TSharedPtr<IValIOClientSpan> StartAttempt(const FValIOClientSpanStart&) override
		{
			++Starts;
			return nullptr;
		}

		virtual void End(const FValIOClientSpanResult& InResult, int32 AttemptCount) override
		{
			++Ends;
			Result = InResult;
			ReportedAttempts = AttemptCount;
		}
	};

	struct FTelemetry final : IValIOOpenTelemetryProvider
	{
		TArray<TSharedRef<FOperation>> Calls;
		virtual TSharedPtr<IValIOClientOperation> StartClientCall(const FValIOClientSpanStart& Start) override
		{
			auto Call = MakeShared<FOperation>();
			Call->Labels = Start;
			Calls.Add(Call);
			return Call;
		}
		virtual TSharedPtr<IValIOClientSpan> StartClientSpan(const FValIOClientSpanStart&) override { return nullptr; }
	};

	struct FSchemaProbe
	{
		const TSharedRef<FCountMiddleware> Middleware = MakeShared<FCountMiddleware>();
		const TSharedRef<FTelemetry> Telemetry = MakeShared<FTelemetry>();
		const TSharedRef<int32> Dispatches = MakeShared<int32>(0);

		FValIOClientRef MakeClient() const
		{
			const auto Mock = MakeShared<FValIOMockTransport>();
			Mock->Expect([Count = Dispatches](const FValIORequest&) { ++*Count; return true; }, Reply(204));
			return FValIOClientBuilder().SetName(TEXT("WireSchema")).SetTransport(Mock)
				.AddInterceptor(Middleware).EnableOpenTelemetry(Telemetry).Build();
		}

		void Check(FAutomationTestBase& Test, const FString& Operation, const FString& Route, int32 ExpectedCalls) const
		{
			Test.TestEqual(TEXT("No middleware invocation"), Middleware->Calls, 0);
			Test.TestEqual(TEXT("No transport dispatch"), *Dispatches, 0);
			Test.TestEqual(TEXT("One telemetry operation per rejected send"), Telemetry->Calls.Num(), ExpectedCalls);
			for (const auto& Call : Telemetry->Calls)
			{
				Test.TestTrue(TEXT("Static contract labels and one local rejection without a wire attempt"),
					Call->Labels.OperationId == Operation && Call->Labels.RouteTemplate == Route &&
					Call->Ends == 1 && Call->Starts == 0 && Call->ReportedAttempts == 0 &&
					Call->Result.StatusCode == 0 && Call->Result.Outcome == EValIOClientSpanOutcome::ShortCircuited &&
					Call->Result.bLocalFailure && Call->Result.ErrorType == EValIOErrorType::InvalidRequest);
			}
		}
	};

	static void CheckRejection(FAutomationTestBase& Test, const FValIOResponse& Response,
		const FGuid& Id, const FString& Operation, const FString& Diagnostic)
	{
		const auto Error = Response.ToError();
		Test.TestTrue(TEXT("Local schema error retains the client, operation and request identity"),
			Id.IsValid() && Response.StatusCode == 0 && Error.Type == EValIOErrorType::InvalidRequest &&
			Error.RequestId == Id && Response.RequestMeta.RequestId == Id && Response.RequestMeta.RequestName == Operation &&
			Response.RequestMeta.Tags.FindRef(TEXT("ValIO.ClientName")) == TEXT("WireSchema") &&
			Response.RequestState.RequestId == Id && Response.RequestState.Attempt == 0 &&
			Response.RequestState.Phase == EValIORequestPhase::InvalidRequest);
		Test.TestTrue(TEXT("Exact diagnostic survives response and Blueprint error conversion"),
			Response.ValidationError.Equals(Diagnostic, ESearchCase::CaseSensitive) &&
			UValIOBlueprintLibrary::GetSchemaDiagnostic(Error).Equals(Diagnostic, ESearchCase::CaseSensitive));
	}
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofTypedRejection, "ValIO.Http.Generated.Schema.TypedSend",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofTypedRejection::RunTest(const FString&)
{
	using Endpoint = UProbeWireProofReadLibrary;
	WireProof::FSchemaProbe Probe;
	FWireProofReadParams Params{};
	Params.Route.Key = TEXT("private/record");
	Params.Query.Tag = {TEXT("blue")};
	Params.Query.ValIOOptionalPresence_Limit = EValIOFieldPresence::Value;
	Params.Query.Limit = 3;
	Params.Headers.Proof = TEXT("READY");
	const FGuid Id = FGuid::NewGuid();
	FValIOCancelHandle Cancel = [] {};
	TArray<FValIORequestState> Seen;
	bool bClearedBeforeObserver = false;
	const auto Client = Probe.MakeClient();
	auto Pending = Endpoint::SendWithRequestId(Client, Params, Id, &Cancel, [&](const FValIORequestState& State)
	{
		bClearedBeforeObserver = !Cancel;
		Seen.Add(State);
	});
	if (!TestTrue(TEXT("Invalid query resolved synchronously"), Pending.IsReady())) return false;
	const auto Query = Pending.Get();
	TestTrue(TEXT("Clear the old handle before the single terminal notification and before returning"),
		bClearedBeforeObserver && !Cancel && Seen.Num() == 1 && Seen[0].RequestId == Id &&
		Seen[0].Phase == EValIORequestPhase::InvalidRequest && Seen[0].Attempt == 0 &&
		Seen[0].Sequence == Query.Response.RequestState.Sequence);
	WireProof::CheckRejection(*this, Query.Response, Id, TEXT("WireProofRead"), TEXT("request.query.limit.multiple_of"));
	TestTrue(TEXT("Typed result exposes the query violation"),
		!Query.IsSuccess() && Query.StatusCode == 0 && Query.ValidationError == Query.Response.ValidationError);

	Params.Query.Limit = 4;
	Params.Headers.Proof = TEXT("Mixed");
	auto Plain = Endpoint::Send(Client, Params);
	if (!TestTrue(TEXT("Plain Send resolved synchronously"), Plain.IsReady())) return false;
	const auto Header = Plain.Get();
	const auto GeneratedId = Header.Response.RequestMeta.RequestId;
	WireProof::CheckRejection(*this, Header.Response, GeneratedId, TEXT("WireProofRead"), TEXT("request.header.Proof.pattern"));
	TestTrue(TEXT("Plain Send generates a fresh identity and preserves the header spelling"),
		GeneratedId != Id && !Header.IsSuccess() && Header.StatusCode == 0 &&
		Header.ValidationError.Equals(TEXT("request.header.Proof.pattern"), ESearchCase::CaseSensitive));
	Probe.Check(*this, TEXT("WireProofRead"), TEXT("/v1/records/{key}"), 2);
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofHybridRejection, "ValIO.Http.Generated.Schema.HybridRejection",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofHybridRejection::RunTest(const FString&)
{
	using Endpoint = UProbeWireProofExportLibrary;
	const auto Source = UProbeWireProofReadLibrary::Parse(WireProof::Reply(200, WireProof::Entry()));
	if (!TestTrue(TEXT("Valid export source"), Source.IsSuccess())) return false;
	FWireProofExportParams Params{};
	Params.Body = Source.SuccessBody;
	Params.Body.Samples = {1, 2, 1};
	const FString Diagnostic = TEXT("request.body.samples.unique_items");
	WireProof::FSchemaProbe Probe;
	const auto Client = Probe.MakeClient();

	// Execute the generated UFUNCTION thunk as a Blueprint caller does.
	auto* Library = Endpoint::StaticClass();
	auto* Factory = Library->FindFunctionByName(GET_FUNCTION_NAME_CHECKED(Endpoint, BuildRequestBuilder));
	if (!TestTrue(TEXT("Blueprint builder factory"), Factory &&
		Factory->HasAllFunctionFlags(FUNC_Static | FUNC_BlueprintCallable))) return false;
	auto* Input = FindFProperty<FStructProperty>(Factory, TEXT("Params"));
	auto* Output = CastField<FObjectProperty>(Factory->GetReturnProperty());
	if (!TestTrue(TEXT("Typed builder pins"), Input && Input->Struct == FWireProofExportParams::StaticStruct() &&
		Output && Output->PropertyClass == UValIORequestBuilder::StaticClass())) return false;
	FStructOnScope Arguments(Factory);
	auto* Memory = Arguments.GetStructMemory();
	*Input->ContainerPtrToValuePtr<FWireProofExportParams>(Memory) = Params;
	Library->GetDefaultObject()->ProcessEvent(Factory, Memory);
	auto* Blueprint = Cast<UValIORequestBuilder>(Output->GetObjectPropertyValue_InContainer(Memory));
	if (!TestNotNull(TEXT("Generated Blueprint wrapper"), Blueprint)) return false;

	auto Native = Endpoint::Build(Params);
	for (bool bBlueprint : { false, true })
	{
		const auto Before = bBlueprint ? Blueprint->Build() : Native.Build();
		auto Request = bBlueprint ? Blueprint->SetJsonBody(WireProof::Entry())->Build()
			: Native.SetJsonBody(WireProof::Entry()).Build();
		Request.Url = TEXT("/v1/export");
		const auto Id = Request.Meta.RequestId;
		const auto Preflight = UValIOBlueprintLibrary::GetRequestValidationError(Request);
		TestTrue(bBlueprint ? TEXT("Blueprint retains the original rejection") : TEXT("C++ retains the original rejection"),
			Before.GetSchemaError().Equals(Diagnostic, ESearchCase::CaseSensitive) &&
			Request.GetSchemaError().Equals(Diagnostic, ESearchCase::CaseSensitive) &&
			Request.HasValidUrl() && Request.HasBody() && Request.GetBodyError().IsEmpty() &&
			Request.Validate() == EValIOErrorType::InvalidRequest && Preflight.Type == EValIOErrorType::InvalidRequest &&
			UValIOBlueprintLibrary::GetSchemaDiagnostic(Preflight) == Diagnostic && Id == Before.Meta.RequestId &&
			Preflight.RequestId == Id && Request.Meta.RequestName == TEXT("WireProofExport") &&
			Request.TraceOperationId.ToString() == TEXT("WireProofExport") && Request.TraceRouteTemplate.ToString() == TEXT("/v1/export"));
		auto Pending = Client->Send(MoveTemp(Request));
		if (!TestTrue(TEXT("Hybrid rejection resolved synchronously"), Pending.IsReady())) return false;
		const auto Response = Pending.Get();
		WireProof::CheckRejection(*this, Response, Id, TEXT("WireProofExport"), Diagnostic);
		const auto Typed = Endpoint::Parse(Response);
		TestTrue(TEXT("Manual Parse preserves the input error"), !Typed.IsSuccess() &&
			Typed.ValidationError == Diagnostic && Typed.Response.ValidationError == Diagnostic && Typed.SuccessBody.IsEmpty());
	}
	Probe.Check(*this, TEXT("WireProofExport"), TEXT("/v1/export"), 2);
	return true;
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FWireProofHybridSend, "ValIO.Http.Generated.Schema.HybridSend",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FWireProofHybridSend::RunTest(const FString&)
{
	using Endpoint = UProbeWireProofReadLibrary;
	FWireProofReadParams Params{};
	Params.Route.Key = TEXT("a/b");
	Params.Query.Tag = {TEXT("a b"), TEXT("c+d")};
	Params.Query.ValIOOptionalPresence_Limit = EValIOFieldPresence::Value;
	Params.Headers.Proof = TEXT("READY");
	auto* Builder = Endpoint::BuildRequestBuilder(Params);
	if (!TestNotNull(TEXT("Read builder"), Builder)) return false;
	auto Request = Builder->AddQueryParam(TEXT("cursor"), TEXT("+/="))->SetHeader(TEXT("X-View"), TEXT("compact"))->Build();
	const auto Id = Request.Meta.RequestId;
	TestTrue(TEXT("Valid hybrid request has no schema diagnostic"), Id.IsValid() && Request.GetSchemaError().IsEmpty() &&
		!UValIOBlueprintLibrary::GetRequestValidationError(Request).IsError());
	const auto Mock = MakeShared<FValIOMockTransport>();
	Mock->Expect([Id](const FValIORequest& Input)
	{
		return Input.Meta.RequestId == Id && Input.Meta.RequestName == TEXT("WireProofRead") &&
			Input.Verb == EValIOHttpVerb::Get && Input.GetFullUrl() ==
				TEXT("/v1/records/a%2Fb?tag=a%20b&tag=c%2Bd&limit=8&cursor=%2B%2F%3D") &&
			Input.GetHeader(TEXT("Proof")) == TEXT("READY") && Input.GetHeader(TEXT("X-View")) == TEXT("compact");
	}, WireProof::Reply(200, WireProof::Entry()));
	const auto Client = FValIOClientBuilder().SetTransport(Mock).Build();
	auto Pending = Client->Send(MoveTemp(Request));
	if (!TestTrue(TEXT("Generated and manual query/header values reached the mock"),
		Pending.IsReady() && Mock->VerifyExpectations().IsEmpty())) return false;
	const auto Result = Endpoint::Parse(Pending.Get());
	TestTrue(TEXT("Typed response from hybrid request"), Result.IsSuccess() && Result.SuccessBody.Key.IsValid() &&
		Result.Response.RequestMeta.RequestId == Id && Result.Response.RequestState.Attempt == 1 && Result.ValidationError.IsEmpty());
	return true;
}

#endif // WITH_DEV_AUTOMATION_TESTS
