// Plain console test runner: no framework. Exit code is the number of failed checks.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using System.Text;
using SaveKit;
using SaveKit.Tests;

int failed = 0, passed = 0;
void Check(string name, Action body)
{
    try { body(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception e) { failed++; Console.WriteLine("FAIL " + name + ": " + e.GetType().Name + ": " + e.Message); }
}
void True(bool condition, string message) { if (!condition) throw new Exception(message); }
SaveDataException Throws(Action action, SaveError expected)
{
    try { action(); }
    catch (SaveDataException e) { True(e.Error == expected, $"expected {expected}, got {e.Error}: {e.Message}"); return e; }
    throw new Exception("expected SaveDataException " + expected + " but nothing was thrown");
}

var limits = new SaveLimits(maxFileBytes: 1 << 20, maxPayloadBytes: 1 << 20);
var codec = new GameCodec();
GameState State(int coins) => new() { Coins = coins, Name = "Ada", Items = new List<string> { "key" } };
byte[] Payload(string json) => new UTF8Encoding(false).GetBytes(json);

// Builds a file with arbitrary header fields and a VALID checksum, as an attacker or a newer build would.
byte[] Forge(byte[] payload, Action<byte[]> patch)
{
    byte[] file = SaveEnvelope.Pack(new SaveHeader(3, 1, 0, 0), payload, false, limits);
    patch(file);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    hash.AppendData(file, 0, 48);
    hash.AppendData(file, 80, file.Length - 80);
    hash.GetHashAndReset().CopyTo(file, 48);
    return file;
}

// ---- envelope ----
Check("envelope round trip, plain and gzip", () =>
{
    byte[] payload = Enumerable.Range(0, 5000).Select(i => (byte)(i % 7)).ToArray();
    foreach (bool gzip in new[] { false, true })
    {
        byte[] file = SaveEnvelope.Pack(new SaveHeader(3, 9, 1234, 777), payload, gzip, limits);
        var header = SaveEnvelope.Unpack(file, limits, out var back);
        True(back.AsSpan().SequenceEqual(payload), "payload differs");
        True(header.SchemaVersion == 3 && header.Revision == 9 && header.SavedAtUnixMs == 1234 && header.PlayTimeMs == 777, "header differs");
        if (gzip) True(file.Length < payload.Length, "gzip did not shrink a repetitive payload");
    }
});
Check("every single-byte change is detected", () =>
{
    byte[] file = SaveEnvelope.Pack(new SaveHeader(3, 1, 5, 5), Payload("{\"Coins\":1}"), false, limits);
    for (int i = 0; i < file.Length; i++)
    {
        byte[] bad = (byte[])file.Clone();
        bad[i] ^= 0x01;
        try { SaveEnvelope.Unpack(bad, limits, out _); throw new Exception("flip at " + i + " was accepted"); }
        catch (SaveDataException e) { True(e.IsDamage, "flip at " + i + " reported as " + e.Error); }
    }
});
Check("every truncation is rejected as damage", () =>
{
    byte[] file = SaveEnvelope.Pack(new SaveHeader(3, 1, 5, 5), Payload("{\"Coins\":1}"), false, limits);
    for (int len = 0; len < file.Length; len++)
    {
        try { SaveEnvelope.Unpack(file.AsSpan(0, len).ToArray(), limits, out _); throw new Exception("length " + len + " accepted"); }
        catch (SaveDataException e) { True(e.IsDamage, "length " + len + " reported as " + e.Error); }
    }
});
Check("newer container version is not damage", () =>
{
    byte[] file = Forge(Payload("{}"), f => BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(8), 2));
    var e = Throws(() => SaveEnvelope.Unpack(file, limits, out _), SaveError.NewerVersion);
    True(!e.IsDamage, "NewerVersion must not allow a fallback to older copies");
});
Check("contradictory header fields are rejected", () =>
{
    Throws(() => SaveEnvelope.Unpack(Forge(Payload("{}"), f => BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(12), 0)), limits, out _), SaveError.MalformedContainer);
    Throws(() => SaveEnvelope.Unpack(Forge(Payload("{}"), f => BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(16), -1)), limits, out _), SaveError.MalformedContainer);
    Throws(() => SaveEnvelope.Unpack(Forge(Payload("{}"), f => BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(32), 999)), limits, out _), SaveError.MalformedContainer);
    Throws(() => SaveEnvelope.Unpack(Forge(Payload("{}"), f => BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(10), 0x8000)), limits, out _), SaveError.MalformedContainer);
});
Check("size limits apply before allocation", () =>
{
    var small = new SaveLimits(maxFileBytes: 4096, maxPayloadBytes: 1024);
    Throws(() => SaveEnvelope.Pack(new SaveHeader(1, 1, 0, 0), new byte[2000], false, small), SaveError.TooLarge);
    Throws(() => SaveEnvelope.Unpack(new byte[5000], small, out _), SaveError.TooLarge);
    // A file whose header claims a 2 GB payload but carries 20 bytes of compressed data.
    byte[] lie = Forge(new byte[20], f =>
    {
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(10), 1);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(36), int.MaxValue);
    });
    var e = Throws(() => SaveEnvelope.Unpack(lie, new SaveLimits(1 << 20, int.MaxValue), out _), SaveError.MalformedContainer);
    True(e.Message.Contains("ratio"), "the impossible ratio must be refused before allocating");
});
Check("a real gzip bomb stays under the payload limit", () =>
{
    byte[] zeros = new byte[8 << 20];
    using var ms = new MemoryStream();
    using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, true)) gz.Write(zeros);
    byte[] stored = ms.ToArray();
    byte[] bomb = Forge(stored, f =>
    {
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(10), 1);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(36), zeros.Length);
    });
    Throws(() => SaveEnvelope.Unpack(bomb, new SaveLimits(1 << 20, 1 << 20), out _), SaveError.TooLarge);
    // Header understates the real size: decompression must not run on past the claim.
    byte[] understated = Forge(stored, f =>
    {
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(10), 1);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(36), 1000);
    });
    Throws(() => SaveEnvelope.Unpack(understated, new SaveLimits(1 << 24, 1 << 24), out _), SaveError.MalformedContainer);
});

