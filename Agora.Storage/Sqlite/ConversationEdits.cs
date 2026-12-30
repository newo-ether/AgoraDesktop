using System.Text.Json.Nodes;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

internal sealed class ConversationEdits(ConversationWriter session, SyncMetadataRows metadata)
{
    internal IReadOnlySet<string> ReadGeneratingConversations()
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT DISTINCT conversation_id FROM runs WHERE active_slot=1");
            using var reader = command.ExecuteReader();
            var result = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read()) result.Add(reader.GetString(0));
            return result;
        }
    }

    internal string? ReadConversationModel(string id)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
            using var command = Command(transaction, "SELECT model_id FROM conversations WHERE id=$id", ("$id", id));
            return command.ExecuteScalar() as string;
        }
    }

    // Only this field belongs to the composer. A branch, draft, title or pin may change
    // between displaying the picker and committing its selection.
    internal void SetConversationModel(string id, string? expectedModel, string model, long at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            if (ReadConversation(transaction, id) is not { } current || current.ModelId != expectedModel)
                throw new InvalidOperationException("The conversation model changed. Select it again.");
            Execute(transaction, "UPDATE conversations SET model_id=$model,data_changed_at=max(data_changed_at,$at) WHERE id=$id",
                ("$model", model), ("$at", at), ("$id", id));
            session.CommitChange(transaction, id);
        }
    }

    // Drawer commands edit only the displayed field. A streaming checkpoint may have
    // committed new graph data after the menu opened.
    internal bool TryUpdateTitle(string id, string expectedTitle, string title, long at, bool manual = true)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            if (!metadata.RecordLocalFields(transaction, id, title, null, manual)) return false;
            using var command = Command(transaction, """
                UPDATE conversations SET title=$title,data_changed_at=max(data_changed_at,$at)
                WHERE id=$id AND title=$expected AND id NOT IN sync_hidden
                """, ("$title", title), ("$at", at), ("$id", id), ("$expected", expectedTitle));
            if (command.ExecuteNonQuery() != 1) return false;
            session.CommitChange(transaction, id);
            return true;
        }
    }

    internal bool TryTogglePin(string id, bool expected, long at)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            if (ReadConversation(transaction, id) is not { } current) return false;
            var payload = JsonNode.Parse(current.Payload.Json)!.AsObject();
            if ((payload["isPinned"]?.GetValue<bool>() ?? false) != expected) return false;
            if (!metadata.RecordLocalFields(transaction, id, null, !expected)) return false;
            payload["isPinned"] = !expected;
            Execute(transaction, "UPDATE conversations SET payload=$payload,data_changed_at=max(data_changed_at,$at) WHERE id=$id",
                ("$payload", payload.ToJsonString()), ("$at", at), ("$id", id));
            session.CommitChange(transaction, id);
            return true;
        }
    }

    internal void RenameConversation(StoredConversation expected, string title, long at) =>
        ChangeConversation(expected, title, null, at);

    internal void SetConversationPinned(StoredConversation expected, bool pinned, long at) =>
        ChangeConversation(expected, null, pinned, at);

    private void ChangeConversation(StoredConversation expected, string? title, bool? pinned, long at)
    {
        ArgumentNullException.ThrowIfNull(expected);
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            if (ReadConversation(transaction, expected.Id) != expected || HasLiveRun(transaction, expected.Id))
                throw new InvalidOperationException("Conversation changed or is generating.");
            var payload = JsonNode.Parse(expected.Payload.Json)!.AsObject();
            if (!metadata.RecordLocalFields(transaction, expected.Id, title, pinned))
                throw new InvalidOperationException("Conversation unavailable.");
            if (pinned.HasValue) payload["isPinned"] = pinned.Value;
            Execute(transaction, "UPDATE conversations SET title=$title,payload=$payload,data_changed_at=$at WHERE id=$id",
                ("$title", title ?? expected.Title), ("$payload", payload.ToJsonString()), ("$at", at), ("$id", expected.Id));
            session.CommitChange(transaction, expected.Id);
        }
    }

    internal bool HasSyncBinding(string id)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
            return ConversationRows.HasSyncBinding(transaction, id);
        }
    }

    internal void SetConversationSystemPrompt(StoredConversation expected, string? promptId, long at)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
            if (ReadConversation(transaction, expected.Id) != expected || HasLiveRun(transaction, expected.Id))
                throw new InvalidOperationException("Conversation changed or is generating.");
            var payload = JsonNode.Parse(expected.Payload.Json)!.AsObject();
            payload["systemPromptId"] = promptId;
            Execute(transaction, "UPDATE conversations SET payload=$payload,data_changed_at=$at WHERE id=$id",
                ("$payload", payload.ToJsonString()), ("$at", at), ("$id", expected.Id));
            session.CommitChange(transaction, expected.Id);
        }
    }

    internal void SetConversationGenerationParameters(string conversationId, GenerationParameters parameters, long at)
    {
        parameters.Validate();
        PatchConversationSettings(conversationId, parameters.ToJson(), at, true);
    }

    internal JsonObject? ReadConversationSettings(string id)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction(deferred: true);
            if (ReadConversation(transaction, id) is not { } chat) return null;
            return JsonNode.Parse(chat.Payload.Json)?["conversationSettings"] as JsonObject ?? new();
        }
    }

    // A prepared compound edit can be recalculated on a different settings
    // document. Refuse it before touching the model or other conversation fields.
    internal bool PatchConversationSettings(string conversationId, JsonObject patch, long at, bool requireIdle = false,
        StoredConversation? expected = null, string? model = null, string? systemPromptId = null,
        GenerationParameters? expectedGeneration = null, JsonObject? expectedSettings = null)
    {
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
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
            session.CommitChange(transaction, conversationId);
            return true;
        }
    }
}
