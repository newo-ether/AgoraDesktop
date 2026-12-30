using Microsoft.Data.Sqlite;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

internal static class GraphWrites
{
    internal static void InsertConversation(SqliteTransaction transaction, StoredConversation conversation) =>
        Execute(transaction, "INSERT INTO conversations VALUES($id,$title,$model,$updated,$changed,$unread,$payload)",
            ("$id", conversation.Id), ("$title", conversation.Title), ("$model", conversation.ModelId),
            ("$updated", conversation.LastUpdated), ("$changed", conversation.DataChangedAt),
            ("$unread", conversation.HasUnreadGeneration), ("$payload", conversation.Payload.Json));

    internal static void InsertRun(SqliteTransaction transaction, StoredRun run) =>
        Execute(transaction, "INSERT INTO runs VALUES($id,$c,$parent,$status,$pass,$started,$checkpoint,$stop,$ended,$reason,$slot,$payload)",
            ("$id", run.Id), ("$c", run.ConversationId), ("$parent", run.ParentRunId), ("$status", (int)run.Status),
            ("$pass", run.CurrentPass), ("$started", run.StartedAt), ("$checkpoint", run.LastCheckpointAt),
            ("$stop", run.StopRequestedAt), ("$ended", run.EndedAt), ("$reason", run.EndReason is null ? null : (int)run.EndReason),
            ("$slot", run.IsLive ? 1 : null), ("$payload", run.Payload.Json));

    internal static void InsertMessage(SqliteTransaction transaction, StoredMessage message) =>
        Execute(transaction, "INSERT INTO messages VALUES($id,$c,$parent,$run,$sequence,$consumed,$role,$status,$at,$model,$payload)",
            ("$id", message.Id), ("$c", message.ConversationId), ("$parent", message.ParentId), ("$run", message.RunId),
            ("$sequence", message.RunSequence), ("$consumed", message.ConsumedAtPass), ("$role", (int)message.Role),
            ("$status", (int)message.Status), ("$at", message.Timestamp), ("$model", message.ModelName), ("$payload", message.Payload.Json));

    internal static void WriteSelection(SqliteTransaction transaction, SelectionKind kind, string conversationId, BranchSelection selection)
    {
        Execute(transaction, $"DELETE FROM {SelectionTable(kind)} WHERE conversation_id=$c AND parent_id IS $parent",
            ("$c", conversationId), ("$parent", selection.ParentId));
        Execute(transaction, $"INSERT INTO {SelectionTable(kind)} VALUES($c,$parent,$child)",
            ("$c", conversationId), ("$parent", selection.ParentId), ("$child", selection.ChildId));
    }

    internal static void WriteAutomationState(Microsoft.Data.Sqlite.SqliteTransaction transaction, string payload) =>
        Execute(transaction, "INSERT INTO automation_state(id,payload) VALUES(1,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload", ("$p", payload));

    internal static void TouchTree(SqliteTransaction transaction, string conversationId, long at, bool touch) =>
        Execute(transaction, """
            UPDATE conversations SET data_changed_at=$at,last_updated=CASE WHEN $touch=1 THEN $at ELSE last_updated END WHERE id=$c
            """, ("$at", at), ("$touch", touch), ("$c", conversationId));
}