// ---- codec, migrations, hostile JSON ----
Check("migration chain upgrades v1 and v2 documents", () =>
{
    var v1 = codec.Decode(Payload("{\"gold\":5,\"name\":\"Old\"}"), 1);
    True(v1.Coins == 5 && v1.Name == "Old" && v1.Items.Count == 0, "v1 not upgraded");
    var v2 = codec.Decode(Payload("{\"Coins\":7,\"Name\":\"Mid\"}"), 2);
    True(v2.Coins == 7 && v2.Items.Count == 0, "v2 not upgraded");
    True(codec.SchemaVersion == 3, "current version");
});
Check("newer or too-old schema is refused", () =>
{
    Throws(() => codec.Decode(Payload("{}"), 4), SaveError.NewerVersion);
    var chain = new MigrationChain<int>(2, x => x + 1);
    Throws(() => chain.Upgrade(0, 1), SaveError.MigrationFailed);
});
Check("migration failure is wrapped and a null step is rejected at construction", () =>
{
    var chain = new MigrationChain<int>(1, x => throw new InvalidOperationException("boom"));
    var e = Throws(() => chain.Upgrade(0, 1), SaveError.MigrationFailed);
    True(e.InnerException is InvalidOperationException, "inner exception lost");
    try { _ = new MigrationChain<int>(1, null!); throw new Exception("null step accepted"); } catch (ArgumentException) { }
});
Check("a $type in the file never builds a .NET type", () =>
{
    int before = Sentinel.Created;
    string json = "{\"Coins\":1,\"Name\":\"x\",\"Items\":[],\"Extra\":{\"$type\":\"SaveKit.Tests.Sentinel, SaveKit.Tests\",\"X\":1}}";
    var state = codec.Decode(Payload(json), 3);
    True(Sentinel.Created == before, "the file instantiated a type it named");
    True(state.Extra is not Sentinel, "Extra became a Sentinel");
});
Check("deep nesting, duplicate keys, trailing data and bad UTF-8 are rejected", () =>
{
    Throws(() => codec.Decode(Payload(new string('[', 100_000)), 3), SaveError.MalformedPayload);
    Throws(() => codec.Decode(Payload("{\"Coins\":1,\"Coins\":2}"), 3), SaveError.MalformedPayload);
    Throws(() => codec.Decode(Payload("{\"Coins\":1} {\"x\":1}"), 3), SaveError.MalformedPayload);
    Throws(() => codec.Decode(new byte[] { 0x7B, 0xFF, 0xFE, 0x7D }, 3), SaveError.MalformedPayload);
    Throws(() => codec.Decode(Payload("[1,2,3]"), 3), SaveError.MalformedPayload);
});
Check("type and range violations become InvalidState", () =>
{
    Throws(() => codec.Decode(Payload("{\"Coins\":99999999999999}"), 3), SaveError.InvalidState);
    Throws(() => codec.Decode(Payload("{\"Coins\":-1}"), 3), SaveError.InvalidState);
    Throws(() => codec.Decode(Payload("{\"Coins\":\"many\"}"), 3), SaveError.InvalidState);
    Throws(() => codec.Decode(Payload("{\"Name\":\"" + new string('x', 33) + "\"}"), 3), SaveError.InvalidState);
});

