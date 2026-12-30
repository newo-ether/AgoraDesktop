using static Agora.Storage.BranchRules;
using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public void ReplaceOutputGraph(RunEffectIdentity identity, StoredRun run, StoredMessage output,
        StoredMessage expected, IReadOnlyList<BranchSelection> expectedSelections, long at, bool touchConversation)
    {
        ArgumentNullException.ThrowIfNull(expectedSelections);
        if (identity.RunId != run.Id || identity.ConversationId != run.ConversationId || identity.Pass != 0 ||
            run.Status != RunStatus.Active || run.CurrentPass != 0 || output.RunId != run.Id || output.RunSequence != 0 ||
            output.Id != expected.Id || output.ParentId != expected.ParentId || output.ConversationId != run.ConversationId ||
            expected.ConversationId != run.ConversationId || !expected.Id.StartsWith("compact_", StringComparison.Ordinal) ||
            output.Status != StoredMessageStatus.Sending || output.Role != expected.Role)
            throw new ArgumentException("Replacement requires one fresh pass-zero Run and the exact Compact output target.");
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var target = ReadMessage(transaction, run.ConversationId, expected.Id);
            var oldRun = ReadRun(transaction, run.ConversationId, expected.RunId);
            if (target != expected || oldRun is null || oldRun.IsLive || HasLiveRun(transaction, run.ConversationId) ||
                ScalarLong(transaction, "SELECT count(*) FROM messages WHERE conversation_id=$c AND run_id=$r",
                    ("$c", run.ConversationId), ("$r", oldRun.Id)) != 1 ||
                expected.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Error or StoredMessageStatus.Stopped) ||
                oldRun.ParentRunId != run.ParentRunId ||
                (expected.ParentId is not null && (ReadMessage(transaction, run.ConversationId, expected.ParentId) is not { } parent ||
                    parent.RunId != run.ParentRunId)) ||
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, run.ConversationId), expectedSelections))
                throw new InvalidOperationException("Replacement target, branch or lifecycle changed.");
            InsertRun(transaction, run);
            Execute(transaction, """
                UPDATE messages SET run_id=$run,run_sequence=0,status=$status,model_name=$model,payload=$payload
                WHERE id=$id AND conversation_id=$c
                """, ("$run", run.Id), ("$status", (int)output.Status), ("$model", output.ModelName),
                ("$payload", ReplacementPayload(expected.Payload, output.Payload).Json), ("$id", output.Id), ("$c", run.ConversationId));
            RewireRun(transaction, run.ConversationId, oldRun, run.Id);
            EraseStaleSyncDetails(transaction, run.ConversationId, expected.Id);
            Execute(transaction, "DELETE FROM runs WHERE id=$id", ("$id", oldRun.Id));
            TouchTree(transaction, run.ConversationId, at, touchConversation);
            CommitChange(transaction, run.ConversationId);
        }
    }

    public bool DeleteCompact(string conversationId, StoredMessage expected, long at)
    {
        if (expected.ConversationId != conversationId || !expected.Id.StartsWith("compact_", StringComparison.Ordinal))
            throw new ArgumentException("Deletion requires an exact Compact identity.");
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var target = ReadMessage(transaction, conversationId, expected.Id);
            if (target is null) return false;
            if (target != expected || HasLiveRun(transaction, conversationId))
                throw new InvalidOperationException("Deletion target changed or the conversation is busy.");
            var selections = ReadSelections(transaction, SelectionKind.Message, conversationId);
            var child = selections.SingleOrDefault(s => s.ParentId == expected.Id);
            Execute(transaction, "DELETE FROM message_selections WHERE conversation_id=$c AND (parent_id=$id OR child_id=$id)",
                ("$c", conversationId), ("$id", expected.Id));
            Execute(transaction, "UPDATE messages SET parent_id=$parent WHERE conversation_id=$c AND parent_id=$id",
                ("$parent", expected.ParentId), ("$c", conversationId), ("$id", expected.Id));
            if (child is not null && selections.Any(s => s.ParentId == expected.ParentId && s.ChildId == expected.Id))
                WriteSelection(transaction, SelectionKind.Message, conversationId, new BranchSelection(expected.ParentId, child.ChildId));
            Execute(transaction, "DELETE FROM messages WHERE id=$id", ("$id", expected.Id));
            EraseStaleSyncDetails(transaction, conversationId);
            if (ScalarLong(transaction, "SELECT count(*) FROM messages WHERE conversation_id=$c AND run_id=$r",
                ("$c", conversationId), ("$r", expected.RunId)) == 0)
            {
                var run = ReadRun(transaction, conversationId, expected.RunId)
                    ?? throw new InvalidOperationException("Compact Run is missing.");
                RewireRun(transaction, conversationId, run, run.ParentRunId);
                Execute(transaction, "DELETE FROM runs WHERE id=$id", ("$id", run.Id));
            }
            TouchTree(transaction, conversationId, at, true);
            CommitChange(transaction, conversationId);
            return true;
        }
    }

    private void RewireRun(SqliteTransaction transaction, string conversationId, StoredRun removed, string? replacement)
    {
        var selections = ReadSelections(transaction, SelectionKind.Run, conversationId);
        var child = selections.SingleOrDefault(s => s.ParentId == removed.Id);
        var selected = selections.Any(s => s.ParentId == removed.ParentRunId && s.ChildId == removed.Id);
        Execute(transaction, "DELETE FROM run_selections WHERE conversation_id=$c AND (parent_id=$id OR child_id=$id)",
            ("$c", conversationId), ("$id", removed.Id));
        Execute(transaction, "UPDATE runs SET parent_run_id=$replacement WHERE conversation_id=$c AND parent_run_id=$id",
            ("$replacement", replacement), ("$c", conversationId), ("$id", removed.Id));
        if (replacement != removed.ParentRunId)
        {
            if (selected) WriteSelection(transaction, SelectionKind.Run, conversationId, new BranchSelection(removed.ParentRunId, replacement!));
            if (child is not null) WriteSelection(transaction, SelectionKind.Run, conversationId, new BranchSelection(replacement, child.ChildId));
        }
        else if (selected && child is not null)
            WriteSelection(transaction, SelectionKind.Run, conversationId, new BranchSelection(replacement, child.ChildId));
    }

    private static JsonObjectPayload ReplacementPayload(JsonObjectPayload previous, JsonObjectPayload output)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(previous.Json)!.AsObject();
        foreach (var name in CheckpointFields) payload.Remove(name);
        foreach (var field in output.Element.EnumerateObject())
            payload[field.Name] = System.Text.Json.Nodes.JsonNode.Parse(field.Value.GetRawText());
        return new JsonObjectPayload(payload.ToJsonString());
    }

    private void TouchTree(SqliteTransaction transaction, string conversationId, long at, bool touch) =>
        Execute(transaction, """
            UPDATE conversations SET data_changed_at=$at,last_updated=CASE WHEN $touch=1 THEN $at ELSE last_updated END WHERE id=$c
            """, ("$at", at), ("$touch", touch), ("$c", conversationId));
}
