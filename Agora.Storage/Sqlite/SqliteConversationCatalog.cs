using Microsoft.Data.Sqlite;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

// The desktop drawer, archive and web drawer use the same visibility and
// ordering. Only the paged chat view excludes task rows before taking its
// prefix. Archives still read every conversation with its full payload.
public sealed record ChatCatalogPage(int Count, IReadOnlySet<string> TaskChats);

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
            eligible = ExcludeTasks(command, page.TaskChats);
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

    internal static string ExcludeTasks(SqliteCommand command, IReadOnlySet<string> tasks)
    {
        const string eligible = "AND json_type(c.payload,'$.taskId') IS NOT 'text'";
        if (tasks.Count == 0) return eligible;
        command.Parameters.AddWithValue("$tasks", System.Text.Json.JsonSerializer.Serialize(tasks));
        return eligible + " AND c.id NOT IN (SELECT value FROM json_each($tasks) WHERE type='text')";
    }
}

internal sealed class ConversationCatalog(ConversationWriter session)
{
    internal IReadOnlyList<StoredConversation> ReadConversations(bool creationOrder = false, bool requireContent = false,
        ChatCatalogPage? page = null)
    {
        lock (session.Gate) return ConversationCatalogReader.Read(session.Connection, creationOrder, requireContent, page);
    }

    // Task history needs a short excerpt from the last message, never the entire conversation graph.
    internal IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)> ReadTaskPreviews(IEnumerable<string> ids)
    {
        string filter = System.Text.Json.JsonSerializer.Serialize(ids.ToArray());
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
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
    internal bool MarkGenerationRead(StoredConversation presented, CancellationToken token = default)
    {
        if (!presented.HasUnreadGeneration) return false;
        lock (session.Gate)
        {
            if (token.IsCancellationRequested) return false;
            using var transaction = session.Connection.BeginTransaction();
            if (token.IsCancellationRequested) return false;
            int changed = Execute(transaction,
                "UPDATE conversations SET unread=0 WHERE id=$id AND unread=1 AND data_changed_at=$seen",
                ("$id", presented.Id), ("$seen", presented.DataChangedAt));
            // Losing the page while SQL was blocked rolls the uncommitted change back.
            if (token.IsCancellationRequested) return false;
            if (changed != 0) session.CommitChange(transaction, presented.Id);
            else transaction.Commit();
            return changed != 0;
        }
    }

    internal IReadOnlyList<RemoteSessionHead> ReadRemoteSessions(IReadOnlySet<string> tasks, CancellationToken token,
        RemoteCatalogFilter? page = null, IReadOnlySet<string>? ids = null)
    {
        lock (session.Gate) return RemoteCatalogReader.Read(session.Connection, tasks, token, page, ids);
    }
}