// ---- store: recovery behaviour ----
SaveStore<GameState> NewStore(ISaveFiles fs) => new(fs, codec, limits);
Check("save then load; revisions increase; backups rotate", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    True(store.Load("a").Status == LoadStatus.NotFound, "empty slot");
    for (int i = 1; i <= 4; i++) True(store.Save("a", State(i)).Revision == i, "revision");
    var r = store.Load("a");
    True(r.Status == LoadStatus.Loaded && r.State!.Coins == 4, "newest not loaded");
    True(fs.Exists("a.bak1") && fs.Exists("a.bak2") && !fs.Exists("a.sav.tmp"), "files after rotation");
    var b1 = SaveEnvelope.Unpack(fs.Read("a.bak1", 1 << 20)!, limits, out _);
    var b2 = SaveEnvelope.Unpack(fs.Read("a.bak2", 1 << 20)!, limits, out _);
    True(b1.Revision == 3 && b2.Revision == 2, $"backups hold revisions {b1.Revision} and {b2.Revision}");
    True(NewStore(fs).Save("a", State(5)).Revision == 5, "a fresh store continues the revision count");
});
Check("damaged main file falls back to a backup and is set aside", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    for (int i = 1; i <= 3; i++) store.Save("a", State(i));
    fs.Live["a.sav"].Data[40] ^= 0xFF;
    var r = NewStore(fs).Load("a");
    True(r.Status == LoadStatus.RecoveredFromBackup && r.State!.Coins == 2, "expected the previous save");
    True(r.Problem != null && fs.Exists("a.sav.corrupt"), "the damaged file must be kept for diagnosis");
    True(fs.Exists("a.sav"), "recovered copy must become the main file");
    var again = NewStore(fs); again.Save("a", State(9));
    True(fs.Exists("a.bak1") && again.Load("a").State!.Coins == 9, "saving after recovery");
});
Check("a damaged main file never pushes a good backup out", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    for (int i = 1; i <= 3; i++) store.Save("a", State(i));
    fs.Live["a.sav"].Data[60] ^= 0xFF;
    store.Save("a", State(4)); // same store instance, no load in between
    True(SaveEnvelope.Unpack(fs.Read("a.bak1", 1 << 20)!, limits, out _).Revision == 2, "bak1 should still hold the last good save");
    True(store.Load("a").State!.Coins == 4, "new save");
});
Check("all copies damaged: nothing deleted, status Unusable", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    for (int i = 1; i <= 3; i++) store.Save("a", State(i));
    foreach (var name in new[] { "a.sav", "a.bak1", "a.bak2" }) fs.Live[name].Data[50] ^= 1;
    var r = NewStore(fs).Load("a");
    True(r.Status == LoadStatus.Unusable && r.State == null && r.Problem != null, "status");
    True(fs.Exists("a.sav") && fs.Exists("a.bak1") && fs.Exists("a.bak2"), "files were removed");
});
Check("a save from a newer build does not fall back to an older copy", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    for (int i = 1; i <= 2; i++) store.Save("a", State(i));
    fs.Live["a.sav"] = new Blob { Data = Forge(Payload("{}"), f => BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(12), 99)), Durable = true };
    var r = NewStore(fs).Load("a");
    True(r.Status == LoadStatus.Unusable && r.Problem!.Error == SaveError.NewerVersion, "must report NewerVersion, not silently load the backup");
});
Check("an older build never overwrites a save from a newer build", () =>
{
    foreach (bool newerContainer in new[] { false, true })
    {
        var fs = new SimFs(); var store = NewStore(fs);
        byte[] newer = newerContainer
            ? Forge(Payload("{}"), f => BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(8), 2))
            : Forge(Payload("{}"), f => BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(12), 4));
        fs.WriteDurable("a.sav", newer);
        True(store.Load("a").Status == LoadStatus.Unusable, "load must refuse it");
        Throws(() => store.Save("a", State(1)), SaveError.NewerVersion);
        True(fs.Read("a.sav", 1 << 20)!.AsSpan().SequenceEqual(newer), "the newer save was moved or replaced");
        True(!fs.Exists("a.sav.corrupt") && !fs.Exists("a.bak1"), "the newer save was set aside");
    }
});
Check("an unreadable backup does not block a good main save", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    for (int i = 1; i <= 2; i++) store.Save("a", State(i));
    fs.WriteDurable("a.bak1", Forge(Payload("{}"), f => BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(8), 2)));
    var r = NewStore(fs).Load("a");
    True(r.Status == LoadStatus.Loaded && r.State!.Coins == 2, "status " + r.Status);
});
Check("a complete newer temp file is promoted; a partial one is ignored", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    store.Save("a", State(1)); store.Save("a", State(2));
    byte[] tmp = SaveEnvelope.Pack(new SaveHeader(3, 3, 0, 0), codec.Encode(State(3)), false, limits);
    fs.Live["a.sav.tmp"] = new Blob { Data = tmp, Durable = true };
    True(NewStore(fs).Load("a").State!.Coins == 3, "complete tmp should win");
    fs.Live["a.sav.tmp"] = new Blob { Data = tmp.AsSpan(0, tmp.Length / 2).ToArray(), Durable = true };
    var r = NewStore(fs).Load("a");
    True(r.State!.Coins == 3 || r.State.Coins == 2, "partial tmp must not break loading");
    True(r.Status != LoadStatus.Unusable, "partial tmp made the slot unusable");
});
Check("slot names cannot escape the save directory", () =>
{
    var store = NewStore(new SimFs());
    foreach (var bad in new[] { "../x", "a/b", "a\\b", "", "CON.", "a b", new string('a', 49), "A" })
        try { store.Save(bad, State(1)); throw new Exception("accepted " + bad); } catch (ArgumentException) { }
});
Check("read-back verification catches a device that lies", () =>
{
    var fs = new LyingFiles(); var store = NewStore(fs);
    Throws(() => store.Save("a", State(1)), SaveError.ChecksumMismatch);
    True(!fs.Exists("a.sav"), "a bad write must not become the save");
});

