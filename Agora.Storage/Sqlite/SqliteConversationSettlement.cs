using System.Text.Json.Nodes;
using Agora.Runtime;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public bool MarkStopping(RunEffectIdentity identity, long at)
    {
        ArgumentNullException.ThrowIfNull(identity);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            bool updated = Execute(transaction, """
                UPDATE runs SET status=1,stop_at=$at,checkpoint_at=max(checkpoint_at,$at)
                WHERE id=$id AND conversation_id=$c AND current_pass=$pass AND status=0
                """, ("$at", at), ("$id", identity.RunId), ("$c", identity.ConversationId), ("$pass", identity.Pass)) == 1;
            CommitChange(transaction, identity.ConversationId);
            return updated;
        }
    }

    public bool FinishRun(RunEffectIdentity identity, RunStatus status, RunEndReason reason,
        IReadOnlyList<StoredCheckpoint> checkpoints, long at, bool markConversationUnread, bool intermediate = false)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(checkpoints);
        if (status is not (RunStatus.Completed or RunStatus.Stopped or RunStatus.Failed) || !Enum.IsDefined(reason) ||
            checkpoints.Select(c => c.MessageId).Distinct(StringComparer.Ordinal).Count() != checkpoints.Count)
            throw new ArgumentException("Finalization requires a known terminal outcome and unique checkpoints.");
        foreach (var checkpoint in checkpoints)
            ValidateCheckpointPatch(checkpoint.Patch, status == RunStatus.Completed && checkpoint.Status == StoredMessageStatus.Success &&
                checkpoint.MessageId.StartsWith("compact_", StringComparison.Ordinal));
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var run = ReadRuns(transaction, identity.ConversationId).SingleOrDefault(r => r.Id == identity.RunId);
            if (run is null || run.CurrentPass != identity.Pass) return false;
            var rows = ReadMessages(transaction, run.ConversationId).Where(m => m.RunId == run.Id).ToArray();
            foreach (var checkpoint in checkpoints)
            {
                var row = rows.SingleOrDefault(m => m.Id == checkpoint.MessageId);
                if (row is null || row.Role != StoredMessageRole.Model)
                    throw new InvalidOperationException("Terminal checkpoint target is missing or belongs to another owner.");
            }
            if (!run.IsLive)
            {
                if (run.Status != status || run.EndReason != reason) return false;
                foreach (var checkpoint in checkpoints)
                {
                    var row = rows.Single(m => m.Id == checkpoint.MessageId);
                    if (row.Status != checkpoint.Status || !PatchMatches(row.Payload, checkpoint.Patch)) return false;
                }
                transaction.Commit();
                return true;
            }
            if (run.Status == RunStatus.Stopping && status != RunStatus.Stopped) return false;
            foreach (var checkpoint in checkpoints)
            {
                var row = rows.Single(m => m.Id == checkpoint.MessageId);
                if (!IsInFlight(row.Status))
                    throw new InvalidOperationException("Terminal checkpoint cannot replace an already terminal model row.");
                ApplyCheckpoint(transaction, row, checkpoint.Status, checkpoint.Patch);
            }
            var after = ReadMessages(transaction, run.ConversationId).Where(m => m.RunId == run.Id).ToArray();
            foreach (var row in after.Where(m => m.Role == StoredMessageRole.Model))
            {
                if (status != RunStatus.Stopped && IsInFlight(row.Status))
                    throw new InvalidOperationException("Natural finalization left an in-flight model row.");
                var payload = StopIncompleteTools(row.Payload);
                Execute(transaction, "UPDATE messages SET status=$status,payload=$payload WHERE id=$id",
                    ("$status", (int)(IsInFlight(row.Status) ? StoredMessageStatus.Stopped : row.Status)),
                    ("$payload", payload.Json), ("$id", row.Id));
            }
            Execute(transaction, """
                UPDATE runs SET status=$status,active_slot=NULL,checkpoint_at=max(checkpoint_at,$at),ended_at=$at,end_reason=$reason
                WHERE id=$id AND conversation_id=$c AND current_pass=$pass AND active_slot=1
                """, ("$status", (int)status), ("$at", at), ("$reason", (int)reason),
                ("$id", run.Id), ("$c", run.ConversationId), ("$pass", run.CurrentPass));
            Execute(transaction, "UPDATE conversations SET data_changed_at=$at,unread=CASE WHEN $unread=1 THEN 1 ELSE unread END WHERE id=$c",
                ("$at", at), ("$unread", markConversationUnread), ("$c", run.ConversationId));
            if (!intermediate && !after.Any(row => row.Id.StartsWith("compact_", StringComparison.Ordinal)))
                RecordAgentCompletion(transaction, identity.ConversationId, status, after, at);
            CommitChange(transaction, identity.ConversationId);
            return true;
        }
    }

    // Caller must first prove that this explicitly selected conversation has no process owner.
    public bool RecoverOrphan(RunRecoverySnapshot expected, long at)
    {
        ArgumentNullException.ThrowIfNull(expected);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var runs = ReadRuns(transaction, expected.ConversationId);
            var run = runs.SingleOrDefault(r => r.Id == expected.RunId);
            if (run is null || !run.IsLive || run.Status != expected.Status || run.CurrentPass != expected.Pass) return false;
            foreach (var row in ReadMessages(transaction, expected.ConversationId).Where(m => m.RunId == run.Id))
            {
                var payload = row.Role == StoredMessageRole.Model ? StopIncompleteTools(row.Payload) : row.Payload;
                var recoveredStatus = row.Role == StoredMessageRole.Model && IsInFlight(row.Status) ? StoredMessageStatus.Stopped : row.Status;
                if (payload != row.Payload || recoveredStatus != row.Status)
                    Execute(transaction, "UPDATE messages SET status=$status,payload=$payload WHERE id=$id",
                        ("$status", (int)recoveredStatus), ("$payload", payload.Json), ("$id", row.Id));
            }
            Execute(transaction, """
                UPDATE runs SET status=3,active_slot=NULL,ended_at=$at,end_reason=2,checkpoint_at=max(checkpoint_at,$at)
                WHERE id=$id AND conversation_id=$c AND current_pass=$pass AND active_slot=1
                """, ("$at", at), ("$id", run.Id), ("$c", run.ConversationId), ("$pass", run.CurrentPass));
            foreach (var edge in ReadSelections(transaction, "run_selections", run.ConversationId))
                if (!runs.Any(r => r.Id == edge.ChildId && r.ParentRunId == edge.ParentId))
                    Execute(transaction, "DELETE FROM run_selections WHERE conversation_id=$c AND parent_id IS $parent",
                        ("$c", run.ConversationId), ("$parent", edge.ParentId));
            Execute(transaction, "UPDATE conversations SET data_changed_at=$at WHERE id=$c", ("$at", at), ("$c", run.ConversationId));
            var interrupted = ReadMessages(transaction, expected.ConversationId).Where(m => m.RunId == run.Id).ToArray();
            if (!interrupted.Any(row => row.Id.StartsWith("compact_", StringComparison.Ordinal)))
                RecordAgentCompletion(transaction, expected.ConversationId, RunStatus.Failed, interrupted, at);
            CommitChange(transaction, expected.ConversationId);
            return true;
        }
    }

    private static bool PatchMatches(JsonObjectPayload current, JsonObjectPayload patch) =>
        patch.Element.EnumerateObject().All(field => current.Element.TryGetProperty(field.Name, out var value) &&
            System.Text.Json.JsonElement.DeepEquals(value, field.Value));

    private static JsonObjectPayload StopIncompleteTools(JsonObjectPayload payload)
    {
        var root = JsonNode.Parse(payload.Json)!.AsObject();
        if (root["segments"] is not JsonArray segments) return payload;
        bool changed = false;
        foreach (var segment in segments.OfType<JsonObject>())
        {
            if (segment["type"]?.ToString() != "tool") continue;
            var state = segment["toolState"]?.ToString();
            if (state is "succeeded" or "empty" or "failed" or "stopped" or "background_running") continue;
            segment["toolState"] = "stopped";
            changed = true;
        }
        return changed ? new JsonObjectPayload(root.ToJsonString()) : payload;
    }
}
