// Target: Unreal Engine 5.9, C++. Status: untested (no engine here). API names marked "check" were not verified against 5.9 headers.
// Use: add to a game module, call RequestSave with a plain-struct snapshot built on the game thread, and bind OnSaved.
#pragma once

#include "CoreMinimal.h"
#include "Subsystems/GameInstanceSubsystem.h"
#include "SaveDispatcher.generated.h"

/** Plain data copied from live actors on the game thread. No UObject pointers: the worker must never touch UObjects. */
struct FSaveSnapshot
{
	int32 SchemaVersion = 1;
	TArray<uint8> Payload; // already serialised plain data, built by FMemoryWriter on the game thread or sliced over frames
};

DECLARE_DELEGATE_TwoParams(FSaveFinished, FString /*Slot*/, bool /*bSuccess*/);

UCLASS()
class USaveDispatcher : public UGameInstanceSubsystem
{
	GENERATED_BODY()

public:
	/** Latest request per slot wins while a write is in flight. Game thread only. */
	void RequestSave(const FString& Slot, FSaveSnapshot&& Snapshot, FSaveFinished OnFinished);

private:
	struct FPending { FSaveSnapshot Snapshot; FSaveFinished Done; };

	void StartWrite(const FString& Slot);
	static bool WriteAtomically(const FString& Directory, const FString& Slot, const FSaveSnapshot& Snapshot);

	TMap<FString, FPending> Queued;   // waiting behind a running write; game thread only
	TSet<FString> Running;            // slots with a write in flight; game thread only
};
