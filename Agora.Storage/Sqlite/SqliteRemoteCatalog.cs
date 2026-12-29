using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed record RemoteCatalogFilter(int Count, string? Cursor, IReadOnlySet<string> PlaceholderTitles)
{
    internal bool AcceptsTitle(string id, string raw)
    {
        var title = raw.Trim();
        if (title.Length == 0 || title.Equals(id, StringComparison.OrdinalIgnoreCase)) return false;
        var words = title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return !PlaceholderTitles.Contains(string.Join(' ', words));
    }
}

public sealed record RemoteSessionHead(StoredConversation Conversation, string? Active, string? Completed);

public sealed partial class SqliteConversationStore
{
    public IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(IReadOnlySet<string> tasks, CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null)
    {
        lock (gate) return RemoteCatalogReader.Read(connection, tasks, token, page, ids);
    }
}

internal static class RemoteCatalogReader
{
    // The list and the targeted status calls share one short read transaction.
    // Fetch active and last completed turns only for the accepted headers. A
    // host activity signal or a pending approval is sampled after releasing SQL.
    internal static IReadOnlyList<RemoteSessionHead> Read(SqliteConnection connection, IReadOnlySet<string> tasks,
        CancellationToken token, RemoteCatalogFilter? page, IReadOnlySet<string>? ids)
    {
        token.ThrowIfCancellationRequested();
        if ((ids == null) == (page == null)) throw new ArgumentException("Specify a page or a set of session IDs.");
        if (ids?.Count == 0) return [];
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        string eligible = ConversationCatalogReader.ExcludeTasks(command, tasks);
        var rows = page != null ? ReadPage(command, eligible, page, token) : ReadSelected(command, eligible, ids!, token);
        if (rows.Count == 0) return [];
        token.ThrowIfCancellationRequested();
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(rows.Select(row => row.Id)));
        command.CommandText = """
            SELECT i.key,
                (SELECT id FROM runs WHERE conversation_id=i.value AND active_slot=1),
                (SELECT id FROM runs WHERE conversation_id=i.value AND active_slot IS NULL
                    ORDER BY started_at DESC,id DESC LIMIT 1)
            FROM json_each($ids) i
            """;
        using var reader = command.ExecuteReader();
        var result = new RemoteSessionHead[rows.Count];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            int index = reader.GetInt32(0);
            result[index] = new(rows[index], reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2));
        }
        reader.Close();
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return result;
    }

    // Direct status lookups include drafts. Keep the catalog's sort order,
    // hidden-state and automation exclusions without materializing other chats.
    private static IReadOnlyList<StoredConversation> ReadSelected(SqliteCommand command, string eligible,
        IReadOnlySet<string> ids, CancellationToken token)
    {
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        command.CommandText = $"""
            SELECT id,title,model_id,last_updated,data_changed_at,unread,payload
            FROM conversations c WHERE id IN (SELECT value FROM json_each($ids)) AND id NOT IN sync_hidden {eligible}
            ORDER BY last_updated DESC,id
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<StoredConversation>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6))));
        }
        return rows;
    }

    // Keep the ordered header scan separate from message checks. LIMIT -1
    // prevents SQLite from flattening the subquery and visiting every message
    // before the sort. Stop the reader once the page and its lookahead are full.
    private static IReadOnlyList<StoredConversation> ReadPage(SqliteCommand command, string eligible,
        RemoteCatalogFilter filter, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(filter.Count);
        if (filter.Count == 0) return [];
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
            if (rows.Count == filter.Count) break;
        }
        token.ThrowIfCancellationRequested();
        if (cursor.Length != 0 && (rows.Count == 0 || rows[0].Id != filter.Cursor)) throw new InvalidOperationException();
        return rows.AsReadOnly();
    }
}