// ---- crash simulation: power loss at every step of a save ----
(int steps, int bad) CrashMatrix(Func<SimFs, int, bool> save, int previous, bool nonDurable)
{
    int bad = 0, steps = 0;
    for (int crashAt = 0; crashAt < 40; crashAt++)
    {
        foreach (bool keepNames in new[] { false, true })
        {
            var fs = new SimFs { NonDurableWrites = nonDurable };
            var store = NewStore(fs);
            for (int i = 1; i <= previous; i++) store.Save("a", State(i));
            fs.Ops = 0; fs.CrashAt = crashAt;
            bool crashed = false;
            try { save(fs, previous + 1); } catch (Crash) { crashed = true; }
            var after = NewStore(fs.Recover(keepNames)).Load("a");
            bool ok = after.Status is LoadStatus.Loaded or LoadStatus.RecoveredFromBackup
                      && after.State!.Coins >= Math.Max(previous, 1) && after.State.Coins <= previous + 1;
            if (previous == 0) ok = after.Status == LoadStatus.NotFound || (after.Status == LoadStatus.Loaded && after.State!.Coins == 1);
            if (!ok) bad++;
            if (!crashed) { steps = crashAt; return (steps, bad); }
        }
    }
    return (-1, bad);
}
Check("power loss at every step keeps a complete save (existing slot)", () =>
{
    var (steps, bad) = CrashMatrix((fs, n) => { NewStore(fs).Save("a", State(n)); return true; }, 2, false);
    True(steps >= 4, "the matrix did not reach the end of a save, steps=" + steps);
    True(bad == 0, bad + " crash points lost the slot");
});
Check("power loss at every step of the first save leaves nothing or a complete save", () =>
{
    var (steps, bad) = CrashMatrix((fs, n) => { NewStore(fs).Save("a", State(n)); return true; }, 0, false);
    True(steps >= 3 && bad == 0, $"steps={steps} bad={bad}");
});
Check("the harness can fail: the classic delete, write, move sequence loses saves", () =>
{
    var (_, bad) = CrashMatrix((fs, n) =>
    {
        // WriteAllText to a temp file without flushing to disk, delete the old file, move into place, no directory sync.
        var data = SaveEnvelope.Pack(new SaveHeader(3, n, 0, 0), codec.Encode(State(n)), false, limits);
        fs.NonDurableWrites = true;
        fs.WriteDurable("a.sav.tmp", data);
        fs.Delete("a.sav");
        fs.Replace("a.sav.tmp", "a.sav", null);
        return true;
    }, 2, false);
    True(bad > 0, "the naive sequence passed, so the simulator cannot detect the bug it exists to detect");
});
Check("a store that skips the data flush is caught too", () =>
{
    var (_, bad) = CrashMatrix((fs, n) => { NewStore(fs).Save("a", State(n)); return true; }, 2, true);
    True(bad > 0, "writes that are not durable must show up as lost saves");
});

