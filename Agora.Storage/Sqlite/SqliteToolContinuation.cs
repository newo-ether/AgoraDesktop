using Agora.Runtime;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // The caller holds the conversation mailbox boundary; no network work occurs in this transaction.
    public StoredMessage ContinueToolGeneration(RunEffectIdentity identity, string modelMessageId,
        JsonObjectPayload modelPatch, IReadOnlyList<StoredMessage> results, string nextModelId, long at)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(modelPatch);
        ArgumentNullException.ThrowIfNull(results);
        ArgumentException.ThrowIfNullOrWhiteSpace(nextModelId);
        ValidateCheckpointPatch(modelPatch);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var run = ReadRuns(transaction, identity.ConversationId).SingleOrDefault(r => r.Id == identity.RunId);
            if (run is null || run.Status != RunStatus.Active || run.CurrentPass != identity.Pass)
                throw new InvalidOperationException("Tool continuation requires the current live pass.");
            var existing = ReadMessages(transaction, identity.ConversationId);
            var model = existing.SingleOrDefault(m => m.Id == modelMessageId);
            if (model is null || model.RunId != run.Id || model.Role != StoredMessageRole.Model || !IsInFlight(model.Status))
                throw new InvalidOperationException("Tool continuation model is missing or terminal.");
            var callRow = new StoredMessage(model.Id, model.ConversationId, model.ParentId, model.RunId, model.RunSequence,
                model.Role, StoredMessageStatus.Success, model.Timestamp, model.ModelName, payload: modelPatch);
            ValidateToolRound(identity, new[] { callRow }.Concat(results).ToArray());
            long sequence = checked(existing.Where(m => m.RunId == run.Id).Max(m => m.RunSequence) + 1);
            var assigned = results.Select((row, index) => WithSequence(row, checked(sequence + index))).ToArray();
            var next = new StoredMessage(nextModelId, run.ConversationId, assigned[^1].Id, run.Id,
                checked(sequence + assigned.Length), StoredMessageRole.Model, StoredMessageStatus.Sending, at, model.ModelName,
                payload: new JsonObjectPayload("{\"text\":\"\"}"));
            var graph = existing.ToDictionary(m => m.Id, StringComparer.Ordinal);
            foreach (var row in assigned.Append(next))
                if (!graph.TryAdd(row.Id, row)) throw new InvalidOperationException("Tool continuation identity is used.");
            foreach (var row in assigned.Append(next)) ValidateParentChain(row, graph);
            CommitAgentReceipts(transaction, identity.ConversationId, assigned, at);
            ApplyCheckpoint(transaction, model, StoredMessageStatus.Success, modelPatch);
            foreach (var row in assigned.Append(next)) InsertMessage(transaction, row);
            WriteSelection(transaction, "message_selections", run.ConversationId, new BranchSelection(model.Id, assigned[^1].Id));
            WriteSelection(transaction, "message_selections", run.ConversationId, new BranchSelection(assigned[^1].Id, next.Id));
            Execute(transaction, "UPDATE runs SET current_pass=$pass,checkpoint_at=max(checkpoint_at,$at) WHERE id=$id",
                ("$pass", checked(identity.Pass + 1)), ("$at", at), ("$id", run.Id));
            Execute(transaction, "UPDATE conversations SET data_changed_at=$at WHERE id=$id", ("$at", at), ("$id", run.ConversationId));
            CommitChange(transaction, run.ConversationId);
            return next;
        }
    }
}
