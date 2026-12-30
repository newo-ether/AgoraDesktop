using System.Text.Json;
using static Agora.Storage.ToolRoundPolicy;
using static Agora.Storage.BranchRules;
using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private static readonly HashSet<string> CheckpointFields = new(StringComparer.Ordinal)
    {
        "text", "images", "thoughts", "thoughtTitle", "tokenCount", "inputTokenCount", "cachedInputTokenCount",
        "cacheWriteInputTokenCount", "uncachedInputTokenCount", "outputTokenCount", "reasoningTokenCount",
        "generationDurationMs", "thoughtTimeMs", "segments", "statusDetail", "errorCode", "retryAttempt", "retryMaximum", "responseItems", "responseEndpoint", "responseModel", "anthropicBlocks", "anthropicEndpoint", "anthropicModel", "geminiParts", "geminiEndpoint", "geminiModel",
        "deepSeekEndpoint", "deepSeekModel", "deepSeekCalls", "deepSeekThought"
    };

    public bool UpdateCheckpoint(RunEffectIdentity identity, string messageId, StoredMessageStatus status,
        JsonObjectPayload patch, long at)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(patch);
        if (!IsInFlight(status)) throw new ArgumentException("Stream checkpoints must remain in flight.", nameof(status));
        ValidateCheckpointPatch(patch);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            // Streaming checkpoints run many times per second. Read only the live
            // run and the message being written instead of the whole conversation.
            var run = ReadRun(transaction, identity.ConversationId, identity.RunId);
            if (run is null || run.Status != RunStatus.Active || run.CurrentPass != identity.Pass) return false;
            var message = ReadMessage(transaction, identity.ConversationId, messageId);
            if (message is null || message.RunId != run.Id || message.Role != StoredMessageRole.Model || !IsInFlight(message.Status))
                return false;
            ApplyCheckpoint(transaction, message, status, patch);
            Execute(transaction, "UPDATE runs SET checkpoint_at=max(checkpoint_at,$at) WHERE id=$id", ("$at", at), ("$id", run.Id));
            Execute(transaction, "UPDATE conversations SET data_changed_at=$at WHERE id=$id", ("$at", at), ("$id", run.ConversationId));
            CommitChange(transaction, identity.ConversationId);
            return true;
        }
    }

    private StoredRun? ReadRun(SqliteTransaction transaction, string conversationId, string runId)
    {
        using var command = Command(transaction, "SELECT id,conversation_id,parent_run_id,status,current_pass,started_at,checkpoint_at,stop_at,ended_at,end_reason,payload FROM runs WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", runId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRunRow(reader) : null;
    }

    private StoredMessage? ReadMessage(SqliteTransaction transaction, string conversationId, string messageId)
    {
        using var command = Command(transaction, MessageSelect + " AND id=$id", ("$c", conversationId), ("$id", messageId));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadMessageRow(reader) : null;
    }

    public IReadOnlyList<StoredMessage> CommitToolRound(RunEffectIdentity identity, IReadOnlyList<StoredMessage> messages, long at)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(messages);
        ValidateToolRound(identity, messages);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var existing = ReadMessages(transaction, identity.ConversationId);
            if (ToolRoundPolicy.Replay(existing, messages) is { } replay)
            {
                transaction.Commit();
                return replay;
            }
            var run = ReadRun(transaction, identity.ConversationId, identity.RunId);
            if (run is null || run.Status != RunStatus.Active || run.CurrentPass != identity.Pass)
                throw new InvalidOperationException("Tool commit requires the exact current live Run/pass.");
            long next = checked(existing.Where(m => m.RunId == run.Id).Select(m => m.RunSequence).DefaultIfEmpty(-1).Max() + 1);
            var assigned = messages.Select((m, index) => WithSequence(m, checked(next + index))).ToArray();
            var graph = existing.ToDictionary(m => m.Id, StringComparer.Ordinal);
            foreach (var message in assigned)
                if (!graph.TryAdd(message.Id, message)) throw new InvalidOperationException("Tool message identity is used.");
            foreach (var message in assigned) ValidateParentChain(message, graph);
            foreach (var message in assigned) InsertMessage(transaction, message);
            Execute(transaction, "UPDATE runs SET checkpoint_at=max(checkpoint_at,$at) WHERE id=$id", ("$at", at), ("$id", run.Id));
            Execute(transaction, "UPDATE conversations SET data_changed_at=$at WHERE id=$c", ("$at", at), ("$c", run.ConversationId));
            CommitChange(transaction, identity.ConversationId);
            return Array.AsReadOnly(assigned);
        }
    }

    private static bool IsInFlight(StoredMessageStatus status) => status is StoredMessageStatus.Sending or
        StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling or StoredMessageStatus.Transcribing;

    private static void ValidateCheckpointPatch(JsonObjectPayload patch, bool completedSummary = false)
    {
        if (patch.Element.EnumerateObject().Any(field => !CheckpointFields.Contains(field.Name) &&
            !(completedSummary && field.NameEquals("planSnapshotJson") && field.Value.ValueKind == JsonValueKind.String)))
            throw new ArgumentException("Checkpoint attempts to change a non-streaming payload field.", nameof(patch));
    }
    private void ApplyCheckpoint(SqliteTransaction transaction, StoredMessage message, StoredMessageStatus status, JsonObjectPayload patch)
    {
        ValidateCheckpointPatch(patch, status == StoredMessageStatus.Success && message.Id.StartsWith("compact_", StringComparison.Ordinal));
        Execute(transaction, "UPDATE messages SET status=$status,payload=$payload WHERE id=$id AND run_id=$run AND conversation_id=$c",
            ("$status", (int)status), ("$payload", CheckpointPayloadMerge.Merge(message.Payload.Json, patch)),
            ("$id", message.Id), ("$run", message.RunId), ("$c", message.ConversationId));
    }

    // The caller holds the conversation mailbox boundary; no network work occurs in this transaction.
    public StoredMessage ContinueToolGeneration(RunEffectIdentity identity, string modelMessageId,
        string toolMessageId, JsonObjectPayload roundPayload, JsonObjectPayload aggregatePatch,
        IReadOnlyList<StoredMessage> results, long at)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolMessageId);
        ArgumentNullException.ThrowIfNull(roundPayload);
        ArgumentNullException.ThrowIfNull(aggregatePatch);
        ArgumentNullException.ThrowIfNull(results);
        if (!toolMessageId.StartsWith("tool_", StringComparison.Ordinal))
            throw new ArgumentException("Tool continuation requires a tool_ protocol identity.", nameof(toolMessageId));
        if (results.Any(row => !row.Id.StartsWith("result_", StringComparison.Ordinal)))
            throw new ArgumentException("Tool continuation results require result_ protocol identities.", nameof(results));
        ValidateCheckpointPatch(roundPayload);
        ValidateCheckpointPatch(aggregatePatch);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var run = ReadRun(transaction, identity.ConversationId, identity.RunId);
            if (run is null || run.Status != RunStatus.Active || run.CurrentPass != identity.Pass)
                throw new InvalidOperationException("Tool continuation requires the current live pass.");
            var existing = ReadMessages(transaction, identity.ConversationId);
            var model = existing.SingleOrDefault(m => m.Id == modelMessageId);
            if (model is null || model.RunId != run.Id || model.Role != StoredMessageRole.Model || !IsInFlight(model.Status))
                throw new InvalidOperationException("Tool continuation model is missing or terminal.");
            long sequence = checked(existing.Where(m => m.RunId == run.Id).Max(m => m.RunSequence) + 1);
            var toolParentId = existing.Where(m => m.RunId == run.Id && m.Id.StartsWith("result_", StringComparison.Ordinal))
                .OrderBy(m => m.RunSequence).LastOrDefault()?.Id ?? model.Id;
            var callRow = new StoredMessage(toolMessageId, model.ConversationId, toolParentId, model.RunId, sequence,
                StoredMessageRole.Model, StoredMessageStatus.Success, at, model.ModelName, payload: roundPayload);
            var assigned = results.Select((row, index) => WithSequence(row, checked(sequence + 1 + index))).ToArray();
            var round = new[] { callRow }.Concat(assigned).ToArray();
            ValidateToolRound(identity, round);
            var graph = existing.ToDictionary(m => m.Id, StringComparer.Ordinal);
            foreach (var row in round)
                if (!graph.TryAdd(row.Id, row)) throw new InvalidOperationException("Tool continuation identity is used.");
            foreach (var row in round) ValidateParentChain(row, graph);
            CommitAgentReceipts(transaction, identity.ConversationId, assigned, at);
            ApplyCheckpoint(transaction, model, StoredMessageStatus.Sending, aggregatePatch);
            foreach (var row in round) InsertMessage(transaction, row);
            Execute(transaction, "UPDATE runs SET current_pass=$pass,checkpoint_at=max(checkpoint_at,$at) WHERE id=$id",
                ("$pass", checked(identity.Pass + 1)), ("$at", at), ("$id", run.Id));
            Execute(transaction, "UPDATE conversations SET data_changed_at=$at WHERE id=$id", ("$at", at), ("$id", run.ConversationId));
            var updated = ReadMessage(transaction, identity.ConversationId, model.Id)
                ?? throw new InvalidOperationException("Tool continuation model is missing.");
            CommitChange(transaction, run.ConversationId);
            return updated;
        }
    }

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
