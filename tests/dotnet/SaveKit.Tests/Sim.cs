// Test doubles: an in-memory file system that models what survives a power cut, and a gate for the async writer.
using System.Threading;
using SaveKit;

namespace SaveKit.Tests;

public sealed class Crash : Exception { }

public sealed class Blob
{
    public byte[] Data = Array.Empty<byte>();
    public bool Durable;
}

/// <summary>
/// Models the two things a power cut can take: file contents that were not forced to disk (they come back as zeros of
/// the right length, as on ext4 and NTFS), and directory changes that were not synced (they may or may not survive).
/// </summary>
public class SimFs : ISaveFiles
{
    public Dictionary<string, Blob> Live = new();
    public Dictionary<string, Blob> Synced = new();
    public int Ops;
    public int CrashAt = -1;
    public bool NonDurableWrites;

    void Tick()
    {
        if (Ops++ == CrashAt) throw new Crash();
    }

    public bool Exists(string name) => Live.ContainsKey(name);

    public virtual byte[]? Read(string name, int maxBytes)
    {
        if (!Live.TryGetValue(name, out var blob)) return null;
        if (blob.Data.Length > maxBytes) throw new SaveDataException(SaveError.TooLarge, name);
        return (byte[])blob.Data.Clone();
    }

    public virtual void WriteDurable(string name, byte[] data)
    {
        if (Ops == CrashAt)
        {
            Live[name] = new Blob { Data = data.AsSpan(0, data.Length / 2).ToArray(), Durable = false };
            Ops++;
            throw new Crash();
        }
        Ops++;
        Live[name] = new Blob { Data = (byte[])data.Clone(), Durable = !NonDurableWrites };
    }

    public void Replace(string source, string destination, string? backup)
    {
        Tick();
        if (!Live.TryGetValue(source, out var blob)) throw new FileNotFoundException(source);
        if (backup != null && Live.TryGetValue(destination, out var old)) Live[backup] = old;
        Live[destination] = blob;
        Live.Remove(source);
    }

    public void Delete(string name)
    {
        Tick();
        Live.Remove(name);
    }

    public void SyncDirectory()
    {
        Tick();
        Synced = new Dictionary<string, Blob>(Live);
    }

    /// <summary>The disk after power returns. keepUnsyncedNames says whether directory changes that were never synced happened to survive.</summary>
    public SimFs Recover(bool keepUnsyncedNames)
    {
        var next = new SimFs();
        foreach (var (name, blob) in keepUnsyncedNames ? Live : Synced)
            next.Live[name] = new Blob { Data = blob.Durable ? blob.Data : new byte[blob.Data.Length], Durable = true };
        next.Synced = new Dictionary<string, Blob>(next.Live);
        return next;
    }
}

/// <summary>Blocks WriteDurable until released, to hold the async writer's worker mid-write.</summary>
public sealed class GateFiles : SimFs
{
    public readonly ManualResetEventSlim Open = new(false);
    public readonly ManualResetEventSlim Entered = new(false);
    public int Writes;
    public bool FailNext;
    readonly object sync = new();

    public override void WriteDurable(string name, byte[] data)
    {
        Entered.Set();
        Open.Wait();
        lock (sync)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("injected disk failure");
            }
            Writes++;
            base.WriteDurable(name, data);
        }
    }
}

public sealed class LyingFiles : SimFs
{
    public override void WriteDurable(string name, byte[] data)
    {
        var copy = (byte[])data.Clone();
        copy[copy.Length - 1] ^= 0xFF;
        base.WriteDurable(name, copy);
    }
}
