using Agora.Runtime;
using Microsoft.Data.Sqlite;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

// Visibility, row ordering and selection identity are shared by all graph transactions.
internal static class ConversationRows
{
    internal static StoredConversation? ReadConversation(SqliteTransaction transaction, string id, bool includeHidden = false)
    {
        using var command = Command(transaction, """
            SELECT id,title,model_id,last_updated,data_changed_at,unread,payload FROM conversations
            WHERE id=$id AND ($all OR id NOT IN sync_hidden)
            """, ("$id", id), ("$all", includeHidden));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new StoredConversation(reader.GetString(0), reader.GetString(1), Text(reader, 2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5), new JsonObjectPayload(reader.GetString(6))) : null;
    }

    internal static List<StoredRun> ReadRuns(SqliteTransaction transaction, string conversationId)
    {
        using var command = Command(transaction, "SELECT id,conversation_id,parent_run_id,status,current_pass,started_at,checkpoint_at,stop_at,ended_at,end_reason,payload FROM runs WHERE conversation_id=$c ORDER BY started_at,id", ("$c", conversationId));
        using var reader = command.ExecuteReader();
        var result = new List<StoredRun>();
        while (reader.Read()) result.Add(ReadRunRow(reader));
        return result;
    }

    internal static StoredRun ReadRunRow(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), Text(reader, 2),
        (RunStatus)reader.GetInt32(3), reader.GetInt32(4), reader.GetInt64(5), reader.GetInt64(6),
        Number(reader, 7), Number(reader, 8), reader.IsDBNull(9) ? null : (RunEndReason)reader.GetInt32(9), new JsonObjectPayload(reader.GetString(10)));

    internal const string MessageSelect = "SELECT id,conversation_id,parent_id,run_id,run_sequence,role,status,timestamp,model_name,consumed_at_pass,payload FROM messages WHERE conversation_id=$c";

    internal static List<StoredMessage> ReadRunMessages(SqliteTransaction transaction, StoredRun run)
    {
        using var command = Command(transaction, MessageSelect + " AND run_id=$run ORDER BY run_sequence",
            ("$c", run.ConversationId), ("$run", run.Id));
        return ReadMessageRows(command);
    }

    internal static List<StoredMessage> ReadMessages(SqliteTransaction transaction, string conversationId,
        string? runIds = null)
    {
        const string order = " ORDER BY run_id,run_sequence";
        using var command = runIds == null ? Command(transaction, MessageSelect + order, ("$c", conversationId)) :
            Command(transaction, MessageSelect + " AND run_id IN (SELECT value FROM json_each($runs))" + order,
                ("$c", conversationId), ("$runs", runIds));
        return ReadMessageRows(command);
    }

    internal static List<StoredMessage> ReadMessageRows(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var result = new List<StoredMessage>();
        while (reader.Read()) result.Add(ReadMessageRow(reader));
        return result;
    }

    internal static StoredMessage ReadMessageRow(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), Text(reader, 2),
        reader.GetString(3), reader.GetInt64(4), (StoredMessageRole)reader.GetInt32(5), (StoredMessageStatus)reader.GetInt32(6),
        reader.GetInt64(7), Text(reader, 8), reader.IsDBNull(9) ? null : reader.GetInt32(9), new JsonObjectPayload(reader.GetString(10)));

    internal static string SelectionTable(SelectionKind kind) => kind switch
    {
        SelectionKind.Run => "run_selections",
        SelectionKind.Message => "message_selections",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static List<BranchSelection> ReadSelections(SqliteTransaction transaction, SelectionKind kind, string conversationId)
    {
        using var command = Command(transaction, $"SELECT parent_id,child_id FROM {SelectionTable(kind)} WHERE conversation_id=$c ORDER BY parent_id", ("$c", conversationId));
        using var reader = command.ExecuteReader();
        var result = new List<BranchSelection>();
        while (reader.Read()) result.Add(new BranchSelection(Text(reader, 0), reader.GetString(1)));
        return result;
    }

    internal static StoredRun? ReadRun(SqliteTransaction transaction, string conversationId, string runId)
    {
        using var command = Command(transaction, "SELECT id,conversation_id,parent_run_id,status,current_pass,started_at,checkpoint_at,stop_at,ended_at,end_reason,payload FROM runs WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", runId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRunRow(reader) : null;
    }

    internal static StoredMessage? ReadMessage(SqliteTransaction transaction, string conversationId, string messageId)
    {
        using var command = Command(transaction, MessageSelect + " AND id=$id", ("$c", conversationId), ("$id", messageId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadMessageRow(reader) : null;
    }

    internal static bool HasLiveRun(SqliteTransaction transaction, string conversationId) =>
        ScalarLong(transaction, "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=$c AND active_slot=1)",
            ("$c", conversationId)) != 0;

    internal static bool HasSyncBinding(Microsoft.Data.Sqlite.SqliteTransaction transaction, string id) =>
        ScalarLong(transaction, "SELECT count(*) FROM sync_roots WHERE conversation_id=$id", ("$id", id)) != 0;
}
