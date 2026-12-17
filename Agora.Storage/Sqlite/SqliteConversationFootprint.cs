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

        private static long Size(JsonElement field) => field.ValueKind switch
        {
            JsonValueKind.String => Encoding.UTF8.GetByteCount(field.GetString()!),
            JsonValueKind.Null or JsonValueKind.Undefined => 0,
            _ => Encoding.UTF8.GetByteCount(field.GetRawText())
        };

        public void Include(string payload, bool includeMedia)
        {
            Count++;
            Bytes += Encoding.UTF8.GetByteCount(payload);
            using var json = JsonDocument.Parse(payload);
            JsonElement row = json.RootElement;
            if (row.TryGetProperty("text", out var text)) Text += Size(text);
            if (row.TryGetProperty("thoughts", out var thoughts) && thoughts.ValueKind != JsonValueKind.Null)
                Text += Size(thoughts);
            else if (row.TryGetProperty("thinking", out var thinking)) Text += Size(thinking);
            if (row.TryGetProperty("toolCallJson", out var calls)) Tools += Size(calls);
            if (row.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
                foreach (var segment in segments.EnumerateArray())
                    if (segment.ValueKind == JsonValueKind.Object && segment.TryGetProperty("type", out var type)
                        && type.ValueKind == JsonValueKind.String && type.ValueEquals("tool")) Tools += Size(segment);
            if (row.TryGetProperty("embedding", out var embedding)) Embeddings += Size(embedding);
            if (includeMedia) ReadMessageMedia(row, Files);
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
        command.CommandText = "SELECT conversation_id,payload FROM messages";
        using (var messages = command.ExecuteReader())
        {
            while (messages.Read())
            {
                token.ThrowIfCancellationRequested();
                string id = messages.GetString(0);
                if (!sizes.TryGetValue(id, out var size)) sizes[id] = size = new MessageSize();
                size.Include(messages.GetString(1), media.Count > 0);
            }
        }
        command.CommandText = """
            SELECT c.id,c.title,c.model_id,c.last_updated,c.data_changed_at,c.unread,c.payload,
                length(cast(c.payload AS blob)) + coalesce((
                    SELECT sum(length(cast(payload AS blob))) FROM runs WHERE conversation_id=c.id),0)
            FROM conversations c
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