// ---- async writer ----
Check("async writer coalesces a burst to the newest snapshot", () =>
{
    var gate = new GateFiles(); var store = NewStore(gate);
    using var writer = new AsyncSaveWriter<GameState>(store);
    var first = writer.Request("a", State(1));
    True(gate.Entered.Wait(5000), "worker never started");
    var tasks = Enumerable.Range(2, 50).Select(i => writer.Request("a", State(i))).ToList();
    gate.Open.Set();
    True(first.Wait(5000) && Task.WaitAll(tasks.ToArray(), 5000), "requests did not complete");
    True(tasks.All(t => t.Result.Succeeded && t.Result.Result!.Revision == tasks[0].Result.Result!.Revision), "coalesced waiters share the final outcome");
    True(gate.Writes == 2, "expected 2 writes for 51 requests, got " + gate.Writes);
    True(NewStore(gate).Load("a").State!.Coins == 51, "the newest snapshot must win");
});
Check("async writer reports a failure and keeps working", () =>
{
    var gate = new GateFiles(); gate.Open.Set(); var store = NewStore(gate);
    using var writer = new AsyncSaveWriter<GameState>(store);
    gate.FailNext = true;
    var bad = writer.Request("a", State(1)).Result;
    True(!bad.Succeeded && bad.Error is IOException, "failure not reported");
    var good = writer.Request("a", State(2)).Result;
    True(good.Succeeded, "worker died after a failure");
    True(store.Load("a").State!.Coins == 2, "state after recovery");
});
Check("async writer: many threads, several slots, shutdown drains the queue", () =>
{
    var gate = new GateFiles(); gate.Open.Set(); var store = NewStore(gate);
    var writer = new AsyncSaveWriter<GameState>(store);
    Parallel.For(0, 200, i => writer.Request("s" + (i % 3), State(i + 1)));
    True(writer.Shutdown(TimeSpan.FromSeconds(10)), "shutdown timed out");
    for (int s = 0; s < 3; s++) True(NewStore(gate).Load("s" + s).Status == LoadStatus.Loaded, "slot s" + s);
    try { writer.Request("s0", State(1)); throw new Exception("request after shutdown accepted"); } catch (ObjectDisposedException) { }
});
Check("WhenIdle completes after queued work", () =>
{
    var gate = new GateFiles(); gate.Open.Set(); var store = NewStore(gate);
    using var writer = new AsyncSaveWriter<GameState>(store);
    writer.Request("a", State(1));
    True(writer.WhenIdle().Wait(5000), "never idle");
    True(gate.Writes >= 1, "no write happened");
});

