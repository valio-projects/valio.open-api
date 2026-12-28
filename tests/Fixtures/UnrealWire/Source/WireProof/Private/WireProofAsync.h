#pragma once

#include "Endpoints/WireProofExport/WireProofExport.h"
#include "WireProofAsync.generated.h"

/** Reflected receiver for the generated Blueprint pins in the test module. */
UCLASS(Transient, NotBlueprintable, HideDropdown)
class UWireProofAsyncReceiver final : public UObject
{
	GENERATED_BODY()

public:
	TArray<FValIORequestState> States;
	FWireProofExportResult Delivered;
	int32 Completions = 0;
	bool bGameThread = true;

	UFUNCTION()
	void ReceiveState(const FValIORequestState& RequestState)
	{
		bGameThread &= IsInGameThread();
		States.Add(RequestState);
	}

	UFUNCTION()
	void Receive(FWireProofExportResult Result)
	{
		bGameThread &= IsInGameThread();
		++Completions;
		Delivered = MoveTemp(Result);
	}
};
