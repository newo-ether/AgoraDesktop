using Microsoft.Data.Sqlite;

namespace Agora.Storage;

// The desktop drawer, archive and web drawer use the same visibility and
// ordering. Only the paged chat view excludes task rows before taking its
// prefix. Archives still read every conversation with its full payload.
public sealed record ChatCatalogPage(int Count, IReadOnlySet<string> TaskChats)
{
    public RemoteCatalogFilter? Remote { get; init; }
}

public sealed record RemoteCatalogFilter(string? Cursor, IReadOnlySet<string> PlaceholderTitles, CancellationToken Cancellation)
{
    internal bool AcceptsTitle(string id, string raw)
    {
        var title = raw.Trim();
        if (title.Length == 0 || title.Equals(id, StringComparison.OrdinalIgnoreCase)) return false;
        var words = title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return !PlaceholderTitles.Contains(string.Join(' ', words));
    }
}

internal static class ConversationCatalogReader
{
    internal static IReadOnlyList<StoredConversation> Read(SqliteConnection connection, bool creationOrder,
        bool requireContent, ChatCatalogPage? page)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        const string content = """
            AND (EXISTS (SELECT 1 FROM messages WHERE conversation_id=c.id)
                OR EXISTS (SELECT 1 FROM runs WHERE conversation_id=c.id AND active_slot=1))
            """;
        string eligible = "";
        if (page != null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(page.Count);
            eligible = "AND json_type(c.payload,'$.taskId') IS NOT 'text'";
            if (page.TaskChats.Count != 0)
            {
                eligible += " AND c.id NOT IN (SELECT value FROM json_each($tasks) WHERE type='text')";
                command.Parameters.AddWithValue("$tasks", System.Text.Json.JsonSerializer.Serialize(page.TaskChats));
            }
            if (page.Remote is { } remote)
            {
                var rows = ReadRemote(command, eligible, page.Count, remote);
                transaction.Commit();
                return rows;
            }
            command.Parameters.AddWithValue("$count", page.Count);
        }
        command.CommandText = $"""
            SELECT id,title,model_id,last_updated,data_changed_at,unread,payload
            FROM conversations c WHERE id NOT IN sync_hidden
            {(requireContent ? content : "")} {eligible}
            ORDER BY {(creationOrder ? "rowid" : "last_updated DESC,id")}
            {(page != null ? "LIMIT $count" : "")}
            """;
        using var reader = command.ExecuteReader();
        var result = new List<StoredConversation>();
        while (reader.Read())
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6))));
        reader.Close();
        transaction.Commit();
        return result.AsReadOnly();
    }

    // Keep the ordered header scan separate from message checks. LIMIT -1
    // prevents SQLite from flattening the subquery and visiting every message
    // before the sort. Stop the reader once the page and its lookahead are full.
    private static IReadOnlyList<StoredConversation> ReadRemote(SqliteCommand command, string eligible, int count,
        RemoteCatalogFilter filter)
    {
        var token = filter.Cancellation;
        token.ThrowIfCancellationRequested();
        if (count == 0) return [];
        string cursor = "";
        if (!string.IsNullOrEmpty(filter.Cursor))
        {
            command.Parameters.AddWithValue("$cursor", filter.Cursor);
            cursor = """
                AND (c.last_updated < (SELECT last_updated FROM conversations WHERE id=$cursor)
                    OR c.last_updated = (SELECT last_updated FROM conversations WHERE id=$cursor) AND c.id >= $cursor)
                """;
        }

        // Drop exact stock labels before any message lookup. The reader
        // handles Unicode whitespace and case variants with .NET semantics.
        command.Parameters.AddWithValue("$titles", System.Text.Json.JsonSerializer.Serialize(filter.PlaceholderTitles));
        // Match DesktopRuntime.IsVisibleMessage, including legacy tool results.
        // A new active slot needs progress before it can stand in for content.
        command.CommandText = $"""
            SELECT c.*, CASE WHEN EXISTS (
                SELECT 1 FROM messages m WHERE m.conversation_id=c.id
                    AND m.id NOT GLOB 'tool_*' AND m.id NOT GLOB 'result_*'
                    AND (m.role<>0 OR NOT EXISTS (
                        SELECT 1 FROM json_each(m.payload,'$.segments') s
                        WHERE CASE WHEN s.type='object' THEN json_type(s.value,'$.toolResult') END IS NOT NULL)))
                THEN 1 ELSE EXISTS (
                    SELECT 1 FROM runs r WHERE r.conversation_id=c.id AND r.active_slot=1
                        AND (r.current_pass>0 OR r.checkpoint_at>r.started_at)) END
            FROM (
                SELECT id,title,model_id,last_updated,data_changed_at,unread,payload
                FROM conversations c WHERE id NOT IN sync_hidden {eligible} {cursor}
                    AND title<>'' AND title<>id AND title NOT IN (SELECT value FROM json_each($titles))
                ORDER BY last_updated DESC,id LIMIT -1
            ) c
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<StoredConversation>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (!reader.GetBoolean(7)) continue;
            var id = reader.GetString(0);
            var title = reader.GetString(1);
            if (!filter.AcceptsTitle(id, title)) continue;
            rows.Add(new(id, title, reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6))));
            if (rows.Count == count) break;
        }
        token.ThrowIfCancellationRequested();
        if (cursor.Length != 0 && (rows.Count == 0 || rows[0].Id != filter.Cursor)) throw new InvalidOperationException();
        return rows.AsReadOnly();
    }
}

public sealed partial class SqliteConversationStore
{
    public IReadOnlyList<StoredConversation> ReadConversations() => ReadConversations(false);

    public IReadOnlyList<StoredConversation> ReadConversations(bool creationOrder, bool requireContent = false,
        ChatCatalogPage? page = null)
    {
        lock (gate) return ConversationCatalogReader.Read(connection, creationOrder, requireContent, page);
    }

    // Task history needs a short excerpt from the last message, never the entire conversation graph.
    public IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)> ReadTaskPreviews(IEnumerable<string> ids)
    {
        string filter = System.Text.Json.JsonSerializer.Serialize(ids.ToArray());
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, """
                SELECT c.id,c.title,c.model_id,c.last_updated,c.data_changed_at,c.unread,c.payload,
                    (SELECT substr(json_extract(m.payload,'$.text'),1,256)
                     FROM messages m WHERE m.conversation_id=c.id
                     ORDER BY m.timestamp DESC,m.rowid DESC LIMIT 1)
                FROM conversations c WHERE c.id IN (SELECT value FROM json_each($ids)) AND c.id NOT IN sync_hidden
                """, ("$ids", filter));
            using var reader = command.ExecuteReader();
            var result = new Dictionary<string, (StoredConversation, string)>(StringComparer.Ordinal);
            while (reader.Read())
            {
                var conversation = new StoredConversation(reader.GetString(0), reader.GetString(1), Text(reader, 2),
                    reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6)));
                result.Add(conversation.Id, (conversation, Text(reader, 7) ?? ""));
            }
            return result;
        }
    }

    // A delayed acknowledgement must not clear a newer result or reorder the drawer.
    public bool MarkGenerationRead(StoredConversation presented, CancellationToken token = default)
    {
        if (!presented.HasUnreadGeneration) return false;
        lock (gate)
        {
            if (token.IsCancellationRequested) return false;
            using var transaction = connection.BeginTransaction();
            if (token.IsCancellationRequested) return false;
            int changed = Execute(transaction,
                "UPDATE conversations SET unread=0 WHERE id=$id AND unread=1 AND data_changed_at=$seen",
                ("$id", presented.Id), ("$seen", presented.DataChangedAt));
            // Losing the page while SQL was blocked rolls the uncommitted change back.
            if (token.IsCancellationRequested) return false;
            if (changed != 0) CommitChange(transaction, presented.Id);
            else transaction.Commit();
            return changed != 0;
        }
    }

    // Consumers re-read durable state. A notification never carries an authoritative row snapshot.
    public event Action<string>? Changed;

    private void CommitChange(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId)
    {
        transaction.Commit();
        PublishConversationChange(conversationId);
    }

    private void PublishConversationChange(string conversationId)
    {
        var observers = Changed;
        if (observers is null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            foreach (Action<string> observer in observers.GetInvocationList())
            {
                try { observer(conversationId); }
                catch (Exception) { /* A display observer cannot invalidate an already committed transaction. */ }
            }
        });
    }
}