// ---- cloud decision and two-device simulation ----
Check("cloud decision table", () =>
{
    True(CloudSync.Decide(null, null, null) == SyncAction.Nothing, "nothing");
    True(CloudSync.Decide("L", null, null) == SyncAction.Upload, "first upload");
    True(CloudSync.Decide(null, "R", null) == SyncAction.Download, "fresh install");
    True(CloudSync.Decide("X", "X", "Y") == SyncAction.InSync, "same");
    True(CloudSync.Decide("L", "R", "R") == SyncAction.Upload, "local ahead");
    True(CloudSync.Decide("L", "R", "L") == SyncAction.Download, "cloud ahead");
    True(CloudSync.Decide("L", "R", "B") == SyncAction.Conflict, "both changed");
    True(CloudSync.Decide("L", "R", null) == SyncAction.Conflict, "no common ancestor");
});
Check("two devices: offline play on both sides is a conflict, whatever the clocks say", () =>
{
    string? cloud = null; byte[]? cloudFile = null;
    string?[] agreed = { null, null };
    var fsA = new SimFs(); var fsB = new SimFs();
    var a = new SaveStore<GameState>(fsA, codec, limits, clockMs: () => 2_000_000);
    var b = new SaveStore<GameState>(fsB, codec, limits, clockMs: () => 1_000); // B's clock is far in the past
    var devices = new[] { a, b };
    SyncAction Sync(int d)
    {
        var header = devices[d].Peek("a", out var local);
        var action = CloudSync.Decide(local, cloud, agreed[d]);
        if (action == SyncAction.Upload) { cloudFile = devices[d].ReadMainFile("a"); cloud = local; agreed[d] = local; }
        else if (action == SyncAction.Download) { devices[d].InstallDownloaded("a", cloudFile!); agreed[d] = cloud; }
        else if (action == SyncAction.InSync) agreed[d] = local;
        _ = header;
        return action;
    }
    a.Save("a", State(10));
    True(Sync(0) == SyncAction.Upload, "A uploads");
    True(Sync(1) == SyncAction.Download && b.Load("a").State!.Coins == 10, "B downloads");
    True(Sync(1) == SyncAction.InSync, "B in sync");
    a.Save("a", State(20)); b.Save("a", State(30)); // both play offline
    True(Sync(0) == SyncAction.Upload, "A uploads first");
    True(Sync(1) == SyncAction.Conflict, "B must see a conflict and not overwrite either side");
    True(b.Load("a").State!.Coins == 30 && cloud != null, "nothing was lost on either side");
});
Check("a corrupt download is refused before it replaces the local save", () =>
{
    var fs = new SimFs(); var store = NewStore(fs);
    store.Save("a", State(1));
    byte[] good = fs.Read("a.sav", 1 << 20)!; good[70] ^= 1;
    Throws(() => store.InstallDownloaded("a", good), SaveError.ChecksumMismatch);
    True(store.Load("a").State!.Coins == 1, "local save changed");
});

