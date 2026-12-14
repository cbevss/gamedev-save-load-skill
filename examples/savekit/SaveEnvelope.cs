// Target: .NET Standard 2.1, C# 9 (Unity 6.3, Godot .NET, plain .NET 8+). Status: tested by tests/dotnet.
// Use: copy the savekit folder into the project. SaveStore is the entry point; this file is the container format.
#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace SaveKit
{
    public enum SaveError
    {
        // Damaged: the bytes are not what was written. An older copy may be used instead.
        Truncated, BadMagic, TooLarge, ChecksumMismatch, MalformedContainer,
        // Intact but unusable: falling back to an older copy would silently lose progress.
        NewerVersion, MalformedPayload, MigrationFailed, InvalidState,
    }

    public sealed class SaveDataException : Exception
    {
        public SaveError Error { get; }

        /// <summary>True when the file itself is damaged, so a backup is a legitimate substitute.</summary>
        public bool IsDamage => Error <= SaveError.MalformedContainer;

        public SaveDataException(SaveError error, string message, Exception? inner = null) : base(message, inner) => Error = error;
    }

    public sealed class SaveLimits
    {
        public int MaxFileBytes { get; }
        public int MaxPayloadBytes { get; }

        public SaveLimits(int maxFileBytes = 32 << 20, int maxPayloadBytes = 128 << 20)
        {
            if (maxFileBytes <= SaveEnvelope.HeaderBytes) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
            if (maxPayloadBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes));
            MaxFileBytes = maxFileBytes;
            MaxPayloadBytes = maxPayloadBytes;
        }
    }

    public sealed class SaveHeader
    {
        public int SchemaVersion { get; }
        /// <summary>Increases by one per save of a slot on this device. Orders local copies only, never two devices.</summary>
        public long Revision { get; }
        /// <summary>For display. Clocks are wrong often enough that nothing may be decided from this.</summary>
        public long SavedAtUnixMs { get; }
        public long PlayTimeMs { get; }

        public SaveHeader(int schemaVersion, long revision, long savedAtUnixMs, long playTimeMs)
        {
            if (schemaVersion < 1) throw new ArgumentOutOfRangeException(nameof(schemaVersion));
            if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));
            SchemaVersion = schemaVersion;
            Revision = revision;
            SavedAtUnixMs = savedAtUnixMs;
            PlayTimeMs = playTimeMs;
        }
    }

    /// <summary>
    /// Little-endian container, 80-byte header then payload:
    /// 0 magic[8], 8 container u16, 10 flags u16 (1 = gzip), 12 schema i32, 16 revision i64, 24 savedAt i64,
    /// 32 storedLength i32, 36 rawLength i32, 40 playTime i64, 48 sha256[32] over bytes 0..47 and the stored payload.
    /// The magic and the checksum keep their meaning in every future container version, so an old build can
    /// tell "newer" from "damaged". The checksum detects accidents. Anyone can recompute it: it is not a signature.
    /// </summary>
    public static class SaveEnvelope
    {
        public const int HeaderBytes = 80;
        const int HashOffset = 48, HashBytes = 32;
        const ushort ContainerVersion = 1, FlagGzip = 1;

        // The CR LF, EOF and LF bytes reveal a transfer that rewrote line endings, as in the PNG signature.
        static readonly byte[] Magic = { 0x89, (byte)'G', (byte)'S', (byte)'V', 0x0D, 0x0A, 0x1A, 0x0A };

        public static byte[] Pack(SaveHeader header, byte[] payload, bool compress, SaveLimits limits)
        {
            if (payload.Length > limits.MaxPayloadBytes)
                throw new SaveDataException(SaveError.TooLarge, $"Payload is {payload.Length} bytes, the limit is {limits.MaxPayloadBytes}.");
            byte[] stored = compress ? Compress(payload) : payload;
            long total = (long)HeaderBytes + stored.Length;
            if (total > limits.MaxFileBytes)
                throw new SaveDataException(SaveError.TooLarge, $"File would be {total} bytes, the limit is {limits.MaxFileBytes}.");

            var file = new byte[total];
            Span<byte> head = file;
            Magic.CopyTo(head);
            BinaryPrimitives.WriteUInt16LittleEndian(head.Slice(8), ContainerVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(head.Slice(10), compress ? FlagGzip : (ushort)0);
            BinaryPrimitives.WriteInt32LittleEndian(head.Slice(12), header.SchemaVersion);
            BinaryPrimitives.WriteInt64LittleEndian(head.Slice(16), header.Revision);
            BinaryPrimitives.WriteInt64LittleEndian(head.Slice(24), header.SavedAtUnixMs);
            BinaryPrimitives.WriteInt32LittleEndian(head.Slice(32), stored.Length);
            BinaryPrimitives.WriteInt32LittleEndian(head.Slice(36), payload.Length);
            BinaryPrimitives.WriteInt64LittleEndian(head.Slice(40), header.PlayTimeMs);
            stored.CopyTo(head.Slice(HeaderBytes));
            ComputeHash(file).CopyTo(head.Slice(HashOffset));
            return file;
        }

        public static SaveHeader Unpack(byte[] file, SaveLimits limits, out byte[] payload)
        {
            ReadOnlySpan<byte> head = file;
            if (file.Length > limits.MaxFileBytes)
                throw new SaveDataException(SaveError.TooLarge, $"File is {file.Length} bytes, the limit is {limits.MaxFileBytes}.");
            if (file.Length < HeaderBytes)
                throw new SaveDataException(SaveError.Truncated, $"File is {file.Length} bytes, shorter than the header.");
            if (!head.Slice(0, Magic.Length).SequenceEqual(Magic))
                throw new SaveDataException(SaveError.BadMagic, "Not a save file, or overwritten with other data.");
            if (!head.Slice(HashOffset, HashBytes).SequenceEqual(ComputeHash(file)))
                throw new SaveDataException(SaveError.ChecksumMismatch, "The contents do not match the stored checksum.");

            // From here on the bytes are exactly what some build wrote, or what someone crafted.
            int container = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(8));
            int flags = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(10));
            if (container > ContainerVersion)
                throw new SaveDataException(SaveError.NewerVersion, $"Container version {container} needs a newer build.");
            int schema = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(12));
            long revision = BinaryPrimitives.ReadInt64LittleEndian(head.Slice(16));
            int stored = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(32));
            int raw = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(36));
            bool gzip = flags == FlagGzip;
            if (container == 0 || (flags & ~FlagGzip) != 0 || schema < 1 || revision < 0 || raw < 0
                || stored != file.Length - HeaderBytes || (!gzip && raw != stored))
                throw new SaveDataException(SaveError.MalformedContainer, "The header fields contradict each other.");
            if (raw > limits.MaxPayloadBytes)
                throw new SaveDataException(SaveError.TooLarge, $"Payload claims {raw} bytes, the limit is {limits.MaxPayloadBytes}.");
            payload = gzip ? Decompress(file, raw) : head.Slice(HeaderBytes).ToArray();
            return new SaveHeader(schema, revision, BinaryPrimitives.ReadInt64LittleEndian(head.Slice(24)),
                BinaryPrimitives.ReadInt64LittleEndian(head.Slice(40)));
        }

        /// <summary>Identifies this exact file for cloud comparison. Only meaningful after Unpack accepted it.</summary>
        public static string ContentId(byte[] file)
        {
            if (file.Length < HeaderBytes) throw new SaveDataException(SaveError.Truncated, "No header.");
            return BitConverter.ToString(file, HashOffset, HashBytes).Replace("-", "").ToLowerInvariant();
        }

        static byte[] ComputeHash(byte[] file)
        {
            // SHA256.HashData does not exist in .NET Standard 2.1, so IncrementalHash it is.
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(file, 0, HashOffset);
            hash.AppendData(file, HeaderBytes, file.Length - HeaderBytes);
            return hash.GetHashAndReset();
        }

        static byte[] Compress(byte[] payload)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(payload, 0, payload.Length);
            return buffer.ToArray();
        }

        static byte[] Decompress(byte[] file, int rawLength)
        {
            // Deflate cannot expand beyond about 1032:1, so a larger claim is a lie. Reject it before allocating.
            if (rawLength > (file.Length - HeaderBytes) * 1032L)
                throw new SaveDataException(SaveError.MalformedContainer, "Impossible compression ratio.");
            var payload = new byte[rawLength];
            try
            {
                using var gzip = new GZipStream(new MemoryStream(file, HeaderBytes, file.Length - HeaderBytes), CompressionMode.Decompress);
                int total = 0, read;
                while (total < rawLength && (read = gzip.Read(payload, total, rawLength - total)) > 0) total += read;
                if (total != rawLength || gzip.ReadByte() != -1)
                    throw new SaveDataException(SaveError.MalformedContainer, "Decompressed size differs from the header.");
            }
            catch (InvalidDataException e)
            {
                throw new SaveDataException(SaveError.MalformedContainer, "Invalid compressed data.", e);
            }
            return payload;
        }
    }
}
