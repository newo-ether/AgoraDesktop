namespace Agora.Storage;

public sealed record ConversationFootprint(StoredConversation Chat, long Messages, long Text, long Tools, long Metadata)
{
    public long Bytes => Text + Tools + Metadata;
}

public sealed partial class SqliteConversationStore
{
    // One aggregate scan on an independent snapshot avoids blocking the generation writer.
    public IReadOnlyList<ConversationFootprint> ReadFootprints()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = connection.DataSource, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            WITH items AS (
                SELECT conversation_id, count(*) AS messages, sum(length(cast(payload AS blob))) AS bytes,
                    sum(coalesce(length(cast(json_extract(payload,'$.text') AS blob)),0)
                        +coalesce(length(cast(json_extract(payload,'$.thinking') AS blob)),0)) AS texts,
                    sum(coalesce(length(cast(json_extract(payload,'$.toolCallJson') AS blob)),0)) AS tools
                FROM messages GROUP BY conversation_id
            ), runsizes AS (
                SELECT conversation_id, sum(length(cast(payload AS blob))) AS bytes FROM runs GROUP BY conversation_id
            )
            SELECT c.id,c.title,c.model_id,c.last_updated,c.data_changed_at,c.unread,c.payload,
                coalesce(m.messages,0),coalesce(m.texts,0),coalesce(m.tools,0),
                length(cast(c.payload AS blob))+coalesce(m.bytes,0)+coalesce(r.bytes,0)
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
            entries.Add(new(chat, reader.GetInt64(7), text, tools, Math.Max(0, reader.GetInt64(10) - text - tools)));
        }
        var families = entries.ToLookup(x => AgentParent(x.Chat) ?? x.Chat.Id);
        return entries.Where(x => AgentParent(x.Chat) is null).Select(root =>
        {
            var family = families[root.Chat.Id];
            return new ConversationFootprint(root.Chat, family.Sum(x => x.Messages), family.Sum(x => x.Text),
                family.Sum(x => x.Tools), family.Sum(x => x.Metadata));
        }).ToArray();
    }
}
