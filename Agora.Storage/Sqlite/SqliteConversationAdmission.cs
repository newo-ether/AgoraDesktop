using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public DurableGraphSnapshot AdmitGraph(RunEffectIdentity inputIdentity, StoredRun run,
        IReadOnlyList<StoredMessage> messages, IReadOnlyList<BranchSelection> messageSelections,
        string? conversationModelId, long at, bool touchConversationOnAdmission,
        StoredConversation? newConversation = null, IReadOnlyList<BranchSelection>? expectedSelections = null,
        DraftConsumption? draftConsumption = null) =>
        AdmitGraphCore(inputIdentity, run, messages, messageSelections, conversationModelId, at,
            touchConversationOnAdmission, newConversation, expectedSelections, draftConsumption, snapshot: true)!;

    // Execution already owns the proposed identity. It needs the commit barrier,
    // not a second materialization of the conversation under the writer lock.
    public void CommitAdmission(RunEffectIdentity inputIdentity, StoredRun run,
        IReadOnlyList<StoredMessage> messages, IReadOnlyList<BranchSelection> messageSelections,
        string? conversationModelId, long at, bool touchConversationOnAdmission,
        StoredConversation? newConversation, IReadOnlyList<BranchSelection>? expectedSelections,
        DraftConsumption? draftConsumption) =>
        AdmitGraphCore(inputIdentity, run, messages, messageSelections, conversationModelId, at,
            touchConversationOnAdmission, newConversation, expectedSelections, draftConsumption, snapshot: false);

    private DurableGraphSnapshot? AdmitGraphCore(RunEffectIdentity inputIdentity, StoredRun run,
        IReadOnlyList<StoredMessage> messages, IReadOnlyList<BranchSelection> messageSelections,
        string? conversationModelId, long at, bool touchConversationOnAdmission,
        StoredConversation? newConversation, IReadOnlyList<BranchSelection>? expectedSelections,
        DraftConsumption? draftConsumption, bool snapshot)
    {
        ArgumentNullException.ThrowIfNull(inputIdentity);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(messageSelections);
        if (inputIdentity.ConversationId != run.ConversationId || inputIdentity.RunId != run.Id ||
            inputIdentity.Pass != 0 || run.CurrentPass != 0 || run.Status != RunStatus.Active || messages.Count == 0 ||
            messages.Any(m => m.ConversationId != run.ConversationId || m.RunId != run.Id) ||
            !messages.Select(m => m.RunSequence).SequenceEqual(Enumerable.Range(0, messages.Count).Select(i => (long)i)) ||
            messages.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != messages.Count)
            throw new ArgumentException("Admission requires a fresh exact pass-zero Run and ordered messages.");
        if (conversationModelId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(conversationModelId);
        if (newConversation is not null && (newConversation.Id != run.ConversationId || conversationModelId is null))
            throw new ArgumentException("New conversation must match the Run and declare its model.");
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var conversation = ReadConversation(transaction, run.ConversationId);
            if (newConversation is not null)
            {
                if (conversation is not null) throw new InvalidOperationException("Conversation already exists.");
                InsertConversation(transaction, newConversation);
                if (draftConsumption != null) AdmitNewChatScope(transaction, run.ConversationId, draftConsumption);
                conversation = newConversation;
            }
            if (conversation is null) throw new InvalidOperationException("Conversation does not exist.");
            if (HasLiveRun(transaction, run.ConversationId) || ScalarLong(transaction, "SELECT count(*) FROM runs WHERE id=$id", ("$id", run.Id)) != 0)
                throw new InvalidOperationException("Run identity is used or the conversation already has live work.");
            if (run.ParentRunId is not null && ReadRun(transaction, run.ConversationId, run.ParentRunId) is not { IsLive: false })
                throw new InvalidOperationException("Parent Run is missing or not terminal.");
            if (expectedSelections is not null &&
                !SelectionsEqual(ReadSelections(transaction, "message_selections", run.ConversationId), expectedSelections))
                throw new InvalidOperationException("Branch selection changed before admission.");
            var edges = ReadAdmissionEdges(transaction, run.ConversationId, messages);
            foreach (var message in messages)
            {
                if (!edges.TryAdd(message.Id, new(message.ParentId, message.Status))) throw new InvalidOperationException("Message identity is used.");
                if (ScalarLong(transaction, "SELECT count(*) FROM messages WHERE id=$id", ("$id", message.Id)) != 0)
                    throw new InvalidOperationException("Message identity belongs to another graph.");
            }
            foreach (var message in messages) ValidateParentChain(message, edges, static edge => edge.ParentId);
            foreach (var selection in messageSelections)
                if (!messages.Any(m => m.Id == selection.ChildId && m.ParentId == selection.ParentId))
                    throw new ArgumentException("Admission selections must identify a newly inserted exact edge.");
            if (messageSelections.Select(s => s.ParentId).Distinct(StringComparer.Ordinal).Count() != messageSelections.Count)
                throw new ArgumentException("Admission cannot select two children for one parent.");
            foreach (var input in messages.Where(m => m.Role == StoredMessageRole.User))
                if (input.Payload.Element.TryGetProperty("subagentReceipts", out var receipts))
                    AckAgentResults(transaction, run.ConversationId, receipts, at);
            InsertRun(transaction, run);
            var planRows = messages.ToDictionary(row => row.Id, StringComparer.Ordinal);
            foreach (var message in messages)
                InsertMessage(transaction, WithInputPlan(transaction, conversation, message, edges, planRows));
            foreach (var selection in messageSelections) WriteSelection(transaction, "message_selections", run.ConversationId, selection);
            WriteSelection(transaction, "run_selections", run.ConversationId, new BranchSelection(run.ParentRunId, run.Id));
            Execute(transaction, """
                UPDATE conversations SET model_id=coalesce($model,model_id), data_changed_at=$at,
                    last_updated=CASE WHEN $touch=1 THEN $at ELSE last_updated END WHERE id=$c
                """, ("$model", conversationModelId), ("$at", at), ("$touch", touchConversationOnAdmission), ("$c", run.ConversationId));
            if (draftConsumption is not null) ConsumeComposerDraft(transaction, draftConsumption);
            var receipt = snapshot ? new DurableGraphSnapshot(ReadConversation(transaction, run.ConversationId)!,
                ReadRuns(transaction, run.ConversationId), ReadMessages(transaction, run.ConversationId),
                ReadSelections(transaction, "message_selections", run.ConversationId), ReadSelections(transaction, "run_selections", run.ConversationId)) : null;
            CommitChange(transaction, run.ConversationId);
            return receipt;
        }
    }

    // A caller can reconcile an uncertain commit using the exact proposed durable Run.
    public StoredRun? FindRun(string conversationId, string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            var result = ReadRun(transaction, conversationId, runId);
            transaction.Commit();
            return result;
        }
    }

    private readonly record struct AdmissionEdge(string? ParentId, StoredMessageStatus Status);

    // Only ancestors of new rows can affect chain validation and input plan deltas.
    // UNION bounds corrupt cycles. ValidateParentChain still rejects them as well
    // as missing edges, including edges between rows of this admission.
    private Dictionary<string, AdmissionEdge> ReadAdmissionEdges(SqliteTransaction transaction,
        string conversationId, IReadOnlyList<StoredMessage> messages)
    {
        var incoming = messages.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        var parents = messages.Select(row => row.ParentId).OfType<string>().Where(id => !incoming.Contains(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        var graph = new Dictionary<string, AdmissionEdge>(StringComparer.Ordinal);
        if (parents.Length == 0) return graph;
        // Most submissions extend a single tip. Bind it directly without starting the JSON serializer.
        var roots = parents.Length == 1 ? "SELECT $parents" : "SELECT value FROM json_each($parents)";
        var argument = parents.Length == 1 ? parents[0] : System.Text.Json.JsonSerializer.Serialize(parents);
        using var command = Command(transaction, $"""
            WITH RECURSIVE ancestors(id) AS (
                {roots}
                UNION
                SELECT m.parent_id FROM ancestors a JOIN messages m ON m.id=a.id
                WHERE m.conversation_id=$c AND m.parent_id IS NOT NULL
            )
            SELECT id,parent_id,status
            FROM messages WHERE conversation_id=$c AND id IN (SELECT id FROM ancestors)
            """, ("$c", conversationId), ("$parents", argument));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            graph.Add(reader.GetString(0), new(Text(reader, 1), (StoredMessageStatus)reader.GetInt32(2)));
        return graph;
    }

    private bool HasLiveRun(SqliteTransaction transaction, string conversationId) =>
        ScalarLong(transaction, "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=$c AND active_slot=1)",
            ("$c", conversationId)) != 0;

    private void InsertConversation(SqliteTransaction transaction, StoredConversation conversation) =>
        Execute(transaction, "INSERT INTO conversations VALUES($id,$title,$model,$updated,$changed,$unread,$payload)",
            ("$id", conversation.Id), ("$title", conversation.Title), ("$model", conversation.ModelId),
            ("$updated", conversation.LastUpdated), ("$changed", conversation.DataChangedAt),
            ("$unread", conversation.HasUnreadGeneration), ("$payload", conversation.Payload.Json));

    private void InsertRun(SqliteTransaction transaction, StoredRun run) =>
        Execute(transaction, "INSERT INTO runs VALUES($id,$c,$parent,$status,$pass,$started,$checkpoint,$stop,$ended,$reason,$slot,$payload)",
            ("$id", run.Id), ("$c", run.ConversationId), ("$parent", run.ParentRunId), ("$status", (int)run.Status),
            ("$pass", run.CurrentPass), ("$started", run.StartedAt), ("$checkpoint", run.LastCheckpointAt),
            ("$stop", run.StopRequestedAt), ("$ended", run.EndedAt), ("$reason", run.EndReason is null ? null : (int)run.EndReason),
            ("$slot", run.IsLive ? 1 : null), ("$payload", run.Payload.Json));

    private void InsertMessage(SqliteTransaction transaction, StoredMessage message) =>
        Execute(transaction, "INSERT INTO messages VALUES($id,$c,$parent,$run,$sequence,$consumed,$role,$status,$at,$model,$payload)",
            ("$id", message.Id), ("$c", message.ConversationId), ("$parent", message.ParentId), ("$run", message.RunId),
            ("$sequence", message.RunSequence), ("$consumed", message.ConsumedAtPass), ("$role", (int)message.Role),
            ("$status", (int)message.Status), ("$at", message.Timestamp), ("$model", message.ModelName), ("$payload", message.Payload.Json));

    private void WriteSelection(SqliteTransaction transaction, string table, string conversationId, BranchSelection selection)
    {
        Execute(transaction, $"DELETE FROM {table} WHERE conversation_id=$c AND parent_id IS $parent",
            ("$c", conversationId), ("$parent", selection.ParentId));
        Execute(transaction, $"INSERT INTO {table} VALUES($c,$parent,$child)",
            ("$c", conversationId), ("$parent", selection.ParentId), ("$child", selection.ChildId));
    }

    private static bool SelectionsEqual(IEnumerable<BranchSelection> left, IEnumerable<BranchSelection> right) =>
        left.OrderBy(s => s.ParentId, StringComparer.Ordinal).ThenBy(s => s.ChildId, StringComparer.Ordinal)
            .SequenceEqual(right.OrderBy(s => s.ParentId, StringComparer.Ordinal).ThenBy(s => s.ChildId, StringComparer.Ordinal));

    private static void ValidateParentChain(StoredMessage message, IReadOnlyDictionary<string, StoredMessage> graph) =>
        ValidateParentChain(message, graph, static row => row.ParentId);

    private static void ValidateParentChain<T>(StoredMessage message, IReadOnlyDictionary<string, T> graph,
        Func<T, string?> parentOf)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { message.Id };
        var parent = message.ParentId;
        while (parent is not null)
        {
            if (!visited.Add(parent) || !graph.TryGetValue(parent, out var ancestor))
                throw new InvalidOperationException("Message parent chain is missing or cyclic.");
            parent = parentOf(ancestor);
        }
    }
}
