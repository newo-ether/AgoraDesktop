using System.Text;
using System.Text.Json;

namespace Agora.Storage;

public sealed record ConversationFootprint(StoredConversation Chat, long Messages, long Text, long Tools, long Metadata,
    long Attachments = 0, long Embeddings = 0)
{
    public long Bytes => Text + Tools + Metadata + Attachments + Embeddings;
}

public sealed partial class SqliteConversationStore
{
    // Only files in the managed media directory are eligible. A message cannot trigger a
    // filesystem lookup of an imported path, network share or external file.
    private Dictionary<string, long> MediaSizes(CancellationToken token)
    {
        var root = new DirectoryInfo(MediaDirectory);
        var result = new Dictionary<string, long>(MediaComparer);
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return result;
        foreach (var file in root.EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
        }))
        {
            token.ThrowIfCancellationRequested();
            if (file.Exists) result[file.FullName] = file.Length;
        }
        return result;
    }

    private sealed class MessageSize
    {
        internal long Count, Bytes, Text, Tools, Embeddings;
        internal HashSet<string> Files { get; } = new(MediaComparer);

        private static long ReadSize(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Null) return 0;
            if (reader.TokenType == JsonTokenType.String)
                return reader.ValueIsEscaped ? Encoding.UTF8.GetByteCount(reader.GetString()!) : reader.ValueSpan.Length;
            long start = reader.TokenStartIndex;
            reader.Skip();
            return reader.BytesConsumed - start;
        }

        // Count tool objects directly from their UTF-8 extent instead of allocating
        // and encoding a second string for every segment in a large transcript.
        private long ReadToolBytes(ref Utf8JsonReader reader, bool includeMedia)
        {
            long bytes = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                long start = reader.TokenStartIndex;
                bool tool = false;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    bool type = reader.ValueTextEquals("type"u8);
                    bool images = includeMedia && reader.ValueTextEquals("toolImages"u8);
                    reader.Read();
                    if (images && reader.TokenType == JsonTokenType.StartArray) ReadToolImages(ref reader);
                    if (type) tool = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("tool"u8);
                    reader.Skip();
                }
                if (tool) bytes += reader.BytesConsumed - start;
            }
            return bytes;
        }

        private void ReadToolImages(ref Utf8JsonReader reader)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                string? source = null;
                bool preview = false;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    bool path = reader.ValueTextEquals("path"u8);
                    bool flag = reader.ValueTextEquals("previewOnly"u8);
                    reader.Read();
                    if (path && reader.TokenType == JsonTokenType.String) source = reader.GetString();
                    if (flag) preview = reader.TokenType == JsonTokenType.True;
                    reader.Skip();
                }
                AddToolImage(Files, source, preview);
            }
        }

        public void Include(byte[] payload, bool includeMedia)
        {
            Count++;
            Bytes += payload.Length;
            var reader = new Utf8JsonReader(payload);
            reader.Read();
            long? thoughts = null;
            long thinking = 0;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                switch (name)
                {
                    case "text": Text += ReadSize(ref reader); break;
                    case "thoughts" when reader.TokenType != JsonTokenType.Null: thoughts = ReadSize(ref reader); break;
                    case "thinking": thinking = ReadSize(ref reader); break;
                    case "segments" when reader.TokenType == JsonTokenType.StartArray:
                        Tools += ReadToolBytes(ref reader, includeMedia);
                        break;
                    case "images" when includeMedia && reader.TokenType == JsonTokenType.StartArray:
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType == JsonTokenType.String) AddPath(Files, reader.GetString());
                            reader.Skip();
                        }
                        break;
                    case "attachmentMeta" or "toolCallJson" or "draftAttachments" when includeMedia:
                        string? embedded = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        long start = reader.TokenStartIndex;
                        long size = ReadSize(ref reader);
                        if (name == "toolCallJson") Tools += size;
                        if (reader.TokenType == JsonTokenType.Null) break;
                        try
                        {
                            using var json = embedded != null ? JsonDocument.Parse(embedded)
                                : JsonDocument.Parse(payload.AsMemory((int)start, (int)size));
                            ReadMessageMedia(json.RootElement, Files, name);
                        }
                        catch (JsonException) { /* Legacy metadata may be plain text. */ }
                        break;
                    case "toolCallJson": Tools += ReadSize(ref reader); break;
                    case "embedding": Embeddings += ReadSize(ref reader); break;
                    default: reader.Skip(); break;
                }
            }
            Text += thoughts ?? thinking;
        }
    }

    public IReadOnlyList<ConversationFootprint> ReadFootprints() => ReadFootprints(out _, CancellationToken.None);

    // Stream each message exactly once from the same snapshot as its conversation.
    // No SQLite json_tree joins or per-file reads of paths from imported content.
    public IReadOnlyList<ConversationFootprint> ReadFootprints(out long mediaBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = connection.DataSource, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        var media = MediaSizes(token);
        mediaBytes = media.Values.Sum();
        var sizes = new Dictionary<string, MessageSize>(StringComparer.Ordinal);
        using var snapshot = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = "SELECT conversation_id,cast(payload AS blob) FROM messages WHERE conversation_id NOT IN sync_hidden";
        using (var messages = command.ExecuteReader())
        {
            while (messages.Read())
            {
                token.ThrowIfCancellationRequested();
                string id = messages.GetString(0);
                if (!sizes.TryGetValue(id, out var size)) sizes[id] = size = new MessageSize();
                size.Include(messages.GetFieldValue<byte[]>(1), media.Count > 0);
            }
        }
        command.CommandText = """
            SELECT c.id,c.title,c.model_id,c.last_updated,c.data_changed_at,c.unread,c.payload,
                length(cast(c.payload AS blob)) + coalesce((
                    SELECT sum(length(cast(payload AS blob))) FROM runs WHERE conversation_id=c.id),0)
            FROM conversations c WHERE c.id NOT IN sync_hidden
            """;
        using var reader = command.ExecuteReader();
        var entries = new List<ConversationFootprint>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var chat = new StoredConversation(reader.GetString(0), reader.GetString(1), Text(reader, 2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6)));
            var entry = sizes.GetValueOrDefault(chat.Id) ?? new MessageSize();
            entries.Add(new(chat, entry.Count, entry.Text, entry.Tools,
                Math.Max(0, reader.GetInt64(7) + entry.Bytes - entry.Text - entry.Tools - entry.Embeddings), Embeddings: entry.Embeddings));
        }
        var families = entries.ToLookup(x => AgentParent(x.Chat) ?? x.Chat.Id);
        return entries.Where(x => AgentParent(x.Chat) is null).Select(root =>
        {
            token.ThrowIfCancellationRequested();
            var family = families[root.Chat.Id];
            var bytes = family.SelectMany(x => sizes.TryGetValue(x.Chat.Id, out var size)
                ? (IEnumerable<string>)size.Files : []).Distinct(media.Comparer).Sum(path => media.GetValueOrDefault(path));
            return new ConversationFootprint(root.Chat, family.Sum(x => x.Messages), family.Sum(x => x.Text),
                family.Sum(x => x.Tools), family.Sum(x => x.Metadata), bytes, family.Sum(x => x.Embeddings));
        }).ToArray();
    }
}
