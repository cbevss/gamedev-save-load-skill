# Performance: saving and loading without hitches

Contents: [Where time goes](#where-time-goes) · [Budgets](#budgets) · [Techniques](#techniques) · [Memory](#memory) · [Measuring](#measuring) · [Load time](#load-time)

All numbers here are illustrative targets, not measurements. Nothing was measured in an engine; measure your own saves with the methods below.

## Where time goes

| Stage | Scales with | Usual culprit |
|---|---|---|
| Capture (walk objects, copy into a snapshot) | Object count, reflection cost | Per-object reflection, string allocation, touching engine objects |
| Encode (JSON or binary) | Payload size | Text formatting, boxing, one giant string |
| Compress | Payload size, level | High compression levels; use a fast level for saves |
| Hash | Payload size | Rarely significant |
| Write and flush | Device latency, size | `fsync` on slow storage (SD cards, handhelds, spinning disks) |
| Verify (read back) | Size | Small; keep it |
| Directory sync and replace | Metadata latency | Antivirus, sync clients |

The device stages are the longest and are entirely off the game thread in a correct design. Capture cannot leave the game thread, so shrink and spread it.

## Budgets

Illustrative targets for a 60 fps game (frame budget 16.7 ms):

| Budget | Target |
|---|---|
| Game-thread time per frame spent on save capture | At most 1-2 ms, spread across frames |
| Game-thread time to hand a snapshot to the writer | Under 0.1 ms (a reference and a lock) |
| Whole checkpoint save, capture to replaced | Under 1 s on target storage, with an indicator for the whole duration |
| Suspend or quit wait | Bounded, for example 2 s |
| File size | As small as the game allows; platform and cloud quotas set hard limits |

## Techniques

1. Do less: save deltas against authored state, skip derivable data, store IDs not objects.
2. Dirty tracking: flag changed entities and re-capture only those into a persistent in-memory snapshot, so a checkpoint only assembles and writes. The cost moves to the moment of change.
3. Time-slice capture: process N objects per frame until the snapshot is complete, with a generation counter so a change mid-capture marks records dirty. Prefer a quiet moment (door, transition) so the world is consistent.
4. Snapshot as plain structs: copy numbers and IDs out of objects; the worker never touches an engine object.
5. Reuse buffers: encode into a pooled buffer instead of one huge string. `SaveEnvelope.Pack` allocates one file-sized array; for very large saves stream to the temp file and hash incrementally.
6. Split by region or system when one file gets large: a file per region written only when dirty, plus a small manifest written last that names the files and their checksums. The manifest write is the commit.
7. Coalesce requests: a burst of triggers produces two writes. The tested writer shows 51 requests becoming 2 writes.
8. Use fast compression (`CompressionLevel.Fastest`, or LZ4 or Zstd where available), or none for saves under a few MB. Compression buys cloud quota and transfer time more than disk space.
9. Defer cloud upload to idle moments and exit; never block gameplay on the network.
10. Avoid GC spikes: reuse lists in capture, avoid LINQ and string concatenation in loops.

## Memory

- Peak memory during a save is roughly snapshot plus encoded buffer plus compressed buffer plus the temp file read back for verification. For a 30 MB payload that is well over 90 MB transient: budget it on memory-limited platforms, or stream.
- A pooled snapshot avoids garbage but must not be mutated while the worker holds it; double-buffer.
- On load, enforce limits before allocation so a hostile file cannot exhaust memory. The file length and header lengths are enough for that check.

## Measuring

1. Time each stage and log it with the save size: capture, encode, compress, write, verify, replace.
2. Use the engine profiler to find the game-thread spike: Unity Profiler with a `ProfilerMarker` around capture, Unreal Insights for the save call on the game thread track, the Godot profiler or monitors.
3. Test on the slowest target storage with a realistic worst-case save (end of game, not a new file), on a device and not only in the editor.
4. Repeat 100 saves in a row and record the worst frame, not the average. Hitches are tail events.
5. Check with antivirus on, on Windows.
6. Record save size over a long session; unbounded growth is a leak in the data.

Acceptance (illustrative): no frame over budget attributable to saving in 100 consecutive worst-case saves on target hardware; file size within the platform quota with headroom; load time inside the loading screen budget.

## Load time

- Show slot menus from `Peek` (header read only), not by decoding every save.
- Decode on a worker, apply on the game thread in slices, show progress.
- A migration runs once per old file. It may be slow but must show progress and must not touch the file until it succeeds.
- Validate before applying, so a bad save fails before world state is half replaced.
