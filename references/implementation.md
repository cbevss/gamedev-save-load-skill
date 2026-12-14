# Implementation: writing, recovering and syncing saves

Contents: [Atomic and durable writes](#atomic-and-durable-writes) · [Per-OS semantics](#per-os-semantics) · [The write sequence](#the-write-sequence) · [Reading and recovery](#reading-and-recovery) · [Backups](#backups) · [Asynchronous saving](#asynchronous-saving) · [When to save](#when-to-save) · [Cloud saves](#cloud-saves) · [Paths and cross-platform](#paths-and-cross-platform) · [Web storage](#web-storage) · [Consoles](#consoles-in-general-terms) · [Untrusted data](#untrusted-data) · [Migration from BinaryFormatter](#migration-from-binaryformatter) · [Accessibility and player communication](#accessibility-and-player-communication) · [Deployment](#deployment)

## Atomic and durable writes

Two properties, often confused:

- Atomic: a reader (or a crash) sees the old file or the new file, never a mixture. A rename over an existing name gives this on most file systems.
- Durable: after a power cut the new contents are on the device. Nothing about a rename or a normal write call gives this.

The classic loss: write the temp file with a normal write, rename it over the live file, lose power. The rename's metadata reaches the journal, the data blocks have not, and the player has a correct-length file of zeros or a zero-length file. Atomicity held; durability did not. A colleague saying "rename is atomic, so it cannot be our code" is describing the first property and ignoring the second. Process kills do not reproduce this (the OS still has the page cache); only power loss, kernel panic or device removal does. See [testing.md](testing.md) for how to prove it without pulling a plug.

Flushing the stream is not enough: `Flush()` in .NET empties the stream's own buffer, `Flush(true)` also flushes OS buffers to the device ([FileStream.Flush](https://learn.microsoft.com/en-us/dotnet/api/system.io.filestream.flush?view=net-11.0)). C `fflush` and Godot's `FileAccess.flush()` empty library buffers only (the Godot 4 Unix backend calls `fflush`; I found no `fsync` in it).

## Per-OS semantics

| Platform | Atomic replace | Make data durable | Make the rename durable | Notes |
|---|---|---|---|---|
| Windows | [`ReplaceFileW`](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-replacefilew) (.NET `File.Replace`) replaces a file and can keep a backup. [`MoveFileExW`](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-movefileexw) with `MOVEFILE_REPLACE_EXISTING` replaces by name; `MOVEFILE_WRITE_THROUGH` makes a move done as copy-and-delete reach disk before returning | [`FlushFileBuffers`](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-flushfilebuffers) on the temp file's handle (.NET `FileStream.Flush(true)`) | No documented directory flush; the API flags above are the lever | Antivirus, indexers and sync clients briefly lock new files: retry sharing violations with a short back-off. Transactional NTFS exists but Microsoft [discourages new use](https://learn.microsoft.com/en-us/windows/win32/fileio/deprecation-of-txf): do not build on it |
| Linux | `rename(2)` replaces atomically: no moment when the new name is missing ([man page](https://man7.org/linux/man-pages/man2/rename.2.html)) | `fsync(fd)` on the temp file | `fsync` on a descriptor for the directory: the [fsync man page](https://man7.org/linux/man-pages/man2/fsync.2.html) states that syncing the file does not necessarily make its directory entry durable | ext4's `auto_da_alloc` mount option (default on) forces allocation for the replace-via-rename and truncate patterns ([ext4 docs](https://docs.kernel.org/admin-guide/ext4.html)): a mitigation for sloppy programs on one file system, not a guarantee; other file systems (XFS, btrfs, overlay, network mounts) differ. Steam Deck is Linux: handle it as Linux |
| macOS and iOS | `rename(2)` | `fsync` asks the OS; the drive's cache is only flushed by `fcntl(fd, F_FULLFSYNC)` (stated in Apple's fsync manual page). .NET `Flush(true)` is documented to ask for this where supported; verify on your runtime | Directory `fsync` | iOS apps may be suspended or killed after `OnApplicationPause`; see [when to save](#when-to-save) |
| Android | `rename` on the app's internal storage (ext4 or f2fs) | `fsync` through `FileOutputStream.getFD().sync()` or the runtime's equivalent | Directory sync is not exposed by Java APIs; tolerate | Internal app storage is private and backed up per [Auto Backup rules](https://developer.android.com/identity/data/autobackup) (up to 25 MB per app user); decide what to exclude |
| Web | See [Web storage](#web-storage) | IndexedDB transaction durability `"strict"` | The transaction is the unit | |
| Consoles | The platform save API commits a container or blob set atomically | Platform-defined | Platform-defined | See [Consoles](#consoles-in-general-terms) |

Avoid, on every platform: delete-then-move (a crash between the two leaves no save under the live name), overwriting in place (a crash mid-write leaves half old and half new), and appending to a growing file as the only copy.

The tested `DiskFiles` implements these: `FileStream` with `Flush(true)`, `File.Replace` with an optional backup name (and `File.Move` when no destination exists), an `fsync` on the directory on Unix via `libc`, retry on Windows sharing errors, and reads that refuse files over the limit.

## The write sequence

1. Build the complete file in memory: encode, optionally compress, add the container, compute the checksum. Fail here on size limits, before touching disk.
2. Write it to `slot.sav.tmp` in the same directory (rename across volumes is not atomic) and force it to disk.
3. Read it back and verify the checksum and the bytes. This catches a full disk, a failing device and a write that silently dropped bytes. Cost: one extra read of a small file.
4. If the live file exists and verifies, shift older backups and let the replace keep the live file as `bak1`. If the live file does not verify, move it aside as `slot.sav.corrupt` and do not rotate it into the backups.
5. Replace the live name with the temp file. If no live file exists, move.
6. Sync the directory where the platform has that concept.
7. Only now report success and update in-memory state such as "last saved revision".

Between every pair of steps the player still has a complete save under some name; `SaveStore` and the crash simulation in `tests/dotnet` establish that for every crash point, with unsynced directory changes both kept and lost.

Failure policy: a failed save is shown to the player ("could not save: disk full") and retried, never swallowed. Keep the previous save untouched.

## Reading and recovery

Load order: live file, then a complete temporary file with a higher revision (a save that was written but not yet swapped in), then `bak1`, `bak2`.

Classify every failure, because the right action differs:

| Class | Examples | Action |
|---|---|---|
| Damage | Truncated, wrong magic, checksum mismatch, impossible lengths, unreadable file | Try the next copy. Set the damaged file aside for diagnosis. Tell the player progress may be lost |
| Newer version | Container or schema version above this build | Stop. Do not fall back, do not overwrite. Tell the player to update |
| Intact but unusable | Parses but fails validation; a migration throws | Stop and report. A backup may share the cause. Offer support export |
| Absent | No files at all | New game, silently |
| Transient | Sharing violation, device busy | Retry briefly, then report |

Never answer a load failure with "start a new game" automatically. If every copy is unusable, leave all files in place, show what went wrong, and offer to export the files for support. A temp file that is only half written is normal after an interrupted save and is ignored, not reported as corruption.

After recovering from a backup, install the recovered copy as the live file so the next save rotates good data, as `SaveStore.Load` does.

Never delete or overwrite the only complete copy to make room for a new one. Free space is checked before writing (the temp file needs the full size again).

## Backups

- Keep two or three generations of rolling backups of the previous good saves (`bak1` newest). Rotation happens at save time, only from files that verified.
- Add milestone backups at points that cannot be re-earned (chapter start, before an irreversible choice, before a migrating write). Cap their number.
- Keep a pre-migration copy (`slot.v2.bak`) the first time a build migrates a file, so a downgrade or a bad migration is recoverable.
- Backups share the disk, so they protect against corruption and mistakes, not against device loss. Cloud sync is the second copy.
- Do not back up files that sync clients treat as separate saves; keep backups in a subfolder excluded from Auto-Cloud root rules, or check the platform's rules.

## Asynchronous saving

Split a save into the part that must run on the game thread and the rest.

| Stage | Thread | Typical cost driver |
|---|---|---|
| Capture state into a plain snapshot | Game thread | Number of objects; can be spread over frames |
| Encode, compress, hash | Worker | Payload size |
| Write, flush, verify, replace | Worker | Device latency (tens of ms to seconds on slow media) |
| Report result, update UI | Game thread | Marshal back |

Rules:

- The worker must never read live engine objects. Hand it an immutable snapshot (copied data). Engine objects are generally not thread-safe, and a snapshot taken twice in one frame would otherwise be a torn read.
- One writer per slot. Coalesce: while a write is running, a newer request replaces any older waiting request, so a burst of checkpoints costs two writes, not fifty. `AsyncSaveWriter` does this and reports one outcome to every coalesced request.
- Shutdown: stop accepting requests, drain, and wait with a timeout. A suspend or quit handler that waits forever is worse than a lost autosave.
- Exceptions on the worker become outcomes delivered to the caller. A dead worker silently stops saving, which is the worst failure.
- Use a dedicated thread or serial queue for save I/O, not the shared pool that gameplay also needs.
- On platforms without threads (Unity Web, single-threaded Godot web exports), do small saves synchronously on a frame boundary, or break the encode into slices over several frames.
- Do not treat "async" as a promise that the whole save is off the game thread: Unreal's `AsyncSaveGameToSlot` is asynchronous in the write, and the object serialisation is done by the caller (confirm with a profiler). See [engines.md](engines.md) and measure.

## When to save

- At defined checkpoints, scene transitions, after significant rewards and when the player opens a menu: points where the state is consistent.
- Not every frame or on a timer without regard to state: a mid-frame snapshot of half-updated state is a corrupt save with a valid checksum.
- On suspend or focus loss on mobile and handhelds: the OS may terminate the process after the pause callback without calling quit. Capture fresh and write with a bounded wait.
- On quit, after the world is in a consistent state and before systems shut down.
- Autosave indicator: show a non-blocking icon for the whole write, so the player knows not to pull the plug. Do not autosave during a loading screen that can be skipped by power loss unless the write is complete before the screen starts.
- Block saving in states that cannot be restored (cutscenes, mid-transition) and say why instead of failing silently.

## Cloud saves

Implementation checklist:

1. Store the agreed content ID per slot in a local file outside the synced directory. If it lives in the synced folder it syncs between devices and defeats its own purpose.
2. At game start and exit, compute local ID, fetch remote ID, call the decision, act. Never "overwrite whichever is older".
3. Verify before install: validate the downloaded bytes completely (container, checksum, decode) before replacing the local file; keep the previous local file as a backup. `SaveStore.InstallDownloaded` does this.
4. Upload only complete, verified files, and treat a failed upload as "not synced" (do not advance the agreed ID).
5. On conflict, do not proceed into the game until the player chooses, or run in a clearly marked mode that keeps both. Show both copies' facts.
6. A save from a newer build on the cloud cannot be offered as a choice by an older build. Say that an update is needed.
7. Do not sync settings that are device-specific.

Steam. [Steam Cloud](https://partner.steamgames.com/doc/features/cloud) offers Auto-Cloud (configure root paths and patterns in the app admin; files replicate after the game exits) and the `ISteamRemoteStorage` API. Points from the Steamworks documentation:

- Set the byte quota and file-count quota per user in the Steamworks app admin; they are enforced per user per game.
- Auto-Cloud roots default to cross-platform; the docs recommend keeping that unless saves are truly platform-specific.
- With the API, `BeginFileWriteBatch` and `EndFileWriteBatch` wrap writes that form one logical state change, as a hint that helps Steam manage the files and improves reliability ([ISteamRemoteStorage](https://partner.steamgames.com/doc/api/ISteamRemoteStorage)).
- Steam can show its own conflict prompt for Auto-Cloud files (behaviour not verified here: test with two machines). Design for the game to be correct if Steam picks either side: that is what the agreed-ID guard and verified backups give you.
- Cross-platform names: file names are case-sensitive on Linux. Keep names lower case and identical across platforms.
- Steam Cloud is the second copy of a file already written safely; it does not replace atomic local writes.

Xbox. [Game Saves](https://learn.microsoft.com/en-us/gaming/gdk/docs/features/common/game-save/game-saves-overview?view=gdk-2610) (the GDK) syncs between devices and publishes guidance on connectivity changes, conflict states, user switching, corruption handling and storage limits. `XGameSaveSubmitUpdate` documents that updates to a container's blobs succeed or fail atomically ([reference](https://learn.microsoft.com/en-us/gaming/gdk/docs/reference/system/xgamesave/functions/xgamesavesubmitupdate?view=gdk-2610)). Read the GDK documentation for the exact API; console SDK access is under NDA for other platforms.

Mobile: iOS iCloud and Android Auto Backup restore app data on a new device without your sync logic. Design `load` to accept an old restored save on a fresh install, and decide what to exclude from backup (caches; on iOS the [backup guidance](https://developer.apple.com/documentation/foundation/optimizing-your-app-s-data-for-icloud-backup) covers exclusion).

Own backend: store whole verified files with a server-assigned version; accept an upload only against the version the client last saw (compare-and-set); return a conflict otherwise. Never merge on the server without defined rules.

## Paths and cross-platform

| Platform | Where | API |
|---|---|---|
| Windows | `%LOCALAPPDATA%` or Saved Games, per [known folders](https://learn.microsoft.com/en-us/windows/win32/shell/knownfolderid) | Engine path APIs; .NET `Environment.SpecialFolder` |
| Linux | `$XDG_DATA_HOME` (default `~/.local/share`) for data, `$XDG_CONFIG_HOME` for settings ([XDG basedir spec](https://specifications.freedesktop.org/basedir-spec/latest/)) | Engine path APIs |
| macOS | `~/Library/Application Support/<app>` | Engine path APIs |
| Android, iOS | App-private storage | `Application.persistentDataPath`, `user://` |
| Web | Browser storage (virtual file systems are backed by IndexedDB) | See [Web storage](#web-storage) |

Use the engine's data path (`Application.persistentDataPath`, `user://`, `FPaths::ProjectSavedDir()`), not a hard-coded path or the install directory, which may be read-only (Program Files, app bundles, Steam Deck read-only roots) and is replaced by updates. Unity documents that on iOS and Android `persistentDataPath` points to a public directory where only users erase files; check current behaviour per platform ([reference](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityengine/application/persistentdatapath)).

Cross-platform compatibility of the files themselves:

- Fix endianness (little-endian) and text encoding (UTF-8, no BOM) in the container. Never write a raw struct.
- Treat file names as case-sensitive and use `[a-z0-9_-]` only. Windows reserved names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`) and trailing dots or spaces break; path length limits apply (260 characters unless long paths are enabled).
- Normalise line endings in JSON only if you hash the text; the container hashes bytes, so there is nothing to normalise.
- Use `/` in stored relative paths and never store absolute paths in a save.
- Round trip a save between every pair of target platforms in testing, including Windows to Linux through cloud sync.
- Locale: use invariant culture for numbers and dates in any text format. A save written with a comma decimal separator cannot be read by another locale.

## Web storage

- IndexedDB is the durable store. Transactions are atomic; the `durability` option (`"strict"`, `"relaxed"`, `"default"`) is a hint on whether the browser flushes before completing ([IDBDatabase.transaction](https://developer.mozilla.org/en-US/docs/Web/API/IDBDatabase/transaction)). Use `"strict"` for saves. `localStorage` is synchronous, string-only, small (commonly about 5 MB per origin) and not suitable for large or binary saves; it throws `QuotaExceededError` when full.
- Storage is best-effort unless the page obtains persistence; `navigator.storage.persist()` asks the browser not to evict the origin, and the answer can be no ([quotas and eviction](https://developer.mozilla.org/en-US/docs/Web/API/Storage_API/Storage_quotas_and_eviction_criteria)). Private browsing may not persist at all. Export and import (download a file the player keeps) is the dependable backup on the web.
- OPFS (origin private file system): `FileSystemFileHandle.createWritable()` writes to a swap file and replaces the target only when the stream is closed ([MDN](https://developer.mozilla.org/en-US/docs/Web/API/FileSystemFileHandle/createWritable)). That gives atomic replacement without a manual temp file; abort on error instead of closing.
- The last event a page can rely on seeing is `visibilitychange` to `hidden`; `beforeunload` and `unload` are unreliable, especially on mobile ([MDN](https://developer.mozilla.org/en-US/docs/Web/API/Document/visibilitychange_event)). Start the save there, and keep it small so it can finish.
- Engines: Godot Web persists `user://` in IndexedDB only if the browser allows it, and private browsing prevents persistence ([Godot web export](https://docs.godotengine.org/en/4.8/tutorials/export/exporting_for_web.html)). Unity Web has no managed threads in the standard configuration ([technical limitations](https://docs.unity.com/en-us/engine/6000.3/manual/platform-specific/webgl/intro/technical-overview)): save synchronously and test that a reload right after saving sees the data.
- Compression in the browser: `CompressionStream("gzip")` ([MDN](https://developer.mozilla.org/en-US/docs/Web/API/CompressionStream/CompressionStream)).
- Tabs: two tabs of the same game share storage. Use a lock (Web Locks API) or a revision check in the transaction to avoid one tab overwriting the other.

## Consoles, in general terms

Console platforms provide their own save systems with their own atomic commit, user binding, quota, certification rules and cloud sync. The pattern is the same everywhere: build the save in memory, hand it to the platform's container or blob API as one update that either commits completely or not at all, and handle the platform's error codes for full storage, user switch and suspend. The Xbox GDK documentation is public; other platform-holder APIs are under NDA and are deliberately not described here. Keep your own container, checksum and schema version inside the platform's blob: platform atomicity does not protect against your own bugs, bad migrations or a newer-version file. Check each platform's technical requirements for save size limits, allowed save frequency, and behaviour on suspend.

## Untrusted data

Limits to apply before and during parsing (illustrative defaults; size them from your largest legitimate save):

| Limit | Default in `SaveLimits` / codec | Where enforced |
|---|---|---|
| File size | 32 MB | Read (before allocation) |
| Decompressed size | 128 MB, and at most 1032 times the stored size | Container |
| JSON depth | 32 | Parser `MaxDepth` |
| Collection counts, string lengths, numeric ranges | Per game | Validation after parse |
| Duplicate keys, trailing content, invalid UTF-8 | Rejected | Parser settings |

Rules:

- Parse into an untyped tree, migrate, bind to concrete types, validate, then apply. Never bind directly from the file into live objects.
- `TypeNameHandling` stays `None` in Newtonsoft.Json ([CA2326](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/quality-rules/ca2326) flags every other value). `MetadataPropertyHandling.Ignore` makes `$type` inert. System.Text.Json polymorphism needs an explicit, closed set of derived types with discriminators ([docs](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/polymorphism)): use a closed enum of kinds you map yourself.
- Engine object loaders are not parsers for untrusted files. In Godot, `ResourceLoader.load` on a `.tres` or `.res` from a player instantiates resources that can reference scripts. `bytes_to_var_with_objects` and `FileAccess.get_var(true)` can decode objects, and the Godot documentation warns that a deserialised object can contain code that gets executed ([@GlobalScope](https://docs.godotengine.org/en/4.8/classes/class_%40globalscope.html)). `get_var(allow_objects = false)` (the default) and `JSON.to_native(json, allow_objects = false)` keep objects out. In Unity, `ScriptableObject`/asset loading and any Odin-style or reflection serialiser with type names carry the same risk; `JsonUtility` only fills known fields.
- Validate semantic references: item IDs exist, indices are in range, no cycles, quantities within stack limits, positions inside the world.
- Decompression: cap by claimed size and by actual bytes read. The tested code reads exactly the declared length and rejects extra data.
- A checksum does not authenticate. If you need integrity against the player, sign on a server.
- Log the reason a save was rejected, never its content.

## Migration from BinaryFormatter

For a shipped game with old `BinaryFormatter` saves:

1. Identify legacy files by the absence of your new magic and the NRBF header (`NrbfDecoder.StartsWithPayloadHeader`). Do not call `BinaryFormatter` on them.
2. Read them with [`System.Formats.Nrbf`](https://learn.microsoft.com/en-us/dotnet/standard/serialization/binaryformatter-migration-guide/read-nrbf-payloads): `NrbfDecoder.Decode` returns records and, per Microsoft, treats all input as untrusted: no type loading, no recursion, no preallocation from untrusted sizes. It decodes structure; mapping to your new state is your code, with your own depth and size caps (`LegacyNrbf.ReadRoot`). Use the stable 10.0.x package: the 9.0.x packages flag the API as evaluation-only (`SYSLIB5005`) when built.
3. Convert to the new DTOs, validate, write the new container through the normal atomic path, and keep the original as `slot.legacy` until the new file verifies. Keep it for several releases.
4. Log migration success and failure counts. Stage the rollout.
5. Remove the legacy reader later, after telemetry shows it is unused.

Unity: BinaryFormatter is not present in all configurations; check your project's .NET profile. IL2CPP strips code that is only reached by reflection: reflection-based serialisers need `[Preserve]` or a `link.xml` ([managed code stripping](https://docs.unity.com/en-us/engine/6000.3/manual/programming-environment/script-compilation/managed-code-stripping)), and the first on-device test is the proof. Prefer a codec that does not rely on reflection over private members.

## Accessibility and player communication

- Autosave icons need a non-colour, non-motion cue and a text or audio equivalent for screen readers and players who cannot see a corner icon.
- Error messages say what happened and what to do ("Your save could not be written because the disk is full. Free space and try again."), not a code. Offer "restore previous save" and "export files for support" in the UI.
- Conflict dialogs show readable facts (play time, location, last saved, device) and are operable by controller and screen reader.
- Never lose a manual save to an autosave; never ask the player to pick between two unlabelled slots.

## Deployment

- Ship the schema version in the build and log it with crash reports, plus the save container version.
- Add a debug command that dumps a save's header and validation result and a menu item that exports the save folder as a zip, so support can see a real file.
- Stage migrations: the first release that can read a new schema also writes it only after it has run in beta. A schema bump is a one-way door.
- Run the migration test over the frozen sample saves in CI on every change to the state type.
- Antivirus and cloud-sync tools touching the folder cause intermittent sharing errors on Windows: keep the retry, and keep the folder small.
- Never write saves into the install directory; updates and verification can delete them.
