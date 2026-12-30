using static Agora.Storage.AgentRows;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

internal sealed class AutomationTransactions(ConversationWriter session, ConversationDeletion deletion)
{
    // Old versions removed task history without removing its conversation. Identify
    // these by the original task message, never by matching text or a title.
    internal HashSet<string> LegacyTaskChats()
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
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
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            var cleanup = new List<Action>();
            var removed = new List<string>();
            foreach (var id in ids)
            {
                if (ReadConversation(transaction, id) is not { } chat) continue;
                var owner = chat.Payload.Element.TryGetProperty("taskId", out var task) ? task.GetString() : null;
                if (HasSyncBinding(transaction, id) || AgentParent(chat) != null ||
                    (owner != null ? owner != taskId : !IsTaskRoot(id)))
                    throw new InvalidOperationException("Task history changed or is shared.");
                cleanup.Add(deletion.StageConversationDeletion(transaction, id));
                removed.Add(id);
            }
            GraphWrites.WriteAutomationState(transaction, next);
            transaction.Commit();
            foreach (var id in removed) session.PublishConversationChange(id);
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
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            return command.ExecuteScalar() as string;
        }
    }

    internal string InitializeAutomationState(string payload)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            Execute(transaction, "INSERT OR IGNORE INTO automation_state(id,payload) VALUES(1,$p)", ("$p", payload));
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            var saved = (string)command.ExecuteScalar()!;
            transaction.Commit();
            return saved;
        }
    }

    internal void WriteAutomationState(string payload)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            GraphWrites.WriteAutomationState(transaction, payload);
            transaction.Commit();
        }
    }
}
