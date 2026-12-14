# Testing

Contents: [What to automate](#what-to-automate) · [Crash and power-loss tests](#crash-and-power-loss-tests) · [Hostile input](#hostile-input) · [Migration tests](#migration-tests) · [Concurrency](#concurrency) · [Cloud tests](#cloud-tests) · [On-device checks](#on-device-checks) · [Acceptance criteria](#acceptance-criteria) · [Running the shipped tests](#running-the-shipped-tests)

## What to automate

| Area | Test | Fails when |
|---|---|---|
| Container | Round trip; flip every byte; truncate at every length; forged header with valid checksum | Corruption is accepted or reported as the wrong class |
| Limits | Oversized file, claimed size over the limit, compression bomb, understated size | Allocation happens before rejection |
| Codec | `$type` ignored; deep nesting; duplicate keys; trailing data; bad UTF-8; wrong types; out-of-range values | A hostile file builds a type, crashes, or is applied |
| Migration | Every frozen old save loads and reaches the expected state; a failing step is wrapped; newer version refused | A shipped version cannot be read |
| Storage | Rotation, recovery from each corrupted copy, newer temp promoted, partial temp ignored, bad slot names | A good backup is replaced by a damaged file |
| Crash | Power loss at every step of a save | Any crash point leaves no valid save |
| Async | Coalescing, failure reported and survivable, many producers, shutdown drain | Lost final state, dead worker, torn writes |
| Cloud | Decision table; two-device simulation with a skewed clock; corrupt download refused | A side is overwritten without both being kept |
| Legacy | Old format reads without running code; every truncation and random mutation fails cleanly | A callback or type instantiation occurs |

## Crash and power-loss tests

Killing the process is not a power-loss test: the OS keeps unwritten pages and finishes them. Use a model.

The shipped `SimFs` keeps a live namespace and a synced namespace and marks each file's data as durable or not. After a "crash" at operation N it builds the disk two ways: directory changes since the last sync lost, or kept. Any file whose data was not forced to disk comes back as zeros of the right length. The test runs a save from every crash point in both variants, then loads with a fresh store and asserts the player has the previous or the new save.

Make the harness able to fail. Two negative controls ship with it: the "write without flush, delete, move" sequence must lose a save at some crash point, and a store whose writes are not durable must too. If a control passes, the simulator cannot see the bug and the main test proves nothing.

Hardware checks for release candidates: loop saves on the target device (handheld, phone, SD card), cut power or remove storage at random times for a few hundred cycles, then count loads that fall back to backup against loads that fail outright. Zero outright failures is the criterion; fallbacks are acceptable.

Fault injection beyond power loss: fail each I/O call with an exception (`GateFiles` injects a write failure), return short reads, change the file between length check and read, deny permission, report disk full. Assert the previous save is untouched and the error is surfaced.

## Hostile input

- Mutation: flip, delete and insert bytes in a valid save in a seeded loop. The loader may reject, but must not crash, hang, exceed limits or run code.
- Truncation at every length.
- Structure attacks: nesting 100,000 deep, 10 million tiny array elements, duplicate keys, very long strings, numeric overflow, NaN and infinity, negative counts, self-referencing IDs, a `$type` naming a sentinel type.
- Container attacks: lengths that lie, impossible compression ratios, undefined flags.
- Run these under a timeout so a hang fails the test and does not hang the build.
- Legacy: payloads from the real old serialiser, plus the same mutation loops.

## Migration tests

- Keep one real file per shipped schema in `tests/data`. Load each in CI and assert specific values after migration (gold carried over, items preserved), not only "no exception".
- Round trip: save, load, save yields identical bytes (excluding revision and time) when nothing changed. A failure exposes a lossy field.
- Forward guard: a file with schema N+1 is refused without touching disk.
- Fault injection: throw in step k; the original file must be unchanged.

## Concurrency

- Hammer the writer from many threads over several slots, then shut down; each slot's last request must be the one on disk, valid.
- Hold the worker mid-write (`GateFiles`), enqueue a burst, release; expect two writes and the newest state.
- A failed write must not stop later writes.
- Shut down with writes queued; assert the queue drains or the timeout elapses and nothing is torn.
- In your own game code, mutate the live state after `Request`; if the saved data changes, capture is not copying.

## Cloud tests

- Decision table over every combination of local, remote and agreed (present or absent, equal or different).
- Two-device scenario: A uploads, B downloads, both play offline, A syncs, B sees a conflict and nothing is lost. Repeat with B's clock decades behind.
- Corrupt and newer-version downloads are refused with local data intact.
- An interrupted upload or download leaves the agreed ID unchanged.
- Manual platform check: with Steam Cloud, install on two machines, save on both offline, go online, and confirm neither side is silently discarded.

## On-device checks

- IL2CPP or AOT: load a save written by an editor build, and the reverse.
- Full storage: fill the disk, save, expect a clear error and an intact previous save.
- Suspend and resume on mobile during a save; kill from the task switcher.
- Read-only install directory, restricted permissions, a path with spaces and non-ASCII characters.
- Round trip every platform pair through cloud sync.
- Accessibility: autosave indicator and conflict dialog work with a screen reader and a controller.

## Acceptance criteria

| Criterion | Measure |
|---|---|
| No crash point loses the slot | 0 failures in the crash matrix, both directory variants, first-save and existing-save cases |
| Every frozen old save loads | 100% of `tests/data` files migrate and pass assertions |
| Hostile files are bounded | Each hostile case rejected within a fixed time and memory limit; no code or type instantiated |
| No silent data loss | Newer-version, intact-but-invalid and all-copies-damaged cases leave every file in place and report an error |
| Async save is hitch-free (illustrative) | No frame over budget attributable to saving in 100 consecutive worst-case saves on target hardware |
| Cloud never discards a side | Conflict scenarios keep both copies |
| Negative controls fail | The naive writer is detected by the simulator |

## Running the shipped tests

```text
python tests/run.py --strict
dotnet run --project tests/dotnet/SaveKit.Tests -c Release
```

The test project builds `examples/savekit` (.NET Standard 2.1, C# 9, warnings as errors), prints one line per check and exits with the number of failures. Frozen-data and device tests belong in the game project, since they need the game's own state type.
