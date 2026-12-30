using static Agora.Storage.StoredPayloadFields;
using System.Text.Json;
using static Agora.Storage.BranchRules;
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
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, run.ConversationId), expectedSelections))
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
            foreach (var selection in messageSelections) WriteSelection(transaction, SelectionKind.Message, run.ConversationId, selection);
            WriteSelection(transaction, SelectionKind.Run, run.ConversationId, new BranchSelection(run.ParentRunId, run.Id));
            Execute(transaction, """
                UPDATE conversations SET model_id=coalesce($model,model_id), data_changed_at=$at,
                    last_updated=CASE WHEN $touch=1 THEN $at ELSE last_updated END WHERE id=$c
                """, ("$model", conversationModelId), ("$at", at), ("$touch", touchConversationOnAdmission), ("$c", run.ConversationId));
            if (draftConsumption is not null) ConsumeComposerDraft(transaction, draftConsumption);
            var receipt = snapshot ? new DurableGraphSnapshot(ReadConversation(transaction, run.ConversationId)!,
                ReadRuns(transaction, run.ConversationId), ReadMessages(transaction, run.ConversationId),
                ReadSelections(transaction, SelectionKind.Message, run.ConversationId), ReadSelections(transaction, SelectionKind.Run, run.ConversationId)) : null;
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
        var argument = parents.Length == 1 ? parents[0] : JsonSerializer.Serialize(parents);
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

    private void WriteSelection(SqliteTransaction transaction, SelectionKind kind, string conversationId, BranchSelection selection)
    {
        Execute(transaction, $"DELETE FROM {SelectionTable(kind)} WHERE conversation_id=$c AND parent_id IS $parent",
            ("$c", conversationId), ("$parent", selection.ParentId));
        Execute(transaction, $"INSERT INTO {SelectionTable(kind)} VALUES($c,$parent,$child)",
            ("$c", conversationId), ("$parent", selection.ParentId), ("$child", selection.ChildId));
    }

    // Admission already holds the write transaction and has validated the parent chain.
    // Only this new user row may receive a delta. Never amend previously replayed rows.
    private StoredMessage WithInputPlan(SqliteTransaction transaction, StoredConversation owner, StoredMessage input,
        IReadOnlyDictionary<string, AdmissionEdge> edges, Dictionary<string, StoredMessage> rows)
    {
        if (input.Role != StoredMessageRole.User || input.ParentId == null || ProtocolResult(input) ||
            input.Id.StartsWith("result_", StringComparison.Ordinal) ||
            input.Payload.Element.TryGetProperty("planSnapshotJson", out _)) return input;
        var path = new Stack<string>();
        for (string? id = input.ParentId; id != null; )
        {
            var prior = edges[id];
            path.Push(id);
            if (id.StartsWith("compact_", StringComparison.Ordinal) && prior.Status == StoredMessageStatus.Success) break;
            id = prior.ParentId;
            if (id == null) return input;
        }
        // Normal histories without compaction never need to deserialize earlier messages.
        // Read the compacted suffix in one batch and retain admission-local predecessors.
        var missing = path.Where(id => !rows.ContainsKey(id)).ToArray();
        if (missing.Length != 0)
        {
            using var command = Command(transaction, MessageSelect + " AND id IN (SELECT value FROM json_each($ids))",
                ("$c", input.ConversationId), ("$ids", JsonSerializer.Serialize(missing)));
            foreach (var prior in ReadMessageRows(command)) rows.Add(prior.Id, prior);
        }
        return InputPlanSnapshot.Apply(owner, input, path.Select(id => rows[id]));
    }

    // Old versions removed task history without removing its conversation. Identify
    // these by the original task message, never by matching text or a title.
    public HashSet<string> LegacyTaskChats()
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, """
                SELECT c.id FROM conversations c WHERE json_extract(c.payload,'$.taskId') IS NULL
                    AND coalesce(json_extract(c.payload,'$.origin'),'') <> 'user'
                    AND (SELECT json_extract(m.payload,'$.source') FROM messages m
                         WHERE m.conversation_id=c.id AND m.parent_id IS NULL
                         ORDER BY m.rowid LIMIT 1)=$source
                """, ("$source", MessageSource.Encode(MessageSource.Task)!));
            using var reader = command.ExecuteReader();
            var result = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    internal void DeleteTaskHistory(string taskId, HashSet<string> ids, string next)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var cleanup = new List<Action>();
            var removed = new List<string>();
            foreach (var id in ids)
            {
                if (ReadConversation(transaction, id) is not { } chat) continue;
                var owner = chat.Payload.Element.TryGetProperty("taskId", out var task) ? task.GetString() : null;
                if (HasSyncBinding(transaction, id) || AgentParent(chat) != null ||
                    (owner != null ? owner != taskId : !IsTaskRoot(id)))
                    throw new InvalidOperationException("Task history changed or is shared.");
                cleanup.Add(StageConversationDeletion(transaction, id));
                removed.Add(id);
            }
            WriteAutomationState(transaction, next);
            transaction.Commit();
            foreach (var id in removed) PublishConversationChange(id);
            foreach (var finish in cleanup) finish();

            bool IsTaskRoot(string id)
            {
                using var command = Command(transaction, """
                    SELECT json_extract(payload,'$.source') FROM messages
                    WHERE conversation_id=$id AND parent_id IS NULL ORDER BY rowid LIMIT 1
                    """, ("$id", id));
                return MessageSource.Decode(command.ExecuteScalar() as string)?.Kind == MessageSource.TaskKind;
            }
        }
    }

    internal string? ReadAutomationState()
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            return command.ExecuteScalar() as string;
        }
    }

    internal string InitializeAutomationState(string payload)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            Execute(transaction, "INSERT OR IGNORE INTO automation_state(id,payload) VALUES(1,$p)", ("$p", payload));
            using var command = Command(transaction, "SELECT payload FROM automation_state WHERE id=1");
            var saved = (string)command.ExecuteScalar()!;
            transaction.Commit();
            return saved;
        }
    }

    internal void WriteAutomationState(string payload)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            WriteAutomationState(transaction, payload);
            transaction.Commit();
        }
    }

    private void WriteAutomationState(Microsoft.Data.Sqlite.SqliteTransaction transaction, string payload) =>
        Execute(transaction, "INSERT INTO automation_state(id,payload) VALUES(1,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload", ("$p", payload));
}
