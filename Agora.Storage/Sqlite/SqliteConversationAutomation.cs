namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Old versions removed task history without removing its conversation. Identify
    // these by the original task message, never by matching text or a title.
    public HashSet<string> LegacyTaskChats()
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, """
                SELECT c.id FROM conversations c WHERE json_extract(c.payload,'$.taskId') IS NULL
                    AND coalesce(json_extract(c.payload,'$.origin'),'') <> 'user'
                    AND (SELECT json_extract(m.payload,'$.source') FROM messages m
                         WHERE m.conversation_id=c.id AND m.parent_id IS NULL
                         ORDER BY m.rowid LIMIT 1)=$source
                """, ("$source", MessageSource.Encode(MessageSource.Task)!));
            using var reader = command.ExecuteReader();
            var result = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    internal void DeleteTaskHistory(string taskId, HashSet<string> ids, string next)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var cleanup = new List<Action>();
            var removed = new List<string>();
            foreach (var id in ids)
            {
                if (ReadConversation(transaction, id) is not { } chat) continue;
                var owner = chat.Payload.Element.TryGetProperty("taskId", out var task) ? task.GetString() : null;
                if (HasSyncBinding(transaction, id) || AgentParent(chat) != null ||
                    (owner != null ? owner != taskId : !IsTaskRoot(id)))
                    throw new InvalidOperationException("Task history changed or is shared.");
                cleanup.Add(StageConversationDeletion(transaction, id));
                removed.Add(id);
            }
            WriteAutomationState(transaction, next);
            transaction.Commit();
            foreach (var id in removed) PublishConversationChange(id);
            foreach (var finish in cleanup) finish();

            bool IsTaskRoot(string id)
            {
                using var command = Command(transaction, """
                    SELECT json_extract(payload,'$.source') FROM messages
                    WHERE conversation_id=$id AND parent_id IS NULL ORDER BY rowid LIMIT 1
                    """, ("$id", id));
                return MessageSource.Decode(command.ExecuteScalar() as string)?.Kind == MessageSource.TaskKind;
            }
        }
    }

    internal string? ReadAutomationState()
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            return command.ExecuteScalar() as string;
        }
    }

    internal string InitializeAutomationState(string payload)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            Execute(transaction, "INSERT OR IGNORE INTO automation_state(id,payload) VALUES(1,$p)", ("$p", payload));
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            var saved = (string)command.ExecuteScalar()!;
            transaction.Commit();
            return saved;
        }
    }

    internal void WriteAutomationState(string payload)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            WriteAutomationState(transaction, payload);
            transaction.Commit();
        }
    }

    private void WriteAutomationState(Microsoft.Data.Sqlite.SqliteTransaction transaction, string payload) =>
        Execute(transaction, "INSERT INTO automation_state(id,payload) VALUES(1,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload", ("$p", payload));
}
