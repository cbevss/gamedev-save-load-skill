---
name: gamedev-save-load
description: "Build save systems: serialisation, schema versions and migrations, atomic writes, checksums, backups and corruption recovery, autosave without hitches, cloud conflicts, cross-platform paths, untrusted save files. Use for corrupted, lost or incompatible saves, or unsafe deserialisation such as BinaryFormatter. Not for replays (gamedev-replay)."
license: MIT
metadata:
  author: cbevss
  version: "1.0.0"
---

# Save systems

Design, build, review and repair the part of a game that writes progress to storage and reads it back: serialisation, schema versions and migrations, atomic and durable writes, checksums, backups, corruption recovery, saving without hitches, cloud conflicts, cross-platform paths and untrusted save files. Core principle: a save file is untrusted input from the past, and a write is a crash waiting to happen. Every load must either produce a valid state or leave every file untouched and say why; every write must leave the player with a complete save whenever power is cut.

## First questions to settle

1. Which engine and platforms ship (Windows, Linux or Steam Deck, macOS, mobile, web, consoles)? This sets the storage API and durability tools.
2. Does a save format already ship? If yes, old files must keep loading: ask for sample files, and for `BinaryFormatter`, Godot `.tres` or `pickle` use, plan the exit first.
3. How big is a worst-case save, and how often is it written? Size and frequency decide the format and the threading model.
4. Is there cloud sync (Steam Cloud, console, own server) and can a player use two devices? That requires the conflict design.
5. Who can produce save files besides the game: the player, other players, mods, a server? That sets the trust boundary.
6. Is cheating a concern? If it is competitive, state belongs on a server and the save is a cache.
7. What must not be lost: manual saves, unlocks, purchases? Order protection by value.

## Decision tables

| Need | Choose | Avoid |
|---|---|---|
| Format, small or medium save | JSON in a versioned container | Engine object serialisers with type names |
| Format, large or fast-loading save | Tagged binary (protobuf, MessagePack, FlatBuffers) | Raw struct dumps |
| Many independent records | SQLite with `user_version` | Rewriting one huge file per change |
| Replace a file | Temp file, flush to disk, verify, replace, sync directory | Delete then move; overwrite in place |
| Newer-than-known save | Refuse, keep files | Falling back to an older backup |
| Damaged save | Fall back to a backup, quarantine the damaged file | Silent "new game" |
| Cloud compare | Agreed content ID kept outside the synced folder | File time or in-save timestamp |
| True cloud conflict | Keep both, player chooses | Overwrite the "older" one |
| Threading | One writer per slot, coalesced, immutable snapshot | Reading live objects from a worker |
| Legacy `BinaryFormatter` | `System.Formats.Nrbf` reader, rewrite, keep original | Allow-list binder, re-enabling the formatter |

| Engine | Default approach (details in [references/engines.md](references/engines.md)) |
|---|---|
| Unity | SaveKit or Newtonsoft over `persistentDataPath`, async writer, flush on pause; synchronous on Web |
| Unreal | `USaveGame` or own container, coalesced per slot, measure game-thread serialisation first |
| Godot | GDScript container plus JSON, no object decoding; C# when atomic Windows replace matters |
| Web | IndexedDB, strict durability, save on `visibilitychange`, export file |
| Bevy, native | Plain struct, limited format, temp, sync, rename on `IoTaskPool` or a worker |

## Workflow

1. Inventory state. List what must persist and what is derived. Exit check: every item has a stable ID and an owner; nothing refers to an object by address.
2. Define the snapshot (plain data) and the schema version. Exit check: the snapshot can be built without files and compared in a test.
3. Pick format and container ([architecture.md](references/architecture.md)). Exit check: magic, container version, schema, lengths and checksum are in the header; limits are numbers in code.
4. Write the codec with limits and validation. Exit check: hostile-input tests pass (depth, size, duplicate keys, type names).
5. Add migrations as one step per version on the parsed document. Exit check: a frozen sample of every shipped version loads and asserts values; a newer version is refused.
6. Implement the storage sequence and recovery ([implementation.md](references/implementation.md)). Exit check: the crash matrix passes with both directory-sync outcomes, and the negative control fails as it should.
7. Move writing off the game thread with coalescing and a bounded shutdown. Exit check: 100 worst-case saves with no frame over budget on target hardware (illustrative target).
8. Add cloud and platform handling if needed. Exit check: the two-device conflict scenario keeps both copies; downloads are verified before install.
9. Tell the player: autosave indicator, save errors, recovery and conflict screens. Exit check: each failure class in the table below has a visible message and a next step.
10. Ship with diagnostics: schema version in logs, a header dump command, a support export. Exit check: support can classify a bad file in minutes.

## Non-negotiable rules

