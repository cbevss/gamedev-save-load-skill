# Engines: save APIs per engine

Contents: [Unity](#unity) · [Unreal Engine](#unreal-engine) · [Godot](#godot) · [Three.js and the web](#threejs-and-the-web) · [Bevy](#bevy) · [Native C++ and Rust](#native-c-and-rust)

Versions checked on 2026-12-14: Unity 6.3 LTS (6000.3), Unreal Engine 5.9 docs, Godot 4.8, three.js r187, Bevy 0.20, .NET 8 locally. Only the C# core in `examples/savekit` and the web TypeScript type check were run; engine integrations are untested and say so. Prefer the engine's own file and path APIs, and add a dependency only when it removes real risk.

## Unity

Native pieces:

- Location: `Application.persistentDataPath` ([docs](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/application/persistentdatapath)). Do not write to `Application.dataPath` (install location).
- Serialisers: `JsonUtility` serialises public fields and `[SerializeField]` fields of `[Serializable]` types following the [script serialisation rules](https://docs.unity.com/en-us/engine/6000.3/manual/programming-environment/code-reload-serialization/script-serialization): no `Dictionary`, no polymorphism without `[SerializeReference]`, no top-level collections, no null (it writes defaults). It has no versioning, migration or document model, so migrations on a `JObject` need Newtonsoft. Use the `com.unity.nuget.newtonsoft-json` package (version 3.2.2 corresponds to Newtonsoft.Json 13.0.2, [package docs](https://docs.unity3d.com/Packages/com.unity.nuget.newtonsoft-json@3.2/manual/index.html)).
- `PlayerPrefs` has `Save()` and typed getters for settings; it is not a progress store (no versions, no backup, platform-specific backing).
- .NET level: Unity 6.3 uses a .NET Standard 2.1 API surface and C# 9 ([compiler reference](https://docs.unity.com/en-us/engine/6000.3/manual/programming-environment/overview-of-dot-net-in-unity/csharp-compiler), [API levels](https://docs.unity.com/en-us/engine/6000.3/manual/programming-environment/overview-of-dot-net-in-unity/dotnet-profile-support)). `SHA256.HashData`, `File.Move(…, overwrite)` and `System.Formats.Nrbf` may not exist in the player: use `IncrementalHash`, `File.Replace` and the NRBF package only in an editor-side or desktop migration tool unless you have confirmed support. The SaveKit core targets this level for that reason.
- Threads: managed threads are not available on Web ([limitations](https://docs.unity.com/en-us/engine/6000.3/manual/platform-specific/webgl/intro/technical-overview)). `Awaitable.BackgroundThreadAsync()` and `MainThreadAsync()` ([docs](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/awaitable)) switch to a pool thread and back on platforms that have threads; touching `UnityEngine.Object` APIs off the main thread is not allowed, so capture on the main thread first.
- Lifecycle: `OnApplicationPause(bool)`, `OnApplicationFocus(bool)` and `OnApplicationQuit()` ([pause](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/monobehaviour/onapplicationpause), [focus](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/monobehaviour/onapplicationfocus), [quit](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/monobehaviour/onapplicationquit)). On mobile treat pause as the last chance and do not rely on quit. Editor play mode sends different events than a build: test on device.
- IL2CPP: managed stripping removes types and members only reachable through reflection. Add `[Preserve]` or a `link.xml` for save types ([docs](https://docs.unity.com/en-us/engine/6000.3/manual/programming-environment/script-compilation/managed-code-stripping)); verify on an IL2CPP build, because the Editor does not strip.
- Do not use `BinaryFormatter`; see [implementation.md](implementation.md#migration-from-binaryformatter). Unity `ScriptableObject` instances are for authored data: do not load saves into them from untrusted files.
- Web: persistence goes through the browser's IndexedDB-backed file system. After a save, reload the page and confirm the data is present; behaviour on a hard tab close is unverified here.

Integration: [examples/unity/SaveService.cs](../examples/unity/SaveService.cs) wraps SaveKit with a MonoBehaviour, a plain `PlayerSave`, a migration chain, pause and quit handlers with a bounded wait, and a synchronous path for Web. Untested.

## Unreal Engine

Native pieces ([Saving and Loading Your Game](https://dev.epicgames.com/documentation/unreal-engine/saving-and-loading-your-game-in-unreal-engine?lang=en-US)):

- `USaveGame` subclass with `UPROPERTY(VisibleAnywhere)` fields; `UGameplayStatics::CreateSaveGameObject`, `SaveGameToSlot`, `AsyncSaveGameToSlot` (with an `FAsyncSaveGameToSlotDelegate` giving slot name, user index and success), `LoadGameFromSlot` and `DoesSaveGameExist`. The documentation calls `AsyncSaveGameToSlot` the recommended method because it avoids a framerate hitch.
- What "async" covers: per the [5.9 reference](https://dev.epicgames.com/documentation/en-us/unreal-engine/API/Runtime/Engine/UGameplayStatics/AsyncSaveGameToSlot), `AsyncSaveGameToSlot` serialises the `USaveGame` object on the game thread and only the platform write runs on a worker thread. A save of 60,000 actor records therefore still costs game-thread time proportional to its size. Confirm in Unreal Insights (look for the save call on the game thread) before changing design.
- Slots map to files under `Saved/SaveGames` (platform dependent); the platform save-game system (`ISaveGameSystem`) is what consoles replace. Do not assume a plain file path on consoles.
- Overlapping calls to the same slot can race. Serialise requests per slot yourself (coalesce, or queue and start the next on completion).
- Versioning: for `FArchive` serialisation use custom versions (`FGuid` plus `FCustomVersionRegistration`, `Ar.UsingCustomVersion`, `Ar.CustomVer`), see [Versioning of Assets and Packages](https://dev.epicgames.com/documentation/unreal-engine/versioning-of-assets-and-packages-in-unreal-engine?lang=en-US). `USaveGame` archives carry engine and custom versions; adding your own version number inside the object for the game's schema is still worthwhile.
- Spreading the capture: snapshot dirty actors into plain `USTRUCT`s or byte buffers over several frames (time budget per frame), then serialise on a worker with `Async(EAsyncExecution::ThreadPool, …)`. A worker must not read `UObject`s: copy first. Do not let garbage collection or actor destruction race the capture.
- Large worlds: write deltas against the level's authored state and save per streaming region, not a global actor dump.
- Steam: Auto-Cloud root paths must point at the save folder for the build; `Saved/SaveGames` differs per platform, so test on the Steam Deck.

Integration: [examples/unreal/SaveDispatcher.h](../examples/unreal/SaveDispatcher.h) and `.cpp`: a game-instance subsystem with per-slot coalescing, a worker-thread write with flush, read-back verification and backup, and a game-thread completion callback. Not compiled. The file calls match the 5.9 API reference; whether `IFileManager::Move` replaces atomically on each platform is not documented there, so the loader must accept a valid `.tmp` or `.bak1`.

## Godot

Native pieces (4.8):

- `user://` is the writable data folder per project ([file paths](https://docs.godotengine.org/en/4.8/tutorials/io/data_paths.html)); `ProjectSettings.globalize_path` gives an absolute path for `DirAccess.rename_absolute`.
- `FileAccess` ([class](https://docs.godotengine.org/en/4.8/classes/class_fileaccess.html)): `open`, `store_buffer`, `flush` ("writes the file's buffer to disk" per the docs; in the Unix backend it is `fflush`, with no `fsync` call), `get_open_error`, `get_file_as_bytes`, `get_sha256`, `open_compressed`, `open_encrypted_with_pass`. The file object has no fsync. A write through `FileAccess.open(path, WRITE)` truncates the live file in place unless the engine's backup-save flag is on; that flag is a static that defaults to false in the 4.x source, and the editor, not your game, turns it on. Write to a temp file yourself.
- `DirAccess.rename` and `rename_absolute` ([class](https://docs.godotengine.org/en/4.8/classes/class_diraccess.html)): on Unix this is `rename(2)`, which replaces atomically. On Windows the backend removes an existing destination and then moves, so replacement is not atomic there. The GDScript example tolerates that with load-time fallback to the temp and backup files. For a true atomic replace on Windows, use Godot C# (`File.Replace`) or a GDExtension.
- Formats: `JSON.stringify` and `JSON.new().parse` ([class](https://docs.godotengine.org/en/4.8/classes/class_json.html)); `JSON.from_native(value, full_objects = false)` and `JSON.to_native(json, allow_objects = false)` convert Variants; `var_to_bytes`/`bytes_to_var` and `FileAccess.store_var`/`get_var(allow_objects = false)`. Keep `allow_objects` false. JSON numbers: check `typeof` of parsed numbers on your build; the example validator accepts int or float and checks integrality.
- JSON numbers: the parser returns every number as `float`, so `3` loads as `3.0` and integers above 2^53 lose digits. After the range check convert counters with `int()`, store 64-bit IDs as strings, and never compare `typeof` with `TYPE_INT` on loaded data.
- Resources: `ResourceSaver` and `ResourceLoader` write and read `.tres`/`.res`. They are the right tool for authored content and wrong for saves that players can share, because a resource can reference scripts and loading instantiates it. This is the hazard in "convert our `.tres` saves to something safe". Treat any resource file that came from outside the project as code ([@GlobalScope warns the same for `bytes_to_var_with_objects`](https://docs.godotengine.org/en/4.8/classes/class_%40globalscope.html)).
- Encryption: `open_encrypted_with_pass` with a password in the game makes casual editing harder; it does not make a shared file trustworthy and does not stop anyone with the exported game. It also adds a failure mode (a lost password makes every save unreadable). Use checksums and validation for integrity, not encryption.
- Threads: `WorkerThreadPool` ([class](https://docs.godotengine.org/en/4.8/classes/class_workerthreadpool.html)) or `Thread` for encode and write; build the snapshot as plain `Dictionary`/`Array` on the main thread first. Scene nodes are not safe to read from other threads.
- Web: `user://` persists through IndexedDB only if the browser allows it; private browsing prevents it ([export docs](https://docs.godotengine.org/en/4.8/tutorials/export/exporting_for_web.html)). Offer export and import of the save file.
- C# in Godot gets the whole .NET file API (`FileStream.Flush(true)`, `File.Replace`): prefer it when atomic and durable writes matter and the project already uses C#.
- The tutorial approach ([Saving games](https://docs.godotengine.org/en/4.8/tutorials/io/saving_games.html)): nodes in a `persist` group return Dictionaries; JSON text file. Good start; add container, checksum, version and atomic replace.

Integration: [examples/godot/save_store.gd](../examples/godot/save_store.gd): data-only JSON in a checksummed container, temp file, read-back verification, backup, load fallback, migration hook and validation. Syntax-checked with `gdparse`, not run in the editor.

## Three.js and the web

three.js has no persistence layer; do not save a scene graph. `Object3D.toJSON` and `ObjectLoader` describe authored content and instantiate types from the JSON, so they are not a save format for player state. Save game state (IDs, numbers, flags) and rebuild the scene from content on load. Storage choices and limits are in [implementation.md](implementation.md#web-storage).

Integration: [examples/web/idbSaves.ts](../examples/web/idbSaves.ts): IndexedDB with strict durability, current plus previous record in one transaction, SHA-256 verification, persistence request, `visibilitychange` hook, quota error mapping. Type-checked with `tsc --strict`; not run in a browser.

## Bevy

Bevy 0.20 has no general save system. `bevy_settings` 0.20.1 ([docs.rs](https://docs.rs/bevy_settings/0.20.1/bevy_settings/struct.SettingsPlugin.html)) stores settings groups as TOML under the platform preferences directory (`~/.config/<app>` on Linux, `~/Library/Preferences/<app>` on macOS, `%LocalAppData%\<app>` on Windows); that is for settings, not progress. For progress: derive `serde` on a plain save struct (never the ECS world), encode with a format whose depth and size you can limit, wrap in your own container with a checksum and schema version, write temp, `sync_all`, `rename`. Do the file work on `IoTaskPool` ([docs](https://docs.rs/bevy/latest/bevy/tasks/struct.IoTaskPool.html)) so the schedule never blocks. Rust's `std::fs::rename` replaces an existing file on Windows and Unix (see its documentation for the exact OS calls); `File::sync_all` is the flush; a directory sync needs opening the directory on Unix. Entity IDs are not stable across runs: save your own stable IDs. Untested here.

## Native C++ and Rust

- C++: `std::filesystem::rename` replaces on POSIX; behaviour on Windows depends on the standard library, so use `MoveFileExW` with `MOVEFILE_REPLACE_EXISTING` or `ReplaceFileW` directly. Flush with `_commit`/`FlushFileBuffers` on Windows and `fsync` (plus `F_FULLFSYNC` on Apple) elsewhere; `std::ofstream::flush` does not reach the device.
- Rust: `File::sync_all` then `fs::rename`; crates such as `tempfile` (persist) wrap this, but verify they sync the directory if you depend on that.
- Serialisation: `serde` with `serde_json`, `postcard` or `bincode` set to limits. `bincode` and others deserialise into the types you declare, so type confusion is not the risk; unbounded allocation is: set size limits and validate lengths.
- Cross-language: fix endianness and layout in the container; never `memcpy` structs to disk.
