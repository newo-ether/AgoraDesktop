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
}
