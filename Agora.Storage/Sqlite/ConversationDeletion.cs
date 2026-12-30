using Microsoft.Data.Sqlite;
using static Agora.Storage.AgentRows;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.StoredPayloadFields;
using static Agora.Storage.SyncFamilyRows;

namespace Agora.Storage;

// Collect cleanup work in the caller’s transaction. Apply in-memory and file changes only after commit.
internal sealed class ConversationDeletion(
    ConversationWriter session,
    DraftTransactions drafts,
    MediaRetention retention)
{
    internal bool DeleteConversation(StoredConversation expected) => DeleteConversation(expected, false);

    internal bool DeleteConversation(StoredConversation expected, bool localOnly)
    {
        ArgumentNullException.ThrowIfNull(expected);
        lock (session.Gate)
        {
            using var transaction = session.Connection.BeginTransaction();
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

    internal bool DeleteConversationTree(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId)
    {
        var cleanup = StageConversationDeletion(transaction, conversationId);
        session.CommitChange(transaction, conversationId);
        cleanup();
        return true;
    }

    // Files and in-memory drafts are reclaimed only after the whole batch has committed.
    internal Action StageConversationDeletion(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId)
    {
        Execute(transaction, "PRAGMA defer_foreign_keys=ON");
        var ids = SyncFamilyIds(transaction, conversationId).ToHashSet(StringComparer.Ordinal);
        var media = retention.RemoveDrafts(transaction, ids);
        foreach (var id in ids)
        {
            if (HasLiveRun(transaction, id))
                throw new InvalidOperationException("Wait for subagents to finish before deleting the conversation.");
            MediaRetention.CollectMedia(transaction, media, id);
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
            drafts.ForgetEpochs(ids);
            foreach (string id in ids) retention.ForgetQueue(id);
            retention.ReclaimMedia(media);
        };
    }

    internal sealed class SyncBusyException(string reason) : InvalidOperationException(reason);

    internal void RequireIdleSync(SqliteTransaction tx, string id, bool guardDraft = false)
    {
        var ids = SyncFamilyIds(tx, id).ToHashSet();
        if (ids.Any(owner => retention.HasQueuedInput(owner) || HasLiveRun(tx, owner)) ||
            ScalarLong(tx, """
                SELECT EXISTS(SELECT 1 FROM automation_state AS a, json_each(a.payload,'$.Loops') AS l
                    WHERE json_extract(l.value,'$.ConversationId')=$id AND json_extract(l.value,'$.Active')=1)
                OR EXISTS(SELECT 1 FROM automation_state AS a, json_each(a.payload,'$.History') AS h
                    WHERE json_extract(h.value,'$.ConversationId')=$id AND json_extract(h.value,'$.Status')='claimed')
                """, ("$id", id)) != 0)
            throw new SyncBusyException("Wait for generation or automation to finish.");
        if (!guardDraft) return;
        foreach (var child in ids.Where(x => x != id))
        {
            var data = ReadConversation(tx, child)!.Payload.Element;
            if (StringField(data, "subagentResultId") != StringField(data, "subagentDeliveredResultId"))
                throw new SyncBusyException("Receive pending subagent results first.");
        }
        using var lookup = Command(tx, """
            SELECT owner FROM composer_drafts WHERE length(json_extract(payload,'$.Text'))>0
                OR json_array_length(payload,'$.Attachments')>0
            """);
        using var reader = lookup.ExecuteReader();
        while (reader.Read())
            if (DraftTransactions.OwnedDraft(reader.GetString(0), ids)) throw new SyncBusyException("Save the draft first.");
    }
}
