// Target: Unreal Engine 5.9, C++. Status: untested (no engine here). See SaveDispatcher.h for the "check" convention.
#include "SaveDispatcher.h"

#include "Async/Async.h"
#include "HAL/FileManager.h"
#include "HAL/PlatformFileManager.h"
#include "Misc/FileHelper.h"
#include "Misc/Paths.h"
#include "Misc/SecureHash.h"
#include "Serialization/MemoryWriter.h"

namespace
{
	constexpr uint32 GMagic = 0x31565347; // 'GSV1'
}

void USaveDispatcher::RequestSave(const FString& Slot, FSaveSnapshot&& Snapshot, FSaveFinished OnFinished)
{
	check(IsInGameThread());
	Queued.Add(Slot, FPending{MoveTemp(Snapshot), MoveTemp(OnFinished)}); // replaces an older waiting request
	if (!Running.Contains(Slot))
	{
		StartWrite(Slot);
	}
}

void USaveDispatcher::StartWrite(const FString& Slot)
{
	FPending Job;
	if (!Queued.RemoveAndCopyValue(Slot, Job)) { return; }
	Running.Add(Slot);

	const FString Directory = FPaths::ProjectSavedDir() / TEXT("SaveGames");
	TWeakObjectPtr<USaveDispatcher> Weak(this);
	Async(EAsyncExecution::ThreadPool, [Weak, Slot, Directory, Snapshot = MoveTemp(Job.Snapshot), Done = MoveTemp(Job.Done)]() mutable
	{
		const bool bOk = WriteAtomically(Directory, Slot, Snapshot);
		AsyncTask(ENamedThreads::GameThread, [Weak, Slot, bOk, Done = MoveTemp(Done)]() mutable
		{
			Done.ExecuteIfBound(Slot, bOk);
			if (USaveDispatcher* Self = Weak.Get())
			{
				Self->Running.Remove(Slot);
				Self->StartWrite(Slot); // a newer request may have queued meanwhile
			}
		});
	});
}

bool USaveDispatcher::WriteAtomically(const FString& Directory, const FString& Slot, const FSaveSnapshot& Snapshot)
{
	// Container: magic, schema, payload length, SHA-1 of the payload, payload. Little-endian on every Unreal platform.
	TArray<uint8> File;
	FMemoryWriter Writer(File);
	uint32 Magic = GMagic;
	int32 Schema = Snapshot.SchemaVersion;
	int32 Length = Snapshot.Payload.Num();
	uint8 Hash[20];
	FSHA1::HashBuffer(Snapshot.Payload.GetData(), Snapshot.Payload.Num(), Hash);
	Writer << Magic << Schema << Length;
	Writer.Serialize(Hash, sizeof(Hash));
	Writer.Serialize(const_cast<uint8*>(Snapshot.Payload.GetData()), Snapshot.Payload.Num());

	const FString Final = Directory / (Slot + TEXT(".sav"));
	const FString Temp = Final + TEXT(".tmp");
	const FString Backup = Final + TEXT(".bak1");
	IFileManager& Files = IFileManager::Get();
	Files.MakeDirectory(*Directory, true);

	// FFileHelper does not force data to disk. Writing through the platform file handle lets us flush it before the swap.
	IPlatformFile& Platform = FPlatformFileManager::Get().GetPlatformFile();
	if (TUniquePtr<IFileHandle> Handle{Platform.OpenWrite(*Temp)})
	{
		const bool bWrote = Handle->Write(File.GetData(), File.Num());
		const bool bFlushed = Handle->Flush(true); // bFullFlush
		Handle.Reset();
		if (!bWrote || !bFlushed) { Files.Delete(*Temp); return false; }
	}
	else
	{
		return false;
	}

	TArray<uint8> ReadBack;
	if (!FFileHelper::LoadFileToArray(ReadBack, *Temp) || ReadBack != File)
	{
		Files.Delete(*Temp);
		return false;
	}

	// Copy, never move, the live save to .bak1: a crash between two moves would leave no main file.
	if (Files.FileExists(*Final) && Files.Copy(*Backup, *Final, /*Replace*/ true) != COPY_OK)
	{
		return false; // The old save and the verified temp file are both still there.
	}
	// check: whether Move with Replace is atomic on each platform. The loader must also accept a valid .tmp or .bak1.
	return Files.Move(*Final, *Temp, /*Replace*/ true, /*EvenIfReadOnly*/ false, /*Attributes*/ false, /*bDoNotRetryOrError*/ true);
}