// ---- real file system ----
Check("DiskFiles: write, replace, backup, read limit, missing file", () =>
{
    string dir = Path.Combine(Path.GetTempPath(), "savekit-" + Guid.NewGuid().ToString("N"));
    try
    {
        var disk = new DiskFiles(dir);
        True(disk.Read("none", 100) == null, "missing file should be null");
        disk.WriteDurable("x.tmp", new byte[] { 1, 2, 3 });
        disk.Replace("x.tmp", "x", null);
        disk.WriteDurable("x.tmp", new byte[] { 4, 5 });
        disk.Replace("x.tmp", "x", "x.bak");
        True(disk.Read("x", 10)!.SequenceEqual(new byte[] { 4, 5 }) && disk.Read("x.bak", 10)!.SequenceEqual(new byte[] { 1, 2, 3 }), "contents");
        Throws(() => disk.Read("x.bak", 2), SaveError.TooLarge);
        disk.SyncDirectory();
        var store = new SaveStore<GameState>(disk, codec, limits, compress: true);
        for (int i = 1; i <= 3; i++) store.Save("real", State(i));
        True(new SaveStore<GameState>(disk, codec, limits).Load("real").State!.Coins == 3, "disk round trip");
        True(Directory.GetFiles(dir, "*.tmp").Length == 0, "temp file left behind");
    }
    finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
});

// ---- legacy BinaryFormatter payloads, read without BinaryFormatter ----
byte[] LegacyBytes()
{
    using var ms = new MemoryStream();
    new BinaryFormatter().Serialize(ms, new LegacySave());
    return ms.ToArray();
}
Check("legacy save is read into plain data without running its code", () =>
{
    byte[] bytes = LegacyBytes();
    True(LegacyNrbf.LooksLikeBinaryFormatter(bytes) && !LegacyNrbf.LooksLikeBinaryFormatter(SaveEnvelope.Pack(new SaveHeader(1, 1, 0, 0), new byte[3], false, limits)), "detection");
    int before = LegacySave.Callbacks;
    var root = LegacyNrbf.ReadRoot(bytes);
    True(LegacySave.Callbacks == before, "decoding ran a deserialization callback");
    True((int)root["Gold"]! == 5 && (string)root["Name"]! == "Ada", "primitives");
    var pos = (List<object?>)root["Pos"]!; True(pos.Count == 2 && (double)pos[1]! == 2.5, "array");
    var levels = (Dictionary<string, object?>)root["Levels"]!; True((int)levels["_size"]! == 3, "list");
    var inner = (Dictionary<string, object?>)root["Inner"]!; True((string)inner["Tag"]! == "t" && (float)inner["Speed"]! == 1.5f, "nested");
    // The contrast: the real BinaryFormatter does run the callback on the same bytes.
    using (var ms = new MemoryStream(bytes)) new BinaryFormatter().Deserialize(ms);
    True(LegacySave.Callbacks == before + 1, "control: BinaryFormatter should have run the callback");
});
Check("truncated or corrupted legacy payloads fail with InvalidDataException only", () =>
{
    byte[] bytes = LegacyBytes();
    for (int len = 0; len < bytes.Length; len++)
    {
        try { LegacyNrbf.ReadRoot(bytes.AsSpan(0, len).ToArray()); throw new Exception("prefix " + len + " accepted"); }
        catch (InvalidDataException) { }
    }
    var rng = new Random(7);
    for (int round = 0; round < 300; round++)
    {
        byte[] mutated = (byte[])bytes.Clone();
        for (int k = 0; k < 3; k++) mutated[rng.Next(mutated.Length)] = (byte)rng.Next(256);
        try { LegacyNrbf.ReadRoot(mutated); } catch (InvalidDataException) { }
    }
});

Console.WriteLine($"{passed} passed, {failed} failed");
return failed;

