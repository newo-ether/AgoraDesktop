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
    private Dictionary<string, long> MediaSizes()
    {
        var root = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(connection.DataSource)!, "media"));
        var result = new Dictionary<string, long>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return result;
        foreach (var file in root.EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
        }))
            if (file.Exists) result[file.FullName] = file.Length;
        return result;
    }

    // Read aggregates and references on the same independent snapshot.
    public IReadOnlyList<ConversationFootprint> ReadFootprints()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = connection.DataSource, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        var media = MediaSizes();
        var attachments = new Dictionary<string, HashSet<string>>();
        using var snapshot = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = snapshot;
        if (media.Count > 0)
        {
            command.CommandText = """
                SELECT m.conversation_id, ref.value
                FROM messages m, json_tree(m.payload, '$.images') ref WHERE ref.type='text'
                UNION ALL
                SELECT m.conversation_id, ref.value
                FROM messages m, json_tree(m.payload, '$.segments') ref
                WHERE ref.type='text' AND ref.key='path' AND ref.path LIKE '%.toolImages[%'
                UNION ALL
                SELECT m.conversation_id, ref.value
                FROM messages m, json_tree(CASE WHEN json_valid(json_extract(m.payload,'$.attachmentMeta'))
                    THEN json_extract(m.payload,'$.attachmentMeta') END, '$.items') ref
                WHERE ref.type='text' AND ref.key='originalUri'
                """;
            using var refs = command.ExecuteReader();
            while (refs.Read())
            {
                var path = refs.GetString(1).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                if (!media.ContainsKey(path)) continue;
                var id = refs.GetString(0);
                if (!attachments.TryGetValue(id, out var files)) attachments[id] = files = new(media.Comparer);
                files.Add(path);
            }
        }
        command.CommandText = """
            WITH items AS (
                SELECT conversation_id, count(*) AS messages, sum(length(cast(payload AS blob))) AS bytes,
                    sum(coalesce(length(cast(json_extract(payload,'$.text') AS blob)),0)
                        +coalesce(length(cast(coalesce(json_extract(payload,'$.thoughts'),json_extract(payload,'$.thinking')) AS blob)),0)) AS texts,
                    sum(coalesce(length(cast(json_extract(payload,'$.toolCallJson') AS blob)),0)
                        +coalesce((select sum(length(cast(seg.value AS blob))) from json_each(payload,'$.segments') seg
                            where case when seg.type='object' then json_extract(seg.value,'$.type')='tool' end),0)) AS tools,
                    sum(coalesce(length(cast(json_extract(payload,'$.embedding') AS blob)),0)) AS embeddings
                FROM messages GROUP BY conversation_id
            ), runsizes AS (
                SELECT conversation_id, sum(length(cast(payload AS blob))) AS bytes FROM runs GROUP BY conversation_id
            )
            SELECT c.id,c.title,c.model_id,c.last_updated,c.data_changed_at,c.unread,c.payload,
                coalesce(m.messages,0),coalesce(m.texts,0),coalesce(m.tools,0),
                length(cast(c.payload AS blob))+coalesce(m.bytes,0)+coalesce(r.bytes,0),coalesce(m.embeddings,0)
            FROM conversations c LEFT JOIN items m ON c.id=m.conversation_id LEFT JOIN runsizes r ON c.id=r.conversation_id
            """;
        using var reader = command.ExecuteReader();
        var entries = new List<ConversationFootprint>();
        while (reader.Read())
        {
            var chat = new StoredConversation(reader.GetString(0), reader.GetString(1), Text(reader, 2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6)));
            var text = reader.GetInt64(8);
            var tools = reader.GetInt64(9);
            var embeddings = reader.GetInt64(11);
            entries.Add(new(chat, reader.GetInt64(7), text, tools,
                Math.Max(0, reader.GetInt64(10) - text - tools - embeddings), Embeddings: embeddings));
        }
        var families = entries.ToLookup(x => AgentParent(x.Chat) ?? x.Chat.Id);
        return entries.Where(x => AgentParent(x.Chat) is null).Select(root =>
        {
            var family = families[root.Chat.Id];
            var bytes = family.SelectMany(x => attachments.TryGetValue(x.Chat.Id, out var files)
                ? (IEnumerable<string>)files : []).Distinct(media.Comparer).Sum(path => media[path]);
            return new ConversationFootprint(root.Chat, family.Sum(x => x.Messages), family.Sum(x => x.Text),
                family.Sum(x => x.Tools), family.Sum(x => x.Metadata), bytes, family.Sum(x => x.Embeddings));
        }).ToArray();
    }
}
