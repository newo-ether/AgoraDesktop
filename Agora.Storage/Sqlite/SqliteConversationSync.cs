using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using SyncUnavailableException = Agora.Storage.SqliteConversationStore.SyncUnavailableException;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncRootRows;

namespace Agora.Storage;

public sealed class SyncRetentionException() : InvalidOperationException("Save recovered work and resolve shared trash first.");

internal sealed class SyncSharing(
    ConversationWriter session,
    SyncMetadataRows metadata,
    SyncLifecycle lifecycle,
    ConversationDeletion deletion,
    SyncCapture capture)
{
    // A sync root names one explicit grant to one pair. Nulling its owner permanently
    // retires the incarnation, including when an archive replaces the local graph.
    internal IReadOnlyDictionary<string, string> SharedSync(string pair) => ListSharedSync(pair, false);

    internal IReadOnlyDictionary<string, string> FullSync(string pair) => ListSharedSync(pair, true);

    private IReadOnlyDictionary<string, string> ListSharedSync(string pair, bool fullOnly)
    {
        CheckSyncId(pair);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            var grants = ReadGrants(tx, pair, fullOnly);
            tx.Commit();
            return grants;
        }
    }

    private Dictionary<string, string> ReadGrants(SqliteTransaction tx, string pair, bool fullOnly = false)
    {
        using var cmd = Command(tx, """
            SELECT conversation_id,root FROM sync_roots LEFT JOIN sync_states USING(root)
            WHERE pair=$pair AND conversation_id IS NOT NULL
            AND ifnull(eviction,0)=0 AND ifnull(empty,0)=0 AND ifnull(json_extract(state,'$.deleted'),0)=0
            AND ($full=0 OR ifnull(paused,0)=0)
            AND ($full=0 OR root IN (SELECT root FROM sync_full)) ORDER BY root
            """, ("$pair", pair), ("$full", fullOnly));
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    // Revalidate the exact binding before serving an offer, a tree or a file chunk.
    internal string? SyncConversationId(string pair, string root)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            if (!CanSyncRoot(tx, pair, root)) return null;
            using var cmd = Command(tx, "SELECT conversation_id FROM sync_roots WHERE root=$root AND pair=$pair",
                ("$root", root), ("$pair", pair));
            return cmd.ExecuteScalar() as string;
        }
    }

    internal void IncludeSharedHistory(string pair)
    {
        CheckSyncId(pair);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            Execute(tx, """
                INSERT OR IGNORE INTO sync_full(root)
                SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id IS NOT NULL
                """, ("$pair", pair));
            tx.Commit();
        }
    }

    internal string ShareSync(string pair, string conversationId, bool full = true)
    {
        CheckSyncId(pair);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var media = capture.PrepareSyncMedia(pair, null, conversationId, full);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            if (ReadConversation(tx, conversationId) is null)
                throw new InvalidOperationException("Conversation no longer exists.");
            if (!ReadGrants(tx, pair).TryGetValue(conversationId, out string? root))
            {
                var prior = full ? Detached(tx, conversationId).SingleOrDefault() : default;
                root = prior.Root == null ? FreshSyncId() : NextGrant(tx, pair, prior.Root);
                metadata.GrantSync(tx, pair, root, conversationId);
                if (prior.Root != null) MoveBindings(tx, prior.Root, root);
            }
            if (full) Execute(tx, "INSERT OR IGNORE INTO sync_full(root) VALUES($r)", ("$r", root));
            capture.CaptureSync(tx, root, conversationId, media);
            tx.Commit();
            return root;
        }
    }

    internal void UnshareSync(string pair, string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        RetireSync(pair, conversationId);
    }

    internal void ForgetSync(string pair, bool clearLocalTrash = false)
    {
        lifecycle.ExpireSyncTrash(pair);
        RetireSync(pair, null, clearLocalTrash);
    }

    // Only after explicit Forget on an unreadable single-pair profile. Keep the original
    // local graphs (including attachments), but never let the old roots accept history.
    internal void ForgetLostSyncIdentity()
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            Execute(tx, """
                DELETE FROM conversations WHERE id IN (
                    SELECT conversation_id FROM sync_roots JOIN sync_states USING(root)
                    WHERE eviction<>0 OR empty=1)
                AND NOT EXISTS(SELECT 1 FROM messages WHERE conversation_id=conversations.id)
                AND NOT EXISTS(SELECT 1 FROM runs WHERE conversation_id=conversations.id)
                """);
            Execute(tx, "DELETE FROM sync_recovery");
            Execute(tx, "DELETE FROM sync_states");
            Execute(tx, "DELETE FROM sync_nodes");
            Execute(tx, "DELETE FROM sync_members");
            Execute(tx, "UPDATE sync_roots SET conversation_id=NULL WHERE conversation_id IS NOT NULL");
            tx.Commit();
        }
    }

    private void RetireSync(string pair, string? conversationId, bool clearLocalTrash = false)
    {
        CheckSyncId(pair);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var cleanup = new List<Action>();
            if (conversationId == null)
            {
                if (clearLocalTrash)
                {
                    var trash = new List<string>();
                    using (var command = Command(tx, """
                        SELECT conversation_id FROM sync_roots JOIN sync_states USING(root)
                        WHERE pair=$p AND conversation_id IS NOT NULL AND json_extract(state,'$.deleted')>0
                        """, ("$p", pair)))
                    using (var reader = command.ExecuteReader())
                        while (reader.Read()) trash.Add(reader.GetString(0));
                    foreach (var id in trash)
                    {
                        deletion.RequireIdleSync(tx, id, guardDraft: true);
                        cleanup.Add(deletion.StageConversationDeletion(tx, id));
                    }
                    // Release recovered conversations as ordinary local copies.
                    Execute(tx, "DELETE FROM sync_recovery WHERE root IN (SELECT root FROM sync_roots WHERE pair=$p)",
                        ("$p", pair));
                }
                if (ScalarLong(tx, """
                    SELECT EXISTS(SELECT 1 FROM sync_recovery JOIN sync_roots USING(root) WHERE pair=$p)
                        OR EXISTS(SELECT 1 FROM sync_roots JOIN sync_states USING(root) WHERE pair=$p
                            AND conversation_id IS NOT NULL AND json_extract(state,'$.deleted')>0)
                    """, ("$p", pair)) != 0)
                    throw new SyncRetentionException();
                // Remove empty placeholders before retiring their grant. This
                // must not reveal an evicted or empty chat in the local Drawer.
                Execute(tx, """
                    DELETE FROM conversations WHERE id IN (
                        SELECT conversation_id FROM sync_roots JOIN sync_states USING(root)
                        WHERE pair=$p AND (eviction<>0 OR empty=1))
                    AND NOT EXISTS(SELECT 1 FROM messages WHERE conversation_id=conversations.id)
                    AND NOT EXISTS(SELECT 1 FROM runs WHERE conversation_id=conversations.id)
                    """, ("$p", pair));
                Execute(tx, """
                    DELETE FROM sync_states WHERE root IN (SELECT root FROM sync_roots WHERE pair=$p)
                    """, ("$p", pair));
            }
            else
            {
                if (ScalarLong(tx, "SELECT count(*) FROM sync_hidden WHERE conversation_id=$id", ("$id", conversationId)) != 0)
                    throw new InvalidOperationException("This conversation is no longer available.");
                Execute(tx, "DELETE FROM sync_states WHERE root IN (SELECT root FROM sync_roots WHERE pair=$p AND conversation_id=$id)",
                    ("$p", pair), ("$id", conversationId));
            }
            Execute(tx, """
                INSERT OR IGNORE INTO sync_members(root,member,conversation_id,plan)
                SELECT root,root,conversation_id,$empty FROM sync_roots JOIN sync_full USING(root)
                WHERE pair=$p AND conversation_id IS NOT NULL AND conversation_id NOT IN sync_hidden
                    AND ($id IS NULL OR conversation_id=$id)
                """, ("$empty", SyncPlan.Empty.Encode()), ("$p", pair), ("$id", conversationId));
            Execute(tx, """
                DELETE FROM sync_nodes WHERE root NOT IN (SELECT root FROM sync_members WHERE root=member) AND root IN (
                    SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id IS NOT NULL
                    AND conversation_id NOT IN sync_hidden
                    AND ($id IS NULL OR conversation_id=$id))
                """, ("$pair", pair), ("$id", conversationId));
            Execute(tx, """
                UPDATE sync_roots SET conversation_id=NULL WHERE pair=$pair AND conversation_id IS NOT NULL
                    AND conversation_id NOT IN sync_hidden
                    AND ($id IS NULL OR conversation_id=$id)
                """, ("$pair", pair), ("$id", conversationId));
            Execute(tx, """
                DELETE FROM sync_members WHERE root IN (SELECT root FROM sync_roots WHERE conversation_id IS NULL)
                AND root NOT IN (SELECT root FROM sync_members WHERE root=member)
                """);
            tx.Commit();
            foreach (var finish in cleanup) finish();
        }
    }

    // The full graph is the durable source of pending additions. The portable
    // identities are committed before the caller can sign or send a snapshot.
    internal IReadOnlyList<SyncChat> ExportSync(string pair)
    {
        var snapshots = new List<SyncChat>();
        foreach (var root in SharedSync(pair).Values)
            if (ExportSyncRoot(pair, root) is { } chat) snapshots.Add(chat);
        return snapshots;
    }

    internal SyncChat? ExportSyncRoot(string pair, string root) => ExportSyncRoot(pair, root, null);

    internal SyncChat? ExportSyncRoot(string pair, string root, Action<string>? failure, bool allowPendingMedia = false)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        try
        {
            var media = capture.PrepareSyncMedia(pair, root, null, allowPendingMedia: allowPendingMedia);
            lock (session.Gate)
            {
                using var tx = session.Connection.BeginTransaction();
                if (!CanSyncRoot(tx, pair, root)) return null;
                using var cmd = Command(tx, "SELECT conversation_id FROM sync_roots WHERE root=$root AND pair=$pair",
                    ("$root", root), ("$pair", pair));
                if (cmd.ExecuteScalar() is not string id) return null;
                var chat = capture.CaptureSync(tx, root, id, media);
                tx.Commit();
                return chat;
            }
        }
        catch (Exception error) when (error is SyncUnavailableException or JsonException or
            InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Never expose filenames or input payloads through a UI diagnostic.
            failure?.Invoke(error switch
            {
                SyncUnavailableException unavailable => unavailable.Code,
                IOException or UnauthorizedAccessException => "media",
                InvalidDataException { Message: "Missing, invalid or unavailable sync attachment." } => "media",
                _ => "unsupported"
            });
            return null;
        }
    }
}
