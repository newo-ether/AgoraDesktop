using System.Text.Json;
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
        using var command = Command(transaction, "SELECT id,conversation_id,parent_id,run_id,run_sequence,role,status,timestamp,model_name,consumed_at_pass,payload FROM messages WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", messageId));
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
            var matched = messages.Select(m => existing.SingleOrDefault(row => row.Id == m.Id)).ToArray();
            if (matched.Any(m => m is not null))
            {
                if (matched.Any(m => m is null)) throw new InvalidOperationException("Tool round replay is partial.");
                long start = matched[0]!.RunSequence;
                for (int i = 0; i < messages.Count; i++)
                    if (matched[i] != WithSequence(messages[i], checked(start + i)))
                        throw new InvalidOperationException("Tool round replay conflicts with durable rows.");
                transaction.Commit();
                return Array.AsReadOnly(matched.Select(m => m!).ToArray());
            }
            var run = ReadRuns(transaction, identity.ConversationId).SingleOrDefault(r => r.Id == identity.RunId);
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

    private static void ValidateToolRound(RunEffectIdentity identity, IReadOnlyList<StoredMessage> messages)
    {
        if (messages.Count < 2 || messages.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != messages.Count ||
            messages.Any(m => m.RunId != identity.RunId || m.ConversationId != identity.ConversationId ||
                m.Status != StoredMessageStatus.Success || m.ConsumedAtPass is not null) || messages[0].Role != StoredMessageRole.Model ||
            messages.Skip(1).Any(m => m.Role != StoredMessageRole.User || m.ParentId != messages[0].Id))
            throw new ArgumentException("Tool round requires one complete assistant call row and its complete results.");
        var calls = ToolSegments(messages[0]).ToArray();
        var ids = calls.Select(CallId).ToArray();
        if (ids.Length == 0 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ArgumentException("Tool request IDs must be nonempty and unique.");
        var results = messages.Skip(1).Select(message =>
        {
            var segments = ToolSegments(message).ToArray();
            if (segments.Length != 1 || !segments[0].TryGetProperty("toolResult", out var value) || value.ValueKind == JsonValueKind.Null)
                throw new ArgumentException("Every result row must contain exactly one complete tool result.");
            return CallId(segments[0]);
        }).ToArray();
        if (!ids.Order(StringComparer.Ordinal).SequenceEqual(results.Order(StringComparer.Ordinal)))
            throw new ArgumentException("Tool results must pair exactly with requested IDs.");
    }
    private static IEnumerable<JsonElement> ToolSegments(StoredMessage message)
    {
        if (!message.Payload.Element.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Tool rows require segments protocol metadata.");
        return segments.EnumerateArray().Where(segment => segment.ValueKind == JsonValueKind.Object &&
            segment.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "tool").ToArray();
    }
    private static string CallId(JsonElement segment)
    {
        if (!segment.TryGetProperty("toolCallId", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            throw new ArgumentException("Tool calls/results require an exact call ID.");
        return id.GetString()!;
    }
    private static StoredMessage WithSequence(StoredMessage message, long sequence) =>
        new(message.Id, message.ConversationId, message.ParentId, message.RunId, sequence, message.Role, message.Status,
            message.Timestamp, message.ModelName, message.ConsumedAtPass, message.Payload);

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
}