1. Never use `BinaryFormatter` for saves, and never re-enable it. It is unsafe on untrusted data, and a `SerializationBinder` does not fix that; it was removed in .NET 9.
2. Never let the file name types or scripts: no Newtonsoft `TypeNameHandling` other than `None`, no `ResourceLoader` or `bytes_to_var_with_objects` on saves, no `pickle`. The file would choose which code runs.
3. Never delete the live file before the replacement is complete and verified. A crash between steps would leave nothing.
4. Atomic is not durable: force the temp file to disk before the rename. A rename alone can yield a correct-length file of zeros after power loss.
5. Never fall back to a backup when the file is from a newer version or intact but unusable. The fallback hides the cause and the next save destroys the newer progress.
6. Never decide between two cloud copies by timestamp. Clocks differ and sync tools rewrite file times.
7. Never read live engine objects from a worker thread. Hand over an immutable snapshot.
8. Limit file size, decompressed size, nesting depth and counts before allocating. A save is an attack surface and a corruption victim.
9. Never overwrite a manual save with an autosave, and never rotate a damaged file into the backups.
10. A checksum is not a signature, and client-side encryption is not security. Use them to detect accidents, not to trust a file.
11. Never put absolute paths, secrets or personal data in a save; use the engine's data path and program-chosen slot names.
12. Never edit a published migration step. Add a new one.

## Failure, cause and fix

| Failure | Cause | Fix |
|---|---|---|
| Zero-byte or zero-filled save after power loss | Rename without flushing data | Flush temp to disk, verify, replace, sync directory |
| Save missing after crash during save | Delete then move | Atomic replace; promote a valid newer temp on load |
| Old saves fail after a patch | Missing or edited migration | New step; frozen-sample test |
| Player "lost progress" across machines | Timestamp conflict rule | Agreed-ID decision; keep both |
| Hitch on every checkpoint | Capture or serialise on the game thread | Dirty tracking, sliced capture, worker encode |
| Works in editor, empty after IL2CPP build | Stripping | `[Preserve]` or `link.xml`; test on device |
| Crash or memory spike loading a shared file | No limits | Size, depth and ratio limits before allocation |
| Code ran when a save loaded | Type names or resources from the file | Data-only format; remove loader |
| Web save disappears | Eviction, private mode, save on unload | `persist()`, export file, save on `visibilitychange` |
| Save from newer build overwritten | Fallback or silent migration | Refuse and report; never write |

More in [references/troubleshooting.md](references/troubleshooting.md).

## Acceptance criteria

- Crash matrix: 0 lost slots across every step, both directory-sync outcomes, first save and existing save.
- Every frozen sample from every shipped version migrates and passes value assertions (100%).
- Every hostile-input case is rejected within a fixed time and memory limit, with no type instantiation.
- Newer-version, intact-but-invalid and all-damaged cases leave all files in place and show a message.
- Worst-case save causes no frame over budget in 100 consecutive saves on target hardware (illustrative target; measure).
- Two-device conflict simulation, including a skewed clock, keeps both copies.
- At least one negative control (naive writer) fails in the simulator.

## Read when

| Read | When |
|---|---|
| [references/architecture.md](references/architecture.md) | Choosing layers, format, container, migration approach, cloud model, threat model |
| [references/implementation.md](references/implementation.md) | Writing the atomic sequence, recovery, async writer, cloud, paths, web storage, consoles, BinaryFormatter exit |
| [references/engines.md](references/engines.md) | Unity, Unreal, Godot, web, Bevy or native specifics |
| [references/compatibility.md](references/compatibility.md) | Checking what is tested, documented or needs an SDK |
| [references/performance.md](references/performance.md) | Hitches, budgets, memory, profiling |
| [references/troubleshooting.md](references/troubleshooting.md) | Diagnosing a bad save from symptoms |
| [references/testing.md](references/testing.md) | Writing crash, hostile-input, migration, concurrency and cloud tests |
| [references/sources.md](references/sources.md) | Checking where a claim came from |
| [examples/README.md](examples/README.md) | Finding and running the C# core and engine examples |
| [examples/savekit](examples/savekit/SaveStore.cs) | Copying the tested store, envelope, codec, writer, cloud logic |
| [examples/godot/save_store.gd](examples/godot/save_store.gd) | Godot 4 data-only save store |

## Related skills

| Skill | Use it for | If not installed |
|---|---|---|
| `gamedev-replay` | Deterministic replays and their version compatibility | Keep replay data out of saves and say replay needs its own format |
| `gamedev-inventory-crafting` | Inventory and crafting state that gets saved | Save item IDs and counts only; validate on load |
| `gamedev-steam-publishing` | Steamworks setup, Auto-Cloud configuration | Follow the Steam notes in implementation.md and the Steamworks docs |
| `gamedev-progression` | What the game stores about progression | Treat its data as plain fields in the snapshot |
| `gamedev-modding` | Untrusted mod data and mod loading | Namespace mod data and apply the untrusted-data rules here |
| `gamedev-authoritative-server` | Server-held player state | Treat the local save as a cache and the server as authoritative |
| `gamedev-multiplayer-sync` | Network replication (not persistence) | Do not reuse network serialisation for saves without a container |
| `gamedev-build-release` | Shipping builds, stripping, packaging | Check IL2CPP and platform build settings by hand |
| `gamedev-playtesting` | Finding save bugs with players | Add the support export and run the device checks in testing.md |
| `gamedev-memory-profiling` | Peak memory during a save | Use the engine profiler and the measuring steps in performance.md |
| `gamedev-npc-dialogue` | Dialogue state to persist | Save flags and node IDs only |
| `gamedev-quest` | Quest state to persist | Save quest IDs, stage and counters; migrate on rename |
