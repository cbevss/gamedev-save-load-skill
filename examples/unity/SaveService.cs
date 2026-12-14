// Target: Unity 6.3 LTS (6000.3), C# 9, IL2CPP and Mono. Status: untested (no Unity editor here); the SaveKit core it calls is tested.
// Use: copy examples/savekit into Assets/SaveKit with com.unity.nuget.newtonsoft-json installed, add this component
// to a bootstrap object, assign Capture from your game code, and call RequestSave from checkpoints.
using System;
using System.Collections.Generic;
using SaveKit;
using UnityEngine;
using Newtonsoft.Json.Linq;

// Plain data only: public fields, no UnityEngine.Object references, no polymorphic members.
[Serializable, UnityEngine.Scripting.Preserve]
public sealed class PlayerSave
{
    public int Coins;
    public string Name = "";
    public List<string> Items = new List<string>();
}

sealed class PlayerSaveCodec : JsonSaveCodec<PlayerSave>
{
    // One lambda per schema bump, oldest first. Add a test with a real old file for each.
    static readonly MigrationChain<JObject> Chain = new MigrationChain<JObject>(1,
        doc => { doc["Items"] ??= new JArray(); return doc; });

    public PlayerSaveCodec() : base(Chain) { }

    protected override void Validate(PlayerSave s)
    {
        if (s.Coins < 0 || s.Coins > 1_000_000_000) throw new SaveDataException(SaveError.InvalidState, "Coins out of range.");
        if (s.Name == null || s.Name.Length > 32) throw new SaveDataException(SaveError.InvalidState, "Name too long.");
        if (s.Items == null || s.Items.Count > 5000) throw new SaveDataException(SaveError.InvalidState, "Too many items.");
    }
}

public sealed class SaveService : MonoBehaviour
{
    /// <summary>Set by game code. Must return a deep copy that nothing mutates afterwards: the worker reads it later.</summary>
    public Func<PlayerSave>? Capture;

    SaveStore<PlayerSave>? store;
    AsyncSaveWriter<PlayerSave>? writer;

    void Awake()
    {
        // persistentDataPath is the documented place for data that must survive between runs.
        var files = new DiskFiles(System.IO.Path.Combine(Application.persistentDataPath, "saves"));
        store = new SaveStore<PlayerSave>(files, new PlayerSaveCodec(), compress: true);
        // Unity Web has no managed threads: write synchronously there and keep saves small.
        if (Application.platform != RuntimePlatform.WebGLPlayer) writer = new AsyncSaveWriter<PlayerSave>(store);
    }

    public LoadResult<PlayerSave> Load(string slot) => store!.Load(slot);

    public void RequestSave(string slot, PlayerSave snapshot, long playTimeMs)
    {
        if (writer != null)
        {
            writer.Request(slot, snapshot, playTimeMs).ContinueWith(t =>
            {
                // Continuations run on a pool thread: queue the log for the main thread if you touch Unity objects.
                if (t.Result.Error != null) Debug.LogError("Save failed: " + t.Result.Error);
            });
        }
        else
        {
            store!.Save(slot, snapshot, playTimeMs); // synchronous path for Web
        }
    }

    // Mobile platforms can kill the process after OnApplicationPause(true) without delivering OnApplicationQuit,
    // so the pause callback is the last dependable moment. Capture fresh state and wait briefly for the writer.
    void OnApplicationPause(bool paused)
    {
        if (paused) FlushNow();
    }

    void OnApplicationQuit() => FlushNow();

    void FlushNow()
    {
        if (Capture == null || store == null) return;
        PlayerSave snapshot = Capture();
        if (writer != null)
        {
            writer.Request("auto", snapshot);
            writer.WhenIdle().Wait(TimeSpan.FromSeconds(2)); // bounded: never hang the suspend
        }
        else
        {
            store.Save("auto", snapshot);
        }
    }

    void OnDestroy() => writer?.Dispose();
}
