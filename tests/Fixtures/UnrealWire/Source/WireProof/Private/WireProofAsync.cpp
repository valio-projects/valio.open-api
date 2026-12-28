#include "WireProofAsync.h"

#if WITH_DEV_AUTOMATION_TESTS

#include "Async/Async.h"
#include "Blueprint/ValIOSubsystem.h"
#include "Client/ValIOClientBuilder.h"
#include "Engine/GameInstance.h"
#include "Engine/World.h"
#include "Misc/AutomationTest.h"
#include "Serialization/ValIOJsonSerializer.h"
#include "Tests/AutomationCommon.h"
#include "Transport/ValIOMockTransport.h"
#include "UObject/StrongObjectPtr.h"
#include "UObject/StructOnScope.h"
#include "UObject/UnrealType.h"

IMPLEMENT_COMPLEX_AUTOMATION_TEST(FWireProofGeneratedAsync, "ValIO.Http.Generated.Async",
	EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

void FWireProofGeneratedAsync::GetTests(TArray<FString>& Names, TArray<FString>& Commands) const
{
	for (const TCHAR* Scenario : { TEXT("Binary"), TEXT("Json"), TEXT("Text"), TEXT("UnsupportedMime"),
		TEXT("InvalidInput"), TEXT("Cancelled") })
	{
		Names.Add(Scenario);
		Commands.Add(Scenario);
	}
}

bool FWireProofGeneratedAsync::RunTest(const FString& Scenario)
{
	using UProxy = UProbeWireProofExportAsync;
	using EPhase = EValIORequestPhase;
	using EError = EValIOErrorType;
	const bool bInvalid = Scenario == TEXT("InvalidInput");
	const bool bCancel = Scenario == TEXT("Cancelled");
	const bool bUnsupported = Scenario == TEXT("UnsupportedMime");

	UClass* ProxyClass = UProxy::StaticClass();
	UFunction* Factory = ProxyClass->FindFunctionByName(GET_FUNCTION_NAME_CHECKED(UProxy, WireProofExport));
	if (!TestTrue(TEXT("Generated Blueprint factory"), Factory &&
		Factory->HasAllFunctionFlags(FUNC_Static | FUNC_BlueprintCallable))) return false;
	auto* ContextArg = FindFProperty<FObjectProperty>(Factory, TEXT("WorldContextObject"));
	auto* ClientArg = FindFProperty<FStrProperty>(Factory, TEXT("ClientName"));
	auto* Params = FindFProperty<FStructProperty>(Factory, TEXT("Params"));
	auto* Return = CastField<FObjectProperty>(Factory->GetReturnProperty());
	auto* Completed = FindFProperty<FMulticastDelegateProperty>(ProxyClass, TEXT("OnCompleted"));
	auto* ResultPin = Completed && Completed->SignatureFunction
		? FindFProperty<FStructProperty>(Completed->SignatureFunction, TEXT("Result")) : nullptr;
	auto* Last = FindFProperty<FStructProperty>(ProxyClass, TEXT("LastResult"));
	if (!TestTrue(TEXT("Factory accepts typed export params and returns the proxy"),
		ContextArg && ClientArg && Params && Params->Struct == FWireProofExportParams::StaticStruct() &&
		Return && Return->PropertyClass == ProxyClass) ||
		!TestTrue(TEXT("Assignable completion and read-only LastResult expose the generated result"),
			ResultPin && Completed->HasAnyPropertyFlags(CPF_BlueprintAssignable) &&
			ResultPin->Struct == FWireProofExportResult::StaticStruct() && Last && Last->Struct == ResultPin->Struct &&
			Last->HasAllPropertyFlags(CPF_BlueprintVisible | CPF_BlueprintReadOnly))) return false;

	const auto Fixture = MakeShared<FTestWorldWrapper>();
	if (!TestTrue(TEXT("Game world"), Fixture->CreateTestWorld(EWorldType::Game))) return false;
	auto* World = Fixture->GetTestWorld();
	auto* Owner = World->GetGameInstance()->GetSubsystem<UValIOSubsystem>();
	if (!TestNotNull(TEXT("ValIO subsystem"), Owner)) return false;
	const FString Entry = TEXT(R"json({
		"key":"12345678-9abc-4def-8123-456789abcdef", "day":"2024-02-29",
		"timestamp":"2024-02-29T00:15:02.1234567+05:30", "interval":"PT0.0000001S",
		"ratio":1.5, "step":0.75, "mode":"in-use", "code":404, "serial":18446744073709551615,
		"extra":{"nested":[null,false,"007"]}, "samples":[-20,0,20], "choice":7, "selection":false, "note":null
	})json");
	FStructOnScope Args(Factory);
	auto* Memory = Args.GetStructMemory();
	ContextArg->SetObjectPropertyValue_InContainer(Memory, World);
	ClientArg->SetPropertyValue_InContainer(Memory, FString(TEXT("WireAsync")));
	auto& Body = Params->ContainerPtrToValuePtr<FWireProofExportParams>(Memory)->Body;
	if (!TestTrue(TEXT("Decode export input"), FValIOJsonSerializer::JsonStringToStruct(
		Entry, FWireProofEntry::StaticStruct(), &Body))) return false;
	if (bInvalid) Body.Samples = { 1, 1 };
	const FGuid Key = Body.Key;
	GetMutableDefault<UProxy>()->ProcessEvent(Factory, Memory);
	const TStrongObjectPtr<UProxy> Action(Cast<UProxy>(Return->GetObjectPropertyValue_InContainer(Memory)));
	if (!TestNotNull(TEXT("ProcessEvent created the action"), Action.Get())) return false;
	const FGuid Id = Action->GetRequestId();
	TestTrue(TEXT("Factory assigns identity before activation"), Id.IsValid() && !Action->IsActive());

	FValIOResponse Reply;
	Reply.RequestStatus = EHttpRequestStatus::Succeeded;
	Reply.StatusCode = 200;
	Reply.AddHeader(TEXT("x-request-id"), TEXT("12345678-9abc-4def-8123-456789abcdef"));
	Reply.AddHeader(TEXT("X-TRACE-ID"), TEXT("a123456789abcdef"));
	Reply.ContentType = bUnsupported ? TEXT("image/png") : TEXT("Application/Octet-Stream; version=1");
	Reply.BodyBytes = { 0, 0xff, '\r', '\n', 0x80, 0 };
	if (Scenario == TEXT("Json"))
	{
		Reply.ContentType = TEXT("Application/Json; charset=utf-8");
		const FTCHARToUTF8 Bytes(*Entry);
		Reply.BodyBytes = TArray<uint8>(reinterpret_cast<const uint8*>(Bytes.Get()), Bytes.Length());
	}
	else if (Scenario == TEXT("Text"))
	{
		Reply.ContentType = TEXT("Text/Plain; charset=utf-8");
		Reply.BodyBytes = { 'r', 'e', 'a', 'd', 'y' };
	}
	const auto Mock = MakeShared<FValIOMockTransport>();
	const auto Calls = MakeShared<int32>(0);
	Mock->Expect([Id, Calls](const FValIORequest& Request)
	{
		++*Calls;
		const auto Json = FValIOJsonSerializer::ParseObject(Request.BodyBytes);
		uint64 Serial = 0;
		return Request.Meta.RequestId == Id && Request.Verb == EValIOHttpVerb::Post &&
			Request.GetFullUrl() == TEXT("/v1/export") && Request.ContentType == EValIOContentType::Json &&
			Json && Json->HasTypedField<EJson::Null>(TEXT("note")) &&
			FValIOJsonSerializer::TryGetUInt64(Json->TryGetField(TEXT("serial")), Serial) && Serial == MAX_uint64;
	}, Reply);
	Owner->RegisterClient(TEXT("WireAsync"), [Mock](FValIOClientBuilder& Builder)
	{
		// Keep synthetic exchanges out of the editor's global trace.
		Builder = FValIOClientBuilder();
		Builder.SetName(TEXT("WireAsync")).SetTransport(Mock);
	});

	const TStrongObjectPtr<UWireProofAsyncReceiver> Receiver(NewObject<UWireProofAsyncReceiver>());
	Action->OnCompleted.AddDynamic(Receiver.Get(), &UWireProofAsyncReceiver::Receive);
	FValIORequestStateCallback Listener;
	Listener.BindDynamic(Receiver.Get(), &UWireProofAsyncReceiver::ReceiveState);
	TestTrue(TEXT("State subscription before activation"), Action->SubscribeRequestState(Listener) > 0);
	Action->Activate();
	TestTrue(TEXT("Completion deferred to game thread"), Action->IsActive() && Receiver->Completions == 0);
	// The mock has already returned HTTP 200. Cancel before the queued typed result can win.
	if (bCancel) Action->Cancel();
	Action->Activate();
	const auto Drained = MakeShared<bool>(false);
	AsyncTask(ENamedThreads::GameThread, [Drained] { *Drained = true; });
	const double Deadline = FPlatformTime::Seconds() + 5.;
	ADD_LATENT_AUTOMATION_COMMAND(FFunctionLatentCommand([this, Fixture, Action, Receiver, Mock, Calls, Drained,
		Deadline, Id, Key, Last, Scenario, bInvalid, bCancel, bUnsupported, Bytes = Reply.BodyBytes]
	{
		if (!*Drained && FPlatformTime::Seconds() < Deadline) return false;
		TestTrue(TEXT("Queued deliveries drained in the test world"), *Drained && Fixture->GetTestWorld());
		TestTrue(TEXT("One JSON dispatch with the action ID, none for invalid input"),
			*Calls == (bInvalid ? 0 : 1) && (bInvalid || Mock->VerifyExpectations().IsEmpty()));
		TestTrue(TEXT("One game-thread completion releases the proxy"),
			Receiver->bGameThread && Receiver->Completions == 1 && !Action->IsActive() &&
			!Action->HasAnyFlags(RF_StrongRefOnFrame) && Action->IsCancelled() == bCancel);
		const auto ExpectedPhase = bInvalid ? EPhase::InvalidRequest : bCancel ? EPhase::Cancelled :
			bUnsupported ? EPhase::DeserializationError : EPhase::Succeeded;
		const auto ExpectedError = bInvalid ? EError::InvalidRequest : bCancel ? EError::Cancelled :
			bUnsupported ? EError::DeserializationError : EError::None;
		const FString Diagnostic = bInvalid ? TEXT("request.body.samples.unique_items") :
			bUnsupported ? TEXT("response.SuccessBody.unsupported_media_type") : TEXT("");
		const auto State = Action->GetRequestState();
		const auto& States = Receiver->States;
		TestTrue(TEXT("State stream spans creation to one terminal outcome"),
			States.Num() >= 2 && States[0].Phase == EPhase::Created && States.Last().Phase == ExpectedPhase &&
			States.Last().Sequence == State.Sequence && State.Phase == ExpectedPhase &&
			State.Attempt == (bInvalid ? 0 : 1) && State.StatusCode == (bInvalid ? 0 : 200));
		for (int32 Index = 0; Index < States.Num(); ++Index)
		{
			TestTrue(TEXT("One request, ordered updates, only the last state is terminal"),
				States[Index].RequestId == Id && States[Index].IsTerminal() == (Index == States.Num() - 1) &&
				(Index == 0 || States[Index].Sequence > States[Index - 1].Sequence));
		}
		TestTrue(TEXT("Action error matches the endpoint decision"),
			Action->LastError.Type == ExpectedError && Action->LastError.ValidationError == Diagnostic);
		const FWireProofExportResult* Results[] = {
			Last->ContainerPtrToValuePtr<FWireProofExportResult>(Action.Get()), &Receiver->Delivered
		};
		for (const auto* Result : Results)
		{
			const auto& Response = Result->Response;
			TestTrue(TEXT("LastResult and completion pin retain status, identity and decoded outcome"),
				Response.RequestMeta.RequestId == Id && Response.RequestMeta.RequestName == TEXT("WireProofExport") &&
				Response.RequestState.Phase == ExpectedPhase && Response.RequestState.Sequence == State.Sequence &&
				Result->StatusCode == State.StatusCode && Response.StatusCode == State.StatusCode &&
				Result->IsSuccess() == (ExpectedError == EError::None) && Response.GetErrorType() == ExpectedError &&
				Result->ValidationError == Diagnostic && Response.ValidationError == Diagnostic);
			TestTrue(TEXT("Raw bytes preserved on MIME failure, only the selected typed slot is populated"),
				((bCancel || bInvalid) ? Response.BodyBytes.IsEmpty() : Response.BodyBytes == Bytes) &&
				(Scenario == TEXT("Binary") ? Result->SuccessBody == Bytes : Result->SuccessBody.IsEmpty()) &&
				(Scenario == TEXT("Json") ? Result->Body200AsApplicationJson.Key == Key : !Result->Body200AsApplicationJson.Key.IsValid()) &&
				(Scenario == TEXT("Text") ? Result->Body200AsTextPlain == TEXT("ready") : Result->Body200AsTextPlain.IsEmpty()));
		}
		return true;
	}));
	return true;
}

#endif
