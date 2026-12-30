using static Agora.Storage.BranchRules;
using System.Text.Json.Nodes;
using static Agora.Storage.ConversationMediaReferences;
using Agora.Runtime;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

// A confirmation is bound to the graph shown when the dialog opened. A revoked and
// subsequently re-granted share has a different root even on the same device pair.
public sealed record BranchRemovalConfirmation(DurableGraphSnapshot Displayed, string? Pair, string? Root)
{
    internal void VerifyTransaction(SqliteTransaction transaction, string id,
        IReadOnlyList<StoredMessage> messages, IReadOnlyList<StoredRun> runs)
    {
        Verify(id, messages, runs);
        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT pair,root FROM sync_roots WHERE conversation_id=$id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (reader.Read() ? reader.GetString(0) != Pair || reader.GetString(1) != Root
            : Pair != null || Root != null)
            throw new SyncScopeChangedException();
    }

    public void Verify(string id, IReadOnlyList<StoredMessage> messages, IReadOnlyList<StoredRun> runs)
    {
        if (id != Displayed.Conversation.Id || !Displayed.Messages.SequenceEqual(messages) ||
            !Displayed.Runs.SequenceEqual(runs))
            throw new InvalidOperationException("The conversation changed during deletion.");
    }
}

public static class MessageSubtree
{
    // Deletion admission and the write transaction must use the same definition
    // of a descendant, including protocol and hidden siblings.
    public static HashSet<string> Members(IReadOnlyList<StoredMessage> messages, string root)
    {
        if (!messages.Any(m => m.Id == root)) return [];
        var children = messages.ToLookup(row => row.ParentId);
        var result = new HashSet<string>(StringComparer.Ordinal) { root };
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var parent))
            foreach (var row in children[parent])
                if (result.Add(row.Id)) pending.Enqueue(row.Id);
        return result;
    }
}

