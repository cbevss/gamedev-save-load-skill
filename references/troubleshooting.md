# Troubleshooting

Contents: [Debugging procedure](#debugging-procedure) · [Symptom table](#symptom-table) · [Collecting a bundle](#collecting-a-bundle)

## Debugging procedure

1. Get the actual files: live, `.tmp`, `.bak1`, `.bak2`, `.corrupt`, plus the log. Do not reason from a description.
2. Inspect the container: size, first 16 bytes (magic), header fields, checksum result.
3. Classify: truncated, zero-filled, wrong magic, checksum mismatch, newer version, intact but invalid, or fine and something else broke.
4. Reproduce with that file in a test and add it (anonymised) to the frozen corpus.
5. Find which step of the [write sequence](implementation.md#the-write-sequence) could produce it, and reproduce with the crash simulator from [testing.md](testing.md).
6. Fix the cause, then add a test that fails without the fix.

## Symptom table

| Symptom | Confirm | Likely cause | Fix |
|---|---|---|---|
| Save is 0 bytes or zeros after power loss or battery death | Length right but bytes zero, or length 0; only on devices that lost power | Data never forced to disk before the rename (atomic but not durable) | Write temp, flush to disk, verify, replace, sync directory; fall back to backup. See [implementation.md](implementation.md#atomic-and-durable-writes) |
| Live file missing after a crash, a `.tmp` remains | Live missing, temp present and valid | Delete before move | Replace atomically; load promotes a valid newer temp |
| Corruption only for some Windows players | Sharing violations in logs | Antivirus or sync client holding the file | Retry with back-off; never fall back to writing in place |
| Save will not load after a patch | Header schema version against the build's | Missing or edited migration step, renamed field | Add a step; test with the frozen sample for that version |
| "Corrupt" save that is actually valid | Checksum matches, parse fails | Parser setting changed, format change without a schema bump | Treat as intact-but-unusable, fix the parser, never overwrite |
| Loads in the editor, fails in an IL2CPP build | Missing members or empty fields | Managed stripping removed members reached only by reflection | `[Preserve]` or `link.xml`; test on device |
| Hitch on every checkpoint | Profile shows a game-thread spike during the save call | Capture and serialisation on the game thread; "async" covers only the write | Dirty tracking, time-sliced capture, snapshot structs, worker encode |
| Quick consecutive saves give a smaller or older file | Overlapping writes to one slot | Two writers racing on one temp name | One writer per slot; coalesce |
| Player lost progress across two machines | Timestamps and cloud logs | Newer-by-timestamp rule, clock skew, sync client rewrote files | Agreed-ID decision; keep both on conflict; verify downloads |
| Save from Windows will not load on Linux | File name case, line endings, separators, locale numbers | Case-sensitive names, text-mode transfer, locale formatting | Lower-case names, magic with line-ending bytes, invariant culture, byte hashing |
| Large IDs or counters change after load | Compare JSON text with loaded value | Parser reads numbers as doubles; integers above 2^53 | Store as strings or use a binary format |
| Negative or enormous stats from a shared file | Validation absent | Untrusted data applied unchecked | Validate and clamp after parse, before apply |
| Freeze or out-of-memory loading one file | File size, nesting depth, array counts | No limits; decompression bomb | Size, depth and ratio limits before allocation |
| Unexpected code ran on load | Save read via `ResourceLoader`, `BinaryFormatter` or `TypeNameHandling` | The file chose the types or scripts | Data-only format; no type names; no engine resource loader on saves |
| Web save gone after days or in private mode | Storage estimate and persist state | Eviction or no persistence | `navigator.storage.persist()`, an export file, tell the player |
| Web save missing after closing the tab | No write seen before hide | Save started on `unload` | Save on `visibilitychange` to hidden; check the transaction completed |
| `QuotaExceededError` | Estimate against usage | `localStorage` limit or origin quota | Move to IndexedDB, compress, drop old backups, tell the player |
| Autosave overwrote the player's chosen save | Slot names in code | Autosave and manual share a slot | Separate slots or generations |
| After restoring a backup the next save is lost | Revisions go backwards | Revision from memory, not from files | Derive the next revision from the best valid file on disk (`SaveStore` does) |
| Cloud copy never updates | Agreed ID not advancing, or inside the synced folder | Agreed ID is a synced file, so devices overwrite each other | Keep it in a local-only file |
| World differs from when it was saved | Diff snapshots | Saved mid-frame, or derived state restored out of order | Save at consistent points; restore in dependency order; test round-trip equality |
| Fails on Steam Deck only | Read-only root, path, battery | Hard-coded path, power loss | Engine data path; durable writes |

## Collecting a bundle

A support export holds: all files of the slot (including `.corrupt`), the build version, schema and container versions, OS, free space, the last 200 log lines about saving, and the validation result for each file (header fields and error code, no payload text). Ask the player's consent before they upload it; saves can contain names.
