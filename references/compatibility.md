# Compatibility

Status words: `Tested` (a check in `tests/tests.json` compiles or runs it), `Documented, not tested`, `Conceptual`, `Unsupported`, `Needs extra SDK`.

| Target | Version | Status | Evidence |
|---|---|---|---|
| SaveKit core: container, codec, migrations, store, async writer, cloud decision | .NET 8 on Windows | Tested | `tests/dotnet` runs unit, hostile-input, crash-simulation and concurrency checks (37 checks) |
| SaveKit core | .NET 8 on Linux | Documented, not tested | CI on Ubuntu runs the same suite; the Unix directory `fsync` through `libc` has not been run by the author |
| SaveKit core | .NET 8 on macOS | Documented, not tested | Same code path as Linux; not run |
| SaveKit language level | .NET Standard 2.1, C# 9 (Unity 6.3 level) | Tested | `SaveKit.csproj` builds with `LangVersion` 9 and warnings as errors |
| Legacy `BinaryFormatter` reader | `System.Formats.Nrbf` 10.0.16 | Tested | Payloads produced by the real `BinaryFormatter`; every truncation and 300 random corruptions fail cleanly |
| Power-loss behaviour | Simulated file system | Tested | Crash at every step with directory changes kept and lost; negative controls show the simulator detects the classic bugs. This is a model, not hardware power loss |
| Unity integration | 6.3 LTS (6000.3) | Documented, not tested | `examples/unity/SaveService.cs`; no editor was available; IL2CPP stripping and Web behaviour unverified on device |
| Unreal Engine integration | 5.9 | Documented, not tested | `examples/unreal`; `IFileHandle::Flush(bool)` and `IFileManager::Move` signatures checked against the 5.9 API reference; whether `Move` replaces atomically is not documented there |
| Godot GDScript | 4.8 | Documented, not tested | `examples/godot/save_store.gd` passes `gdparse`; not run in the editor |
| Godot C# | 4.8 | Documented, not tested | SaveKit is plain .NET; not built against the Godot .NET SDK |
| Web (IndexedDB, TypeScript) | Current browsers | Documented, not tested | `examples/web/idbSaves.ts` type-checks with `tsc --strict`; not run in a browser. OPFS and `localStorage` advice is from MDN |
| three.js | r187 | Conceptual | No persistence layer; the advice is to save state, not scenes |
| Bevy | 0.20 | Conceptual | `bevy_settings` 0.20.1 and `IoTaskPool` read in the docs; no Bevy code was built |
| Windows desktop | 10 and 11 | Documented, not tested | `ReplaceFileW`, `MoveFileExW`, `FlushFileBuffers` read in Microsoft docs; SaveKit ran on Windows 11 |
| Steam Deck and Linux desktop | SteamOS, glibc distributions | Documented, not tested | `rename(2)`, `fsync(2)` and ext4 docs; handle as Linux |
| macOS and iOS | Current | Documented, not tested | `F_FULLFSYNC` from Apple's fsync manual page |
| Android | Current | Documented, not tested | Auto Backup rules read in Android docs |
| Steam Cloud | Steamworks current | Documented, not tested | Docs read; no Steamworks SDK run |
| Xbox (GDK Game Saves) | GDK 2610 docs | Needs extra SDK | Public GDK docs describe containers, blobs and atomic submit; needs the GDK and platform access |
| PlayStation, Nintendo Switch | Any | Needs extra SDK | Platform-holder access and NDA documentation required; no APIs are described here |
| `BinaryFormatter` for new or untrusted saves | Any | Unsupported | Documented as unsafe; removed in .NET 9 |

## Platform notes that decide design

- Windows: antivirus and sync clients cause transient sharing violations, so retry. Save under a known-folder path, not Program Files.
- Linux and Steam Deck: directory `fsync` matters; file names are case sensitive; a handheld can lose power mid-write.
- macOS: `F_FULLFSYNC` is what asks the drive to flush; plain `fsync` asks the OS.
- iOS and Android: the process can be suspended or killed without a quit callback; backups restore old saves onto new devices; storage is app-private.
- Web: storage can be evicted, disabled or per-tab; Unity Web has no managed threads; an export and import file is the dependable backup.
- Consoles: the platform commits containers atomically and enforces quotas and certification rules. Keep your own container, checksum and schema version inside the platform's blob. What needs platform-holder access: the SDK, the save API documentation, the certification requirements and test devices. None of that is described here.

## Runtime and API caveats

- `File.Move(source, destination, overwrite)` and `SHA256.HashData` are not in .NET Standard 2.1. SaveKit uses `File.Replace` (and `File.Move` for a first save) and `IncrementalHash`.
- `System.Formats.Nrbf` 9.0.x marks its API evaluation-only (`SYSLIB5005`); 10.0.x builds cleanly.
- Unity's Newtonsoft package 3.2.2 is Newtonsoft.Json 13.0.2; the SaveKit test build uses 13.0.3. Set `MaxDepth` explicitly.
- Godot `DirAccess.rename` over an existing file is not atomic on Windows (the backend removes the destination first).
- Godot parses every JSON number as `float` ([JSON class](https://docs.godotengine.org/en/4.8/classes/class_json.html)): convert counters and IDs to `int` after validation, and store 64-bit IDs as strings.
