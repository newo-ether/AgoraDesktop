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
            var run = ReadRun(transaction, identity.ConversationId, identity.RunId);
            if (run is null || run.CurrentPass != identity.Pass) return false;
            var rows = ReadRunMessages(transaction, run);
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
            var after = ReadRunMessages(transaction, run);
            foreach (var row in after.Where(m => m.Role == StoredMessageRole.Model))
            {
                if (status != RunStatus.Stopped && IsInFlight(row.Status))
                    throw new InvalidOperationException("Natural finalization left an in-flight model row.");
                var payload = ConversationRecovery.StopIncompleteTools(row.Payload);
                Execute(transaction, "UPDATE messages SET status=$status,payload=$payload WHERE id=$id",
                    ("$status", (int)(IsInFlight(row.Status) ? StoredMessageStatus.Stopped : row.Status)),
                    ("$payload", payload.Json), ("$id", row.Id));
            }
            bool silent = intermediate || after.Any(row => row.Id.StartsWith("compact_", StringComparison.Ordinal));
            Execute(transaction, RunCompletionSql.Finish, ("$status", (int)status), ("$at", at), ("$reason", (int)reason),
                ("$id", run.Id), ("$c", run.ConversationId), ("$pass", run.CurrentPass), ("$silent", silent));
            Execute(transaction, "UPDATE conversations SET data_changed_at=$at,unread=CASE WHEN $unread=1 THEN 1 ELSE unread END WHERE id=$c",
                ("$at", at), ("$unread", markConversationUnread), ("$c", run.ConversationId));
            if (!silent)
                RecordAgentCompletion(transaction, identity.ConversationId, status, after, at);
            CommitChange(transaction, identity.ConversationId);
            return true;
        }
    }

    private static bool PatchMatches(JsonObjectPayload current, JsonObjectPayload patch) =>
        patch.Element.EnumerateObject().All(field => current.Element.TryGetProperty(field.Name, out var value) &&
            System.Text.Json.JsonElement.DeepEquals(value, field.Value));
}