public sealed partial class SqliteConversationStore
{
    public bool SelectMessageBranch(string conversationId, StoredMessage expected, string childId,
        IReadOnlyList<BranchSelection> expectedSelections, long at)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var runs = ReadRuns(transaction, conversationId);
            if (runs.Any(run => run.IsLive) || ReadMessage(transaction, conversationId, expected.Id) != expected ||
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, conversationId), expectedSelections))
                throw new InvalidOperationException("Branch target changed or the conversation is busy.");
            var child = ReadMessage(transaction, conversationId, childId);
            if (child is null || child.ParentId != expected.ParentId || child.Role != expected.Role ||
                expected.ConversationId != conversationId ||
                child.Id.StartsWith("tool_", StringComparison.Ordinal) || expected.Id.StartsWith("tool_", StringComparison.Ordinal) ||
                child.Id.StartsWith("result_", StringComparison.Ordinal) || expected.Id.StartsWith("result_", StringComparison.Ordinal) ||
                child.Role == StoredMessageRole.User && (HasToolSegments(child) || HasToolSegments(expected)) ||
                child.Id.StartsWith("compact_", StringComparison.Ordinal) || expected.Id.StartsWith("compact_", StringComparison.Ordinal))
                throw new ArgumentException("Branch selection requires an ordinary sibling.", nameof(childId));
            WriteSelection(transaction, SelectionKind.Message, conversationId, new(child.ParentId, child.Id));
            SelectRunAncestry(transaction, runs, child.RunId);
            TouchTree(transaction, conversationId, at, false);
            CommitChange(transaction, conversationId);
            return true;
        }
    }

    public bool DeleteMessageBranch(string conversationId, StoredMessage expected,
        IReadOnlyList<BranchSelection> expectedSelections, long at, BranchRemovalConfirmation? confirmation = null)
    {
        if (expected.ConversationId != conversationId)
            throw new InvalidOperationException("Deletion target belongs to another conversation.");
        if (expected.Id.StartsWith("compact_", StringComparison.Ordinal))
            throw new ArgumentException("Compact deletion has target-only semantics.", nameof(expected));
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var messages = ReadMessages(transaction, conversationId);
            var runs = ReadRuns(transaction, conversationId);
            confirmation?.VerifyTransaction(transaction, conversationId, messages, runs);
            if (messages.All(row => row.Id != expected.Id)) return false;
            if (expected.ConversationId != conversationId || messages.Single(row => row.Id == expected.Id) != expected ||
                runs.Any(run => run.IsLive) || !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, conversationId), expectedSelections))
                throw new InvalidOperationException("Deletion target changed or the conversation is busy.");
            var removed = MessageSubtree.Members(messages, expected.Id);
            if (ReadConversation(transaction, conversationId) == null)
                throw new InvalidOperationException("Conversation is no longer visible.");
            bool shared = RecordBranchRemoval(transaction, conversationId, removed, removed.Count == messages.Count);
            if (removed.Count == messages.Count && !shared) return DeleteConversationTree(transaction, conversationId);
            var media = new HashSet<string>(MediaComparer);
            RemoveBranches(transaction, conversationId, messages, runs, removed, expected.ParentId, at, media);
            CommitChange(transaction, conversationId);
            ReclaimMedia(media);
            return true;
        }
    }

    private void RemoveBranches(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId,
        List<StoredMessage> messages, List<StoredRun> runs, HashSet<string> removed,
        string? parentId, long at, HashSet<string> media)
    {
        foreach (var row in messages)
            if (removed.Contains(row.Id)) ReadMessageMedia(row.Payload.Element, media);
        var emptyRuns = FindEmptyRuns(messages, runs, removed);
        var repaired = RepairMessageSelections(ReadSelections(transaction, SelectionKind.Message, conversationId), messages, removed);
        Execute(transaction, "DELETE FROM message_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in repaired) WriteSelection(transaction, SelectionKind.Message, conversationId, edge);
        var runEdges = RepairRunSelections(ReadSelections(transaction, SelectionKind.Run, conversationId), runs, emptyRuns);
        Execute(transaction, "DELETE FROM run_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in runEdges) WriteSelection(transaction, SelectionKind.Run, conversationId, edge);
        Execute(transaction, "PRAGMA defer_foreign_keys=ON");
        foreach (var id in removed) Execute(transaction, "DELETE FROM messages WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        EraseStaleSyncDetails(transaction, conversationId);
        foreach (var id in emptyRuns) Execute(transaction, "DELETE FROM runs WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        var survivingRuns = runs.Where(run => !emptyRuns.Contains(run.Id)).ToArray();
        var replacement = repaired.SingleOrDefault(edge => edge.ParentId == parentId)?.ChildId;
        if (replacement is not null) SelectRunAncestry(transaction, survivingRuns, messages.Single(row => row.Id == replacement).RunId);
        TouchTree(transaction, conversationId, at, true);
    }

    private void SelectRunAncestry(SqliteTransaction transaction, IReadOnlyList<StoredRun> rows, string id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            if (!seen.Add(id)) throw new InvalidDataException("Run ancestry is cyclic.");
            var run = rows.Single(value => value.Id == id);
            WriteSelection(transaction, SelectionKind.Run, run.ConversationId, new(run.ParentRunId, run.Id));
            if (run.ParentRunId is null) return;
            id = run.ParentRunId;
        }
    }

    public StoredConversation CreateForkGraphWithMedia(DurableGraphSnapshot expected, DurableGraphSnapshot fork,
        string mediaRoot, CancellationToken token = default)
    {
        using var media = new NativeArchiveMedia(mediaRoot, token);
        JsonObjectPayload Rewrite(JsonObjectPayload payload) => new(media.Rewrite(JsonNode.Parse(payload.Json)!.AsObject()).ToJsonString());
        var conversation = fork.Conversation;
        var clonedConversation = new StoredConversation(conversation.Id, conversation.Title, conversation.ModelId,
            conversation.LastUpdated, conversation.DataChangedAt, conversation.HasUnreadGeneration, Rewrite(conversation.Payload));
        var messages = fork.Messages.Select(row => new StoredMessage(row.Id, row.ConversationId, row.ParentId, row.RunId,
            row.RunSequence, row.Role, row.Status, row.Timestamp, row.ModelName, row.ConsumedAtPass, Rewrite(row.Payload))).ToArray();
        token.ThrowIfCancellationRequested();
        CreateForkGraph(expected, new DurableGraphSnapshot(clonedConversation, fork.Runs, messages, fork.MessageSelections, fork.RunSelections));
        media.Publish();
        return clonedConversation;
    }

    public void CreateForkGraph(DurableGraphSnapshot expected, DurableGraphSnapshot fork)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            string source = expected.Conversation.Id;
            if (ReadConversation(transaction, source) != expected.Conversation ||
                !ReadMessages(transaction, source).ToHashSet().SetEquals(expected.Messages) ||
                !ReadRuns(transaction, source).ToHashSet().SetEquals(expected.Runs) ||
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Message, source), expected.MessageSelections) ||
                !SelectionsEqual(ReadSelections(transaction, SelectionKind.Run, source), expected.RunSelections) ||
                expected.Runs.Any(run => run.IsLive))
                throw new InvalidOperationException("Fork source changed or is generating.");
            if (fork.Conversation.Id == source || fork.Runs.Any(run => run.ConversationId != fork.Conversation.Id || run.IsLive) ||
                fork.Messages.Any(row => row.ConversationId != fork.Conversation.Id))
                throw new ArgumentException("Fork graph must have fresh terminal ownership.", nameof(fork));
            InsertConversation(transaction, fork.Conversation);
            foreach (var run in fork.Runs) InsertRun(transaction, run);
            foreach (var row in fork.Messages) InsertMessage(transaction, row);
            foreach (var edge in fork.MessageSelections) WriteSelection(transaction, SelectionKind.Message, fork.Conversation.Id, edge);
            foreach (var edge in fork.RunSelections) WriteSelection(transaction, SelectionKind.Run, fork.Conversation.Id, edge);
            ValidateNativeGraph(transaction);
            CommitChange(transaction, fork.Conversation.Id);
        }
    }

    public IReadOnlySet<string> ReadGeneratingConversations()
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT DISTINCT conversation_id FROM runs WHERE active_slot=1");
            using var reader = command.ExecuteReader();
            var result = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    public string? ReadConversationModel(string id)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT model_id FROM conversations WHERE id=$id", ("$id", id));
            return command.ExecuteScalar() as string;
        }
    }

    // Only this field belongs to the composer. A branch, draft, title or pin may change
    // between displaying the picker and committing its selection.
    public void SetConversationModel(string id, string? expectedModel, string model, long at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            if (ReadConversation(transaction, id) is not { } current || current.ModelId != expectedModel)
                throw new InvalidOperationException("The conversation model changed. Select it again.");
            Execute(transaction, "UPDATE conversations SET model_id=$model,data_changed_at=max(data_changed_at,$at) WHERE id=$id",
                ("$model", model), ("$at", at), ("$id", id));
            CommitChange(transaction, id);
        }
    }

    // Drawer commands edit only the displayed field. A streaming checkpoint may have
    // committed new graph data after the menu opened.
    public bool TryUpdateTitle(string id, string expectedTitle, string title, long at, bool manual = true)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            if (!RecordLocalFields(transaction, id, title, null, manual)) return false;
            using var command = Command(transaction, """
                UPDATE conversations SET title=$title,data_changed_at=max(data_changed_at,$at)
                WHERE id=$id AND title=$expected AND id NOT IN sync_hidden
                """, ("$title", title), ("$at", at), ("$id", id), ("$expected", expectedTitle));
            if (command.ExecuteNonQuery() != 1) return false;
            CommitChange(transaction, id);
            return true;
        }
    }

    public bool TryTogglePin(string id, bool expected, long at)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            if (ReadConversation(transaction, id) is not { } current) return false;
            var payload = JsonNode.Parse(current.Payload.Json)!.AsObject();
            if ((payload["isPinned"]?.GetValue<bool>() ?? false) != expected) return false;
            if (!RecordLocalFields(transaction, id, null, !expected)) return false;
            payload["isPinned"] = !expected;
            Execute(transaction, "UPDATE conversations SET payload=$payload,data_changed_at=max(data_changed_at,$at) WHERE id=$id",
                ("$payload", payload.ToJsonString()), ("$at", at), ("$id", id));
            CommitChange(transaction, id);
            return true;
        }
    }

    public void RenameConversation(StoredConversation expected, string title, long at) =>
        ChangeConversation(expected, title, null, at);

    public void SetConversationPinned(StoredConversation expected, bool pinned, long at) =>
        ChangeConversation(expected, null, pinned, at);

    private void ChangeConversation(StoredConversation expected, string? title, bool? pinned, long at)
    {
        ArgumentNullException.ThrowIfNull(expected);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            if (ReadConversation(transaction, expected.Id) != expected || HasLiveRun(transaction, expected.Id))
                throw new InvalidOperationException("Conversation changed or is generating.");
            var payload = JsonNode.Parse(expected.Payload.Json)!.AsObject();
            if (!RecordLocalFields(transaction, expected.Id, title, pinned))
                throw new InvalidOperationException("Conversation unavailable.");
            if (pinned.HasValue) payload["isPinned"] = pinned.Value;
            Execute(transaction, "UPDATE conversations SET title=$title,payload=$payload,data_changed_at=$at WHERE id=$id",
                ("$title", title ?? expected.Title), ("$payload", payload.ToJsonString()), ("$at", at), ("$id", expected.Id));
            CommitChange(transaction, expected.Id);
        }
    }

    public bool HasSyncBinding(string id)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            return HasSyncBinding(transaction, id);
        }
    }

    private bool HasSyncBinding(Microsoft.Data.Sqlite.SqliteTransaction transaction, string id) =>
        ScalarLong(transaction, "SELECT count(*) FROM sync_roots WHERE conversation_id=$id", ("$id", id)) != 0;

    public bool DeleteConversation(StoredConversation expected) => DeleteConversation(expected, false);

    public bool DeleteConversation(StoredConversation expected, bool localOnly)
    {
        ArgumentNullException.ThrowIfNull(expected);
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var actual = ReadConversation(transaction, expected.Id);
            if (actual is null) return false;
            string? parent = AgentParent(actual);
            int depth = 0;
            while (parent != null)
            {
                if (++depth > 16 || HasSyncBinding(transaction, parent))
                    throw new InvalidOperationException("Manage sharing from the main conversation.");
                parent = AgentParent(ReadConversation(transaction, parent));
            }
            if (localOnly && HasSyncBinding(transaction, expected.Id))
                throw new InvalidOperationException("Sharing changed during confirmation.");
            if (actual != expected || HasLiveRun(transaction, expected.Id))
                throw new InvalidOperationException("Conversation changed or is generating.");
            return DeleteConversationTree(transaction, expected.Id);
        }
    }

    private bool DeleteConversationTree(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId)
    {
        var cleanup = StageConversationDeletion(transaction, conversationId);
        CommitChange(transaction, conversationId);
        cleanup();
        return true;
    }

    // Files and in-memory drafts are reclaimed only after the whole batch has committed.
    private Action StageConversationDeletion(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId)
    {
        Execute(transaction, "PRAGMA defer_foreign_keys=ON");
        var ids = SyncFamilyIds(transaction, conversationId).ToHashSet(StringComparer.Ordinal);
        var media = RemoveDrafts(transaction, ids);
        foreach (var id in ids)
        {
            if (HasLiveRun(transaction, id))
                throw new InvalidOperationException("Wait for subagents to finish before deleting the conversation.");
            CollectMedia(transaction, media, id);
            Execute(transaction, """
                DELETE FROM sync_states WHERE root IN (SELECT root FROM sync_roots WHERE conversation_id=$id)
                    AND json_extract(state,'$.deleted')=0
                """, ("$id", id));
            foreach (var table in new[] { "message_selections", "run_selections", "messages", "runs" })
                Execute(transaction, $"DELETE FROM {table} WHERE conversation_id=$id", ("$id", id));
            Execute(transaction, "DELETE FROM conversations WHERE id=$id", ("$id", id));
        }
        return () =>
        {
            foreach (string owner in draftEpochs.Keys)
                if (OwnedDraft(owner, ids)) draftEpochs.TryRemove(owner, out _);
            foreach (string id in ids) queuedMedia.Remove(id);
            ReclaimMedia(media);
        };
    }

    public void SetConversationSystemPrompt(StoredConversation expected, string? promptId, long at)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            if (ReadConversation(transaction, expected.Id) != expected || HasLiveRun(transaction, expected.Id))
                throw new InvalidOperationException("Conversation changed or is generating.");
            var payload = JsonNode.Parse(expected.Payload.Json)!.AsObject();
            payload["systemPromptId"] = promptId;
            Execute(transaction, "UPDATE conversations SET payload=$payload,data_changed_at=$at WHERE id=$id",
                ("$payload", payload.ToJsonString()), ("$at", at), ("$id", expected.Id));
            CommitChange(transaction, expected.Id);
        }
    }

    public void SetConversationGenerationParameters(string conversationId, GenerationParameters parameters, long at)
    {
        parameters.Validate();
        PatchConversationSettings(conversationId, parameters.ToJson(), at, true);
    }

    public JsonObject? ReadConversationSettings(string id)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            if (ReadConversation(transaction, id) is not { } chat) return null;
            return JsonNode.Parse(chat.Payload.Json)?["conversationSettings"] as JsonObject ?? new();
        }
    }

    // A prepared compound edit can be recalculated on a different settings
    // document. Refuse it before touching the model or other conversation fields.
    public bool PatchConversationSettings(string conversationId, JsonObject patch, long at, bool requireIdle = false,
        StoredConversation? expected = null, string? model = null, string? systemPromptId = null,
        GenerationParameters? expectedGeneration = null, JsonObject? expectedSettings = null)
    {
        lock (gate)
        {
            using var transaction = connection.BeginTransaction();
            var current = ReadConversation(transaction, conversationId) ?? throw new InvalidOperationException("Conversation no longer exists.");
            var edit = new ConversationSettingsEdit(patch, expected, model, systemPromptId, expectedGeneration, expectedSettings);
            if (!edit.TryPrepare(current, out var payload, out var settings)) return false;
            if ((requireIdle || systemPromptId != null) && HasLiveRun(transaction, conversationId))
                throw new InvalidOperationException("Wait for generation to finish before changing parameters.");
            var document = edit.Apply(payload, settings);
            if (model == null)
                Execute(transaction, "UPDATE conversations SET payload=$payload,data_changed_at=max(data_changed_at,$at) WHERE id=$id",
                    ("$payload", document), ("$at", at), ("$id", conversationId));
            else
                Execute(transaction, """
                    UPDATE conversations SET model_id=$model,payload=$payload,data_changed_at=max(data_changed_at,$at)
                    WHERE id=$id
                    """, ("$model", model), ("$payload", document), ("$at", at), ("$id", conversationId));
            CommitChange(transaction, conversationId);
            return true;
        }
    }
}
