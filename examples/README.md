# Examples

| File | What it shows | Status |
|---|---|---|
| `savekit/SaveEnvelope.cs` | 80-byte container: magic, versions, lengths, SHA-256, gzip with ratio guard, size limits | Tested |
| `savekit/SaveCodec.cs` | Migration chain on a parsed JSON document, safe Newtonsoft settings, validation hook | Tested |
| `savekit/SaveFiles.cs` | File system interface and `DiskFiles` (flush to disk, replace, directory sync, retry) | Tested on Windows; Unix directory sync not run |
| `savekit/SaveStore.cs` | Atomic save with read-back, backups, quarantine, recovery on load, verified install of downloads | Tested |
| `savekit/AsyncSaveWriter.cs` | One worker thread, latest-wins coalescing, outcomes, bounded shutdown | Tested |
| `savekit/CloudSync.cs` | Agreed-ID decision (nothing, upload, download, in sync, conflict) | Tested |
| `savekit/LegacyNrbf.cs` | Reads old `BinaryFormatter` files without type loading, with depth and node caps | Tested |
| `unity/SaveService.cs` | MonoBehaviour wiring SaveKit with pause and quit handling, synchronous path for Web | Untested |
| `godot/save_store.gd` | Godot 4 data-only container, temp file, backup, load fallback, migration hook | Syntax-checked only |
| `unreal/SaveDispatcher.h`, `.cpp` | Game-instance subsystem with per-slot coalescing and worker-thread writes | Untested |
| `web/idbSaves.ts` | IndexedDB saves with strict durability, current and previous record, persistence request | Type-checked only |

## Expected behaviour

- A save either replaces the previous one completely or leaves it untouched; a crash at any step leaves a loadable save.
- A damaged file falls back to a backup and is set aside; a newer-version or unusable file is never replaced.
- Hostile files are rejected without running code, within the size and depth limits.

## How to run

```text
dotnet run --project tests/dotnet/SaveKit.Tests -c Release
```

This builds `examples/savekit` and runs 37 checks, including crash simulation at every step. Copy the `savekit` folder into a project that targets .NET Standard 2.1 or later (Unity 6 included) and add the Newtonsoft.Json package; `LegacyNrbf.cs` also needs `System.Formats.Nrbf` and is only needed for a migration tool. The engine examples are starting points: each file begins with a comment giving its target version, status and integration steps.
