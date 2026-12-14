# Architecture: how a save system is put together

Contents: [Layers](#layers) · [What goes in a save](#what-goes-in-a-save) · [Format choice](#format-choice) · [Container format](#container-format) · [Versioning and migrations](#versioning-and-migrations) · [Slots, revisions and identity](#slots-revisions-and-identity) · [Cloud model](#cloud-model) · [Threat model](#threat-model) · [Indie versus large team](#indie-versus-large-team) · [Extensibility](#extensibility)

## Layers

Keep five layers apart. Most save bugs come from collapsing two of them.

| Layer | Owns | Must not know about |
|---|---|---|
| State capture and restore | Turning live game objects into a plain snapshot and back | Files, formats, versions |
| Codec and migrations | Snapshot to bytes, old schemas to the current one, validation | Where bytes are stored |
| Container | Magic, versions, length, checksum, compression, size limits | What the payload means |
| Storage | Atomic durable replace, backups, recovery, platform paths | Schema |
| Sync | Cloud upload, download, conflict detection | Payload contents (except display metadata) |

The tested core in [examples/savekit](../examples/savekit/SaveEnvelope.cs) follows this split: `SaveCodec.cs` (codec and migrations), `SaveEnvelope.cs` (container), `SaveFiles.cs` and `SaveStore.cs` (storage), `CloudSync.cs` (sync), `AsyncSaveWriter.cs` (threading). Capture and restore stay in the game because only the game knows its objects.

## What goes in a save

Save the minimum that reconstructs play, not the scene.

- Save: player progress and stats, inventory and quest state, world flags and counters, positions of things that moved from their authored state, random seeds and RNG state if replays or reproducible loot matter, the game build and content version that wrote it.
- Do not save: anything derivable from content (mesh, material, prefab contents), caches, UI layout, transient effects, references by memory address or instance ID.
- Refer to content by stable string or integer IDs defined in data, never by engine object references or array index into a list that designers can reorder. Renaming or deleting a content ID later needs a migration.
- Keep settings (volume, bindings, accessibility) apart from progress. They have different lifetimes: settings are per device and should not be overwritten by a cloud progress download; progress follows the player. Engine preference stores (Unity PlayerPrefs, Godot ConfigFile, `bevy_settings`) suit settings and are a poor home for progress.
- Separate profile data (cross-slot unlocks, statistics) from slot data. A corrupt slot should not cost the profile.
- Decide what a save does not restore and say so in the design: most games restore at checkpoints or hubs, not mid-frame. Restoring mid-combat state multiplies edge cases (pending timers, animation states, physics contacts) for little player value.

Capture produces a snapshot made only of plain data (numbers, strings, lists, maps). Capturing is the only work that must run on the game thread; everything after it can leave that thread, which is what makes [saving without hitches](performance.md) possible.

## Format choice

| Option | Choose when | Costs |
|---|---|---|
| JSON (text) | Default for small and medium saves; debuggable; forgiving to schema change; every engine has a parser | Larger and slower than binary; numbers are doubles in many parsers (see below); player-editable unless you decide you do not care |
| Binary with explicit field tags (protobuf, MessagePack, FlatBuffers, a hand-written tagged format) | Large saves (tens of MB), tight load times, console certification size limits | Needs a schema tool or discipline; harder to inspect |
| Engine-native archive (Unreal `FArchive` and `USaveGame`, Godot `var_to_bytes`) | Unreal projects that already use it; Godot data-only Variants | Tied to the engine's own versioning rules; verify the security stance first |
| Engine object serialiser (Unity `JsonUtility`, Godot `Resource` `.tres`/`.res`, .NET `BinaryFormatter`) | Only where its limits are acceptable | `JsonUtility` handles public or `[SerializeField]` fields of serialisable types and has no migration or polymorphism story; Godot resources can carry scripts; `BinaryFormatter` must not be used (below) |
| SQLite | Many independent records, partial updates, queries, large persistent worlds | A dependency per platform; still needs backups and a schema version (`PRAGMA user_version`); atomicity comes from its journal, which you must configure and test |

Rules of thumb:

- Pick a format whose parser you can bound: maximum size, maximum nesting, maximum element count. Newtonsoft.Json and System.Text.Json both have a `MaxDepth`, and System.Text.Json documents a default of 64 ([JsonSerializerOptions.MaxDepth](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsonserializeroptions.maxdepth?view=net-11.0)). The Newtonsoft default has changed between versions: set it explicitly.
- JSON numbers: integers above 2^53 do not survive a parser that reads every number as a double. Store 64-bit IDs and large counters as strings, or use a binary format. Verify what your engine's parser returns (`typeof` in GDScript) instead of assuming.
- Floating point round trips need the shortest round-trip form or the raw bits, otherwise a save-load-save cycle drifts. Test it.
- Never put a format's type-name feature on the load path. Type names in a file mean the file chooses which code runs ([threat model](#threat-model)).

## Container format

Wrap every payload in a small fixed header that stays readable forever, whatever the payload format becomes. The reference container (80 bytes, little-endian) holds a magic with line-ending and EOF bytes (as PNG does, so text-mode transfers are detected), a container version, flags, schema version, revision, saved-at time, stored and raw lengths, play time, and a SHA-256 over the header and stored payload.

Why each field exists:

| Field | Reason |
|---|---|
| Magic | Tells "not a save" from "damaged save", and detects legacy files that predate the container |
| Container version | Lets the container itself evolve; an old build can say "needs a newer build" instead of "corrupt" |
| Schema version | Selects migrations. Separate from the container version because they change at different rates |
| Lengths | Detect truncation, and bound allocation before decompressing |
| Checksum | Detects accidents (truncation, bit rot, partial sync, wrong file). It is not security: anyone can recompute it |
| Revision | Orders saves of one slot on one device; used for recovery, not for cross-device decisions |
| Saved-at, play time | Display only. Never decide between two saves from a wall-clock value |

Read the header, and reject on size and structure, before touching the payload. Run the checksum before parsing: parsing is the attack surface.

Compression: gzip or deflate with an exact expected raw length in the header. Reject a raw length larger than the limit, and larger than the stored length times the maximum deflate ratio (about 1032:1), before allocating. The tested code does both.

Encryption and signing: encryption with a key inside the game hides nothing from a determined player and does not make a shared file trustworthy; do not use it to claim safety. A signature (Ed25519, ECDSA) verified with a public key in the game proves a file came from a holder of the private key. That is only useful when a server signs the save. A client-signed save carries the same key everywhere.

## Versioning and migrations

- Store an integer schema version in every save from the first build. Without one, the first migration has to guess.
- Migrate on the parsed document (a JSON tree, a dictionary), one step per version: v1 to v2, then v2 to v3. A chain of small steps means each version of the game needs only one new step and old saves reach the present by composition. Do not keep one loader per historical class layout.
- Migrate before binding to typed classes. Renames, splits and merges are easiest on an untyped tree and impossible once the field has gone from the class.
- Make steps pure: same input, same output, no I/O, no clock, no randomness (or seeded from the save). Then each step is unit-testable with a frozen sample file.
- Never edit a published step. A step is part of the history; fix mistakes with a new step.
- Keep frozen sample saves from every shipped version in the repository (`tests/data/save_v1.json`). A migration test that loads each and checks the invariants is the single most valuable save test.
- Newer-than-supported saves must not load. Report "made by a newer version" and leave the file untouched. Falling back to an older backup would silently discard progress and then overwrite the newer file at the next save.
- Prefer additive change. New optional fields with defaults need no migration; removal and reinterpretation do. A reinterpreted field needs a new name, not a changed meaning.
- Migrate on load, write back only on the next normal save. Writing during load makes a failed migration destructive and complicates read-only media.
- Downgrade is not supported by chains. If you need it (beta branches, rollbacks), keep the original file as a backup before the first migrated write and tell the player what happened.
- Engine-native versioning exists and is worth using inside that engine: Unreal's custom versions (`FCustomVersionRegistration` with a GUID, per the [asset versioning docs](https://dev.epicgames.com/documentation/unreal-engine/versioning-of-assets-and-packages-in-unreal-engine?lang=en-US)) are designed for `FArchive` serialisation; they do not help a JSON payload.

## Slots, revisions and identity

- A slot is a unit of atomic replacement: one container file with its backups. Several files that must agree (profile plus slot) need either a single combined file or a manifest written last that names the exact files and their checksums.
- Slot names are program-chosen identifiers (`slot1`, `auto`). Player-visible names live inside the save. A player-typed string used as a file name invites path traversal and reserved device names on Windows (`CON`, `NUL`, trailing dots and spaces; see [Naming Files](https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file)).
- Autosave and manual saves are different slots, or at least different generations. Rotating the autosave must not overwrite the player's deliberate save.
- Revision counts saves of a slot on one device. The content hash identifies one exact file and is what cloud comparison uses.

## Cloud model

The question is never "which is newer" but "what did both sides last agree on". Keep, per slot and per device, the content ID both sides held at the end of the last successful sync (the agreed ID), stored outside the synced folder.

| Local | Cloud | Result |
|---|---|---|
| Equal | | In sync |
| Differs, cloud equals agreed | | Local is ahead: upload |
| Differs, local equals agreed | | Cloud is ahead: download |
| Differs from both | Differs from agreed | Conflict: both changed independently |
| Exists | Absent | Upload |
| Absent | Exists | Download |
| Differs, no agreed ID | | Conflict: no common ancestor, do not guess |

This is `CloudSync.Decide`, tested with a two-device simulation including a device whose clock is far in the past. Why not timestamps: file modification time and `SavedAt` come from clocks that are wrong, changed by sync clients that rewrite files, reset by restore, and unrelated across devices. A save made offline on a laptop with a bad clock loses to an old desktop save and the player loses a chapter.

Conflict resolution options, in order of preference:

1. Keep both. Show the player each copy with meaningful facts (play time, location, chapter, last saved, device name) and let them pick. Keep the loser as a backup, never delete it.
2. Merge by explicit rules where the data is monotonic: unlocked-set union, max of counters, newest per-key with a logical clock. Only for data with a defined merge. Do not merge world state.
3. Prefer-newer by a logical clock (revision plus device ID, vector clock) for games where one winner is acceptable. Still keep the other as a backup.

Steam Cloud, Xbox and other platform clouds run their own sync and may resolve conflicts with their own UI; check that your game's own rules do not fight them (see [engines.md](engines.md) and [implementation.md](implementation.md)). Local-only game state (graphics settings, device-specific paths) must stay out of synced files.

## Threat model

A save file is untrusted input even in a single-player game. It arrives from other players (Discord, forums, mod sites), from a cloud service, from a corrupted disk and from a different version of your game. Consequences range from crashes and soft-locks to code execution through unsafe deserialisation.

| Threat | Mechanism | Defence |
|---|---|---|
| Code execution | Format lets the file name types or scripts to instantiate (`BinaryFormatter`, Newtonsoft `TypeNameHandling` other than `None`, Python `pickle`, Godot `.tres`/`.res` with scripts, `bytes_to_var_with_objects`) | Data-only format; the loader never reads type names from the file; no engine resource loader on save files |
| Denial of service | Huge lengths, deep nesting, decompression bombs, billion-element arrays | Limits on file size, raw size, depth and counts, checked before allocation |
| Logic abuse | Negative gold, item IDs that do not exist, cyclic references, out-of-range indices | Validation after parse and before apply; clamp or reject |
| Cheating | Player edits their own save | Usually acceptable in single player. Server-authoritative state for anything competitive. Checksums and encryption do not stop it |
| Path attacks | Slot or file name taken from the file or from the player | Program-chosen names; never join paths from save contents |
| Tamper by sync partner | Wrong or stale cloud copy | Checksum plus agreed-ID logic; verify downloads before install |

[BinaryFormatter](https://learn.microsoft.com/en-us/dotnet/standard/serialization/binaryformatter-security-guide) is documented by Microsoft as not safe to use on untrusted data, with a `SerializationBinder` named as insufficient; it was removed in .NET 9 (the APIs remain but always throw `PlatformNotSupportedException`, per the [migration guide](https://learn.microsoft.com/en-us/dotnet/standard/serialization/binaryformatter-migration-guide/)). The [OWASP deserialisation cheat sheet](https://cheatsheetseries.owasp.org/cheatsheets/Deserialization_Cheat_Sheet.html) gives the general rule: prefer data-only formats, and treat allow-lists as defence in depth.

## Indie versus large team

| Concern | Small team | Larger team or live service |
|---|---|---|
| Format | JSON in an envelope | Versioned binary schema, code generation, a schema registry |
| Migrations | Hand-written steps and frozen samples | Same, plus telemetry on migration failures and staged rollout |
| Storage | `persistentDataPath`, `user://`, `Saved/SaveGames` plus backups | Platform save APIs, a server-side profile, local cache |
| Cloud | Platform auto-sync (Steam Auto-Cloud) plus the agreed-ID guard | Own backend with versioned writes and server-side merge |
| Cheating | Ignore | Server-authoritative; save is a cache |
| Testing | The tests in [testing.md](testing.md) | Plus corruption corpora from production, soak tests on devices, fuzzing in CI |
| Support | A "save exported" debug bundle | Player-facing recovery tooling and support scripts |

## Extensibility

- Mods: give each mod its own namespace inside the payload (`mods.<id>`), store the list of mods and versions in the header, and refuse or quarantine data from missing mods rather than dropping it. Never let mod data change the container.
- DLC and content updates: new content IDs must be optional on old saves, and removed content must have a migration or a tombstone.
- New platforms: the container and codec are platform-neutral; only `ISaveFiles` changes. Keep the storage interface small (read, durable write, replace, delete, directory sync) so a console or web backend fits behind it.
- Multiple profiles or users: one directory per user; on consoles the platform defines the user and the container.
