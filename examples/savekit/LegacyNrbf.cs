// Target: .NET Standard 2.0+ with the System.Formats.Nrbf package (9.0.x), C# 9. Status: tested by tests/dotnet against
// payloads produced by the real BinaryFormatter. Use: one-time migration of saves written with BinaryFormatter.
// The decoder never loads or instantiates types from the file; this class only copies plain data out of it.
#nullable enable
using System;
using System.Collections.Generic;
using System.Formats.Nrbf;
using System.IO;

namespace SaveKit
{
    public static class LegacyNrbf
    {
        /// <summary>True when the bytes start like a BinaryFormatter (NRBF) payload. Say nothing about their safety.</summary>
        public static bool LooksLikeBinaryFormatter(byte[] file)
        {
            using var stream = new MemoryStream(file, writable: false);
            return NrbfDecoder.StartsWithPayloadHeader(stream);
        }

        /// <summary>
        /// Reads the root object into dictionaries (class members), lists (arrays) and primitives. Types named in the file
        /// are only strings here. Depth and node count are capped because the object graph may contain cycles.
        /// </summary>
        public static Dictionary<string, object?> ReadRoot(byte[] file, int maxDepth = 32, int maxNodes = 200_000)
        {
            if (file.Length > 64 << 20) throw new InvalidDataException("Legacy save is larger than 64 MB.");
            try
            {
                using var stream = new MemoryStream(file, writable: false);
                SerializationRecord root = NrbfDecoder.Decode(stream);
                int nodes = 0;
                if (!(Convert(root, 0, maxDepth, maxNodes, ref nodes) is Dictionary<string, object?> map))
                    throw new InvalidDataException("The root of the legacy save is not a class instance.");
                return map;
            }
            catch (Exception e) when (e is System.Runtime.Serialization.SerializationException || e is InvalidOperationException
                || e is NotSupportedException || e is ArgumentException || e is EndOfStreamException)
            {
                throw new InvalidDataException("Legacy save cannot be decoded: " + e.Message, e);
            }
        }

        static object? Convert(object? value, int depth, int maxDepth, int maxNodes, ref int nodes)
        {
            if (++nodes > maxNodes) throw new InvalidDataException("Legacy save has too many objects.");
            if (depth > maxDepth) throw new InvalidDataException("Legacy save is nested too deeply.");
            switch (value)
            {
                case null:
                    return null;
                case ClassRecord cls:
                {
                    var map = new Dictionary<string, object?> { ["$class"] = cls.TypeName.FullName };
                    foreach (string member in cls.MemberNames)
                        map[member] = Convert(cls.GetRawValue(member), depth + 1, maxDepth, maxNodes, ref nodes);
                    return map;
                }
                case ArrayRecord array:
                {
                    IEnumerable<object?> items = Items(array, maxNodes);
                    var list = new List<object?>();
                    foreach (object? item in items) list.Add(Convert(item, depth + 1, maxDepth, maxNodes, ref nodes));
                    return list;
                }
                case SerializationRecord record when record.RecordType == SerializationRecordType.BinaryObjectString:
                    return ((PrimitiveTypeRecord<string>)record).Value;
                case PrimitiveTypeRecord primitive:
                    return primitive.Value;
                case SerializationRecord other:
                    throw new InvalidDataException("Unsupported record " + other.RecordType);
                default:
                    return value; // a primitive stored inline in a class record
            }
        }

        static IEnumerable<object?> Items(ArrayRecord array, int maxItems)
        {
            if (array.Lengths.Length != 1) throw new InvalidDataException("Multi-dimensional arrays are not supported.");
            if (array.Lengths[0] > maxItems) throw new InvalidDataException("Legacy array is too long.");
            switch (array)
            {
                case SZArrayRecord<SerializationRecord> records: return records.GetArray();
                case SZArrayRecord<string> strings: return Box(strings.GetArray());
                case SZArrayRecord<int> ints: return Box(ints.GetArray());
                case SZArrayRecord<long> longs: return Box(longs.GetArray());
                case SZArrayRecord<float> floats: return Box(floats.GetArray());
                case SZArrayRecord<double> doubles: return Box(doubles.GetArray());
                case SZArrayRecord<bool> bools: return Box(bools.GetArray());
                case SZArrayRecord<byte> bytes: return Box(bytes.GetArray());
                case SZArrayRecord<short> shorts: return Box(shorts.GetArray());
                default: throw new InvalidDataException("Unsupported array element type in a legacy save.");
            }
        }

        static IEnumerable<object?> Box<T>(T[] values)
        {
            foreach (T value in values) yield return value;
        }
    }
}
