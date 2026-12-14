// Target: .NET Standard 2.1, C# 9. Status: tested by tests/dotnet on the host file system and in a power-loss simulator.
// Use: DiskFiles for desktop and mobile. Implement ISaveFiles over the platform's own storage API where there is one.
#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace SaveKit
{
    /// <summary>The few storage operations a crash-safe save needs. Names are plain file names in one directory.</summary>
    public interface ISaveFiles
    {
        /// <summary>Returns null only when the file does not exist. Any other failure throws.</summary>
        byte[]? Read(string name, int maxBytes);
        /// <summary>Creates or truncates the file, and returns after the data has reached stable storage.</summary>
        void WriteDurable(string name, byte[] data);
        /// <summary>Moves source over destination. Keeps the previous destination as backup when one is named.</summary>
        void Replace(string source, string destination, string? backup);
        void Delete(string name);
        bool Exists(string name);
        /// <summary>Makes completed renames and deletions durable where the platform needs a separate step for that.</summary>
        void SyncDirectory();
    }

    public sealed class DiskFiles : ISaveFiles
    {
        const int Attempts = 8;
        readonly string root;

        public DiskFiles(string directory)
        {
            root = Path.GetFullPath(directory);
            Directory.CreateDirectory(root);
        }

        string At(string name) => Path.Combine(root, name);

        public bool Exists(string name) => File.Exists(At(name));

        public byte[]? Read(string name, int maxBytes) => Retry(() =>
        {
            try
            {
                using var stream = new FileStream(At(name), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length > maxBytes)
                    throw new SaveDataException(SaveError.TooLarge, $"{name} is {stream.Length} bytes, the limit is {maxBytes}.");
                var data = new byte[stream.Length];
                int total = 0, read;
                while (total < data.Length && (read = stream.Read(data, total, data.Length - total)) > 0) total += read;
                if (total != data.Length) throw new EndOfStreamException(name + " shrank while it was being read.");
                return data;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        });

        public void WriteDurable(string name, byte[] data) => Retry<object?>(() =>
        {
            using var stream = new FileStream(At(name), FileMode.Create, FileAccess.Write, FileShare.None);
            stream.Write(data, 0, data.Length);
            // Flush() only empties the stream's own buffer. Flush(true) is FlushFileBuffers on Windows and, in .NET,
            // fsync on Unix, with the full-flush variant on macOS where the runtime supports it. Without it a rename can reach the disk before the data does.
            stream.Flush(flushToDisk: true);
            return null;
        });

        public void Replace(string source, string destination, string? backup) => Retry<object?>(() =>
        {
            // Checked on every attempt: ReplaceFile can fail half way on Windows and leave no file under the
            // destination name. The retry then completes the move.
            if (File.Exists(At(destination)))
                File.Replace(At(source), At(destination), backup == null ? null : At(backup), ignoreMetadataErrors: true);
            else
                File.Move(At(source), At(destination));
            return null;
        });

        public void Delete(string name) => Retry<object?>(() =>
        {
            File.Delete(At(name));
            return null;
        });

        public void SyncDirectory()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return; // no documented equivalent
            int fd = Posix.open(root, 0);
            if (fd < 0) throw new IOException($"Cannot open {root} to sync it, errno {Marshal.GetLastWin32Error()}.");
            try
            {
                // Some file systems refuse fsync on a directory. The rename has happened either way, so a refusal
                // costs durability of this one save, not consistency, and is not worth failing it.
                Posix.fsync(fd);
            }
            finally
            {
                Posix.close(fd);
            }
        }

        // Virus scanners, indexers and sync clients open new files for a moment, which makes Windows return sharing errors.
        static T Retry<T>(Func<T> action)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (Exception e) when (attempt < Attempts && IsTransient(e))
                {
                    Thread.Sleep(attempt * 5);
                }
            }
        }

        static bool IsTransient(Exception e) =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            && (e is UnauthorizedAccessException
                || (e is IOException && !(e is DirectoryNotFoundException) && !(e is PathTooLongException) && !(e is EndOfStreamException)));

        static class Posix
        {
            [DllImport("libc", SetLastError = true)] public static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
            [DllImport("libc", SetLastError = true)] public static extern int fsync(int fd);
            [DllImport("libc", SetLastError = true)] public static extern int close(int fd);
        }
    }
}
