using Agora.Runtime;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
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
