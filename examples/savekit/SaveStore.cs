// Target: .NET Standard 2.1, C# 9. Status: tested by tests/dotnet, including a crash-at-every-step simulation.
// Use: SaveStore<TState> is the synchronous core: write, verify, rotate backups, recover on load. Call it from a
// worker (see AsyncSaveWriter) or directly for small saves. It never deletes the only valid copy.
#nullable enable
using System;
using System.Collections.Generic;

namespace SaveKit
{
    public sealed class SaveResult
    {
        public long Revision { get; }
        /// <summary>Hash identifying this exact file, for cloud comparison.</summary>
        public string ContentId { get; }
        public int FileBytes { get; }

        public SaveResult(long revision, string contentId, int fileBytes)
        {
            Revision = revision;
            ContentId = contentId;
            FileBytes = fileBytes;
        }
    }

    public enum LoadStatus
    {
        /// <summary>No save exists in this slot.</summary>
        NotFound,
        /// <summary>The newest copy was valid.</summary>
        Loaded,
        /// <summary>The newest copy was damaged and an older one was used. Tell the player some progress may be lost.</summary>
        RecoveredFromBackup,
        /// <summary>Copies exist but none can be used. Nothing was deleted or overwritten.</summary>
        Unusable,
    }

    public sealed class LoadResult<TState> where TState : class
    {
        public LoadStatus Status { get; }
        public TState? State { get; }
        public SaveHeader? Header { get; }
        public string? ContentId { get; }
        /// <summary>Why the preferred copy was not used, when it was not. Null when everything was fine.</summary>
        public SaveDataException? Problem { get; }

        public LoadResult(LoadStatus status, TState? state, SaveHeader? header, string? contentId, SaveDataException? problem)
        {
            Status = status;
            State = state;
            Header = header;
            ContentId = contentId;
            Problem = problem;
        }
    }

    /// <summary>
    /// Files per slot: name.sav, name.sav.tmp (in flight), name.bak1 and name.bak2 (previous good saves),
    /// name.sav.corrupt (the last damaged file set aside for diagnosis).
    /// </summary>
    public sealed class SaveStore<TState> where TState : class
    {
        public const int BackupCount = 2;
        readonly ISaveFiles files;
        readonly ISaveCodec<TState> codec;
        readonly SaveLimits limits;
        readonly bool compress;
        readonly Func<long> clockMs;
        readonly Dictionary<string, long> lastRevision = new Dictionary<string, long>();

