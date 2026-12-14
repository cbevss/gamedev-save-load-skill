// Target: .NET Standard 2.1, C# 9. Status: tested by tests/dotnet (decision table and a two-device simulation).
// Use: store the last agreed content id per slot OUTSIDE the cloud-synced folder, call Decide with the local, remote
// and agreed ids, and act on the result. Wall-clock time never takes part in the decision.
#nullable enable
using System;

namespace SaveKit
{
    public enum SyncAction
    {
        /// <summary>Both sides hold the same file.</summary>
        InSync,
        /// <summary>Only this device changed since the last agreement, or the cloud has nothing.</summary>
        Upload,
        /// <summary>Only the cloud changed since the last agreement, or this device has nothing.</summary>
        Download,
        /// <summary>Both changed independently, or there is no common ancestor and the files differ. Ask or merge.</summary>
        Conflict,
        /// <summary>Neither side has a save.</summary>
        Nothing,
    }

    public static class CloudSync
    {
        /// <param name="localId">ContentId of the local main file, null when absent or invalid.</param>
        /// <param name="remoteId">ContentId of the cloud copy, null when absent.</param>
        /// <param name="agreedId">ContentId both sides held at the end of the last successful sync on this device, null if never synced.</param>
        public static SyncAction Decide(string? localId, string? remoteId, string? agreedId)
        {
            if (localId == null && remoteId == null) return SyncAction.Nothing;
            if (remoteId == null) return SyncAction.Upload;
            if (localId == null) return SyncAction.Download;
            if (localId == remoteId) return SyncAction.InSync;
            if (agreedId == null) return SyncAction.Conflict;   // two histories with no shared point: do not guess
            if (remoteId == agreedId) return SyncAction.Upload;  // the cloud has not moved, so this device is ahead
            if (localId == agreedId) return SyncAction.Download; // this device has not moved, so the cloud is ahead
            return SyncAction.Conflict;
        }

        /// <summary>Facts to show beside each copy when the player must choose. For display, never for choosing automatically.</summary>
        public sealed class Candidate
        {
            public string Label { get; }
            public long PlayTimeMs { get; }
            public long SavedAtUnixMs { get; }
            public int SchemaVersion { get; }

            public Candidate(string label, SaveHeader header)
            {
                Label = label;
                PlayTimeMs = header.PlayTimeMs;
                SavedAtUnixMs = header.SavedAtUnixMs;
                SchemaVersion = header.SchemaVersion;
            }
        }

        /// <summary>Whether the copy was written by a newer build than this one, so it cannot be offered as a choice.</summary>
        public static bool NeedsNewerBuild(SaveHeader header, int supportedSchema) => header.SchemaVersion > supportedSchema;
    }
}
