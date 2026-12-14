// Target: .NET Standard 2.1, C# 9. Status: tested by tests/dotnet.
// Use: derive from JsonSaveCodec for your state type. Migrations work on the parsed document, never on live classes.
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SaveKit
{
    public interface ISaveCodec<TState>
    {
        int SchemaVersion { get; }
        byte[] Encode(TState state);
        /// <summary>Throws SaveDataException for anything it cannot turn into a valid state.</summary>
        TState Decode(byte[] payload, int schemaVersion);
    }

    /// <summary>One step per schema version. A gap is a programming error and fails at construction, not on a player's machine.</summary>
    public sealed class MigrationChain<TDocument>
    {
        readonly int oldest;
        readonly Func<TDocument, TDocument>[] steps;

        public int CurrentVersion => oldest + steps.Length;

        /// <param name="oldest">The oldest version still readable. steps[0] upgrades it to oldest + 1.</param>
        public MigrationChain(int oldest, params Func<TDocument, TDocument>[] steps)
        {
            if (oldest < 1) throw new ArgumentOutOfRangeException(nameof(oldest));
            if (Array.IndexOf(steps, null) >= 0) throw new ArgumentException("A migration step is null.", nameof(steps));
            this.oldest = oldest;
            this.steps = steps;
        }

        public TDocument Upgrade(TDocument document, int version)
        {
            if (version > CurrentVersion)
                throw new SaveDataException(SaveError.NewerVersion, $"Schema {version} is newer than this build's {CurrentVersion}.");
            if (version < oldest)
                throw new SaveDataException(SaveError.MigrationFailed, $"Schema {version} is older than the oldest supported, {oldest}.");
            for (int v = version; v < CurrentVersion; v++)
            {
                try
                {
                    document = steps[v - oldest](document);
                }
                catch (Exception e)
                {
                    throw new SaveDataException(SaveError.MigrationFailed, $"Migration {v} to {v + 1} failed: {e.Message}", e);
                }
            }
            return document;
        }
    }

    /// <summary>JSON payload through Newtonsoft.Json, which Unity ships as com.unity.nuget.newtonsoft-json.</summary>
    public abstract class JsonSaveCodec<TState> : ISaveCodec<TState> where TState : class
    {
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        readonly MigrationChain<JObject> migrations;
        readonly JsonSerializer serializer;
        readonly int maxDepth;

        public int SchemaVersion => migrations.CurrentVersion;

        protected JsonSaveCodec(MigrationChain<JObject> migrations, int maxDepth = 32)
        {
            this.migrations = migrations;
            this.maxDepth = maxDepth;
            serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                TypeNameHandling = TypeNameHandling.None,     // never let the file choose a .NET type
                MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
                DateParseHandling = DateParseHandling.None,   // a player name that looks like a date stays a string
                MissingMemberHandling = MissingMemberHandling.Ignore,
                ObjectCreationHandling = ObjectCreationHandling.Replace, // do not append to collections a constructor filled
                MaxDepth = maxDepth,
            });
        }

        /// <summary>Check every range, length, id and cross-reference. Throw SaveDataException(InvalidState) or clamp.</summary>
        protected abstract void Validate(TState state);

        public byte[] Encode(TState state)
        {
            using var text = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            serializer.Serialize(text, state);
            return Utf8.GetBytes(text.ToString());
        }

        public TState Decode(byte[] payload, int schemaVersion)
        {
            JObject document;
            try
            {
                using var reader = new JsonTextReader(new StringReader(Utf8.GetString(payload)))
                {
                    MaxDepth = maxDepth,
                    DateParseHandling = DateParseHandling.None,
                };
                document = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw new JsonReaderException("Content after the root object.");
            }
            catch (Exception e) when (e is JsonException || e is DecoderFallbackException)
            {
                throw new SaveDataException(SaveError.MalformedPayload, "Payload is not the expected JSON: " + e.Message, e);
            }

            document = migrations.Upgrade(document, schemaVersion);
            TState? state;
            try
            {
                state = document.ToObject<TState>(serializer);
            }
            catch (Exception e) when (e is JsonException || e is FormatException || e is OverflowException || e is ArgumentException)
            {
                throw new SaveDataException(SaveError.InvalidState, "Payload does not fit the state type: " + e.Message, e);
            }
            if (state == null) throw new SaveDataException(SaveError.InvalidState, "Payload is empty.");
            Validate(state);
            return state;
        }
    }
}