        public SaveStore(ISaveFiles files, ISaveCodec<TState> codec, SaveLimits? limits = null, bool compress = false, Func<long>? clockMs = null)
        {
            this.files = files;
            this.codec = codec;
            this.limits = limits ?? new SaveLimits();
            this.compress = compress;
            this.clockMs = clockMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        static string Main(string slot) => Check(slot) + ".sav";
        static string Tmp(string slot) => Main(slot) + ".tmp";
        static string Backup(string slot, int n) => Check(slot) + ".bak" + n;
        static string Corrupt(string slot) => Main(slot) + ".corrupt";

        /// <summary>Slot names become file names, so only a conservative set is accepted. Never pass player text.</summary>
        static string Check(string slot)
        {
            if (slot.Length == 0 || slot.Length > 48) throw new ArgumentException("Slot name must be 1 to 48 characters.", nameof(slot));
            foreach (char c in slot)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-'))
                    throw new ArgumentException("Slot names use lower-case letters, digits, '_' and '-' only.", nameof(slot));
            return slot;
        }

        /// <summary>
        /// Writes a new save. Every step leaves at least one complete save on disk:
        /// 1 write the new file under a temporary name and force it to disk, 2 read it back and verify it,
        /// 3 move the previous good file into the backups, 4 swap the new file in, 5 sync the directory.
        /// </summary>
        /// <exception cref="SaveDataException">NewerVersion when the slot holds a save from a newer build. Nothing is written.</exception>
        public SaveResult Save(string slot, TState state, long playTimeMs = 0)
        {
            string main = Main(slot), tmp = Tmp(slot);
            bool mainIsValid = IsValid(main);
            long revision = NextRevision(slot);
            byte[] file = SaveEnvelope.Pack(
                new SaveHeader(codec.SchemaVersion, revision, clockMs(), playTimeMs), codec.Encode(state), compress, limits);

            files.WriteDurable(tmp, file);
            // A full disk or a failing device can accept a write and then return something else. Verify before trusting it.
            byte[]? written = files.Read(tmp, limits.MaxFileBytes);
            if (written == null || !Same(written, file))
            {
                files.Delete(tmp);
                throw new SaveDataException(SaveError.ChecksumMismatch, "The file read back differs from what was written.");
            }

            if (files.Exists(main))
            {
                if (mainIsValid)
                    Rotate(slot, main, tmp);
                else
                    files.Replace(main, Corrupt(slot), null); // never let a damaged file push a good backup out
            }
            if (!files.Exists(main))
                files.Replace(tmp, main, null);
            files.SyncDirectory();
            lastRevision[slot] = revision;
            return new SaveResult(revision, SaveEnvelope.ContentId(file), file.Length);
        }

        void Rotate(string slot, string main, string tmp)
        {
            // Oldest first. Between any two steps the main file is still intact, and so is at least one backup.
            for (int n = BackupCount; n > 1; n--)
                if (files.Exists(Backup(slot, n - 1)))
                    files.Replace(Backup(slot, n - 1), Backup(slot, n), null);
            // ReplaceFile keeps the old main under the backup name while the new file takes the main name.
            files.Replace(tmp, main, Backup(slot, 1));
        }

        /// <summary>Loads the newest usable copy. Damage falls back to older copies. A save that is intact but unreadable does not.</summary>
        public LoadResult<TState> Load(string slot)
        {
            var candidates = new List<string> { Main(slot) };
            string tmp = Tmp(slot);
            // A complete temporary file newer than the main one is a save that was written and not yet swapped in.
            if (files.Exists(tmp)) candidates.Add(tmp);

            SaveDataException? firstProblem = null;
            string? bestName = null;
            byte[]? bestFile = null;
            SaveHeader? bestHeader = null;
            bool anyExists = false;
            var damaged = new List<string>();

            foreach (string name in AllNames(slot, candidates))
            {
                // Backups matter only when neither the main file nor a finished temporary file is usable.
                if (bestHeader != null && name != Main(slot) && name != tmp) break;
                byte[]? file;
                try
                {
                    file = files.Read(name, limits.MaxFileBytes);
                    if (file == null) continue;
                    if (name != tmp) anyExists = true;
                    SaveHeader header = SaveEnvelope.Unpack(file, limits, out _);
                    bool isTemp = name == tmp;
                    bool isMainOrTemp = name == Main(slot) || isTemp;
                    if (bestHeader == null || (isMainOrTemp && header.Revision > bestHeader.Revision))
                    {
                        if (bestHeader != null && !isMainOrTemp) continue;
                        bestName = name; bestFile = file; bestHeader = header;
                    }
                    if (!isMainOrTemp && bestHeader != null) break; // a backup is only reached when main and tmp are both bad
                }
                catch (SaveDataException e)
                {
                    // A partial temporary file is the normal trace of an interrupted save, not a sign that a save existed.
                    if (name == tmp) continue;
                    damaged.Add(name);
                    firstProblem ??= e;
                    if (!e.IsDamage) return new LoadResult<TState>(LoadStatus.Unusable, null, null, null, e);
                }
                catch (System.IO.IOException e)
                {
                    if (name == tmp) continue;
                    anyExists = true;
                    firstProblem ??= new SaveDataException(SaveError.Truncated, $"Cannot read {name}: {e.Message}", e);
                }
            }

            if (bestFile == null || bestHeader == null || bestName == null)
            {
                if (!anyExists && firstProblem == null) return new LoadResult<TState>(LoadStatus.NotFound, null, null, null, null);
                return new LoadResult<TState>(LoadStatus.Unusable, null, null, null, firstProblem);
            }

            SaveEnvelope.Unpack(bestFile, limits, out byte[] payload);
            TState state;
            try
            {
                state = codec.Decode(payload, bestHeader.SchemaVersion);
            }
            catch (SaveDataException e)
            {
                return new LoadResult<TState>(LoadStatus.Unusable, null, bestHeader, SaveEnvelope.ContentId(bestFile), e);
            }

            lastRevision[slot] = bestHeader.Revision;
            bool recovered = bestName != Main(slot) && bestName != tmp || damaged.Contains(Main(slot));
            if (recovered) SetAsideAndRestore(slot, bestName, damaged);
            else if (bestName == tmp) files.Replace(tmp, Main(slot), null);
            return new LoadResult<TState>(recovered ? LoadStatus.RecoveredFromBackup : LoadStatus.Loaded, state, bestHeader,
                SaveEnvelope.ContentId(bestFile), recovered ? firstProblem : null);
        }

        IEnumerable<string> AllNames(string slot, List<string> first)
        {
            foreach (string name in first) yield return name;
            for (int n = 1; n <= BackupCount; n++) yield return Backup(slot, n);
        }

        void SetAsideAndRestore(string slot, string usedName, List<string> damaged)
        {
            // Keep the damaged main file for diagnosis, then make the recovered copy the main file again, so the
            // next save rotates good data and not the damaged file.
            string main = Main(slot);
            if (damaged.Contains(main) && files.Exists(main)) files.Replace(main, Corrupt(slot), null);
            if (usedName != main && !files.Exists(main))
            {
                byte[]? copy = files.Read(usedName, limits.MaxFileBytes);
                if (copy != null)
                {
                    files.WriteDurable(Tmp(slot), copy);
                    files.Replace(Tmp(slot), main, null);
                }
            }
            files.SyncDirectory();
        }

        /// <summary>Header of the newest valid main file, without decoding the payload. Cheap enough for a slot menu.</summary>
        public SaveHeader? Peek(string slot, out string? contentId)
        {
            contentId = null;
            byte[]? file;
            try
            {
                file = files.Read(Main(slot), limits.MaxFileBytes);
                if (file == null) return null;
                SaveHeader header = SaveEnvelope.Unpack(file, limits, out _);
                contentId = SaveEnvelope.ContentId(file);
                return header;
            }
            catch (SaveDataException)
            {
                return null;
            }
        }

        /// <summary>Raw bytes of the main file, for a cloud upload. Null when absent.</summary>
        public byte[]? ReadMainFile(string slot) => files.Read(Main(slot), limits.MaxFileBytes);

        /// <summary>Installs bytes downloaded from the cloud as the main file, after proving they are a valid save.</summary>
        public SaveHeader InstallDownloaded(string slot, byte[] file)
        {
            SaveHeader header = SaveEnvelope.Unpack(file, limits, out byte[] payload);
            codec.Decode(payload, header.SchemaVersion); // proves this build can read it before it replaces anything
            string main = Main(slot), tmp = Tmp(slot);
            bool mainIsValid = IsValid(main);
            files.WriteDurable(tmp, file);
            if (mainIsValid) Rotate(slot, main, tmp);
            else files.Replace(tmp, main, null);
            files.SyncDirectory();
            lastRevision[slot] = header.Revision;
            return header;
        }

        long NextRevision(string slot)
        {
            if (lastRevision.TryGetValue(slot, out long known)) return known + 1;
            long best = 0;
            foreach (string name in AllNames(slot, new List<string> { Main(slot) }))
            {
                try
                {
                    byte[]? file = files.Read(name, limits.MaxFileBytes);
                    if (file != null) best = Math.Max(best, SaveEnvelope.Unpack(file, limits, out _).Revision);
                }
                catch (SaveDataException) { }
            }
            return best + 1;
        }

        /// <summary>False when the file is absent or damaged. Throws when it is intact but from a newer build, which must not be replaced.</summary>
        bool IsValid(string name)
        {
            try
            {
                byte[]? file = files.Read(name, limits.MaxFileBytes);
                if (file == null) return false;
                SaveHeader header = SaveEnvelope.Unpack(file, limits, out _);
                if (header.SchemaVersion > codec.SchemaVersion)
                    throw new SaveDataException(SaveError.NewerVersion, $"{name} uses schema {header.SchemaVersion}, this build writes {codec.SchemaVersion}.");
                return true;
            }
            catch (SaveDataException e) when (e.IsDamage)
            {
                return false;
            }
        }

        static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);
    }
}
