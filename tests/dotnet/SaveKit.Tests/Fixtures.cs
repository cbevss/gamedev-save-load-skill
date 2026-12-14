using System.Runtime.Serialization;
using Newtonsoft.Json.Linq;
using SaveKit;

namespace SaveKit.Tests;

public sealed class GameState
{
    public int Coins;
    public string Name = "";
    public List<string> Items = new();
    public object? Extra;
}

/// <summary>Stands in for a dangerous type: if a save file can make this get built, the codec is unsafe.</summary>
public sealed class Sentinel
{
    public static int Created;
    public Sentinel() => Created++;
    public int X;
}

public sealed class GameCodec : JsonSaveCodec<GameState>
{
    // v1 {"gold","name"} -> v2 renames gold to Coins -> v3 adds Items.
    static readonly MigrationChain<JObject> Chain = new(1,
        d => { d["Coins"] = d["gold"]; d.Remove("gold"); d["Name"] = d["name"]; d.Remove("name"); return d; },
        d => { d["Items"] = new JArray(); return d; });

    public GameCodec() : base(Chain, maxDepth: 16) { }

    protected override void Validate(GameState s)
    {
        if (s.Coins < 0 || s.Coins > 1_000_000_000) throw new SaveDataException(SaveError.InvalidState, "Coins out of range.");
        if (s.Name == null || s.Name.Length > 32) throw new SaveDataException(SaveError.InvalidState, "Name length.");
        if (s.Items == null || s.Items.Count > 1000) throw new SaveDataException(SaveError.InvalidState, "Too many items.");
    }
}

[Serializable] public class LegacyInner { public string Tag = "t"; public float Speed = 1.5f; }
[Serializable] public class LegacySave
{
    public int Gold = 5; public string Name = "Ada"; public List<int> Levels = new() { 1, 2, 3 };
    public double[] Pos = { 1.0, 2.5 }; public LegacyInner Inner = new(); public Dictionary<string, int> Flags = new() { ["door"] = 1 };
    public static int Callbacks;
    [OnDeserialized] void Seen(StreamingContext _) => Callbacks++;
}
