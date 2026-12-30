using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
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
