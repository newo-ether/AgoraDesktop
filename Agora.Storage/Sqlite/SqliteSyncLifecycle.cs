using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using static Agora.Storage.AgentRows;
using static Agora.Storage.BranchMutations;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.MediaPaths;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncFamilyRows;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncMetadata;
using static Agora.Storage.SyncRootRows;

namespace Agora.Storage;

internal sealed class SyncLifecycle(
    ConversationWriter session,
    ConversationDeletion deletion,
    MediaRetention retention,
    SyncMetadataRows metadata,
    SyncTreeCopies copies)
{
    internal void SetSyncPaused(string pair, string id, bool paused)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            if (item.State.Deleted > 0 || item.Eviction != 0)
                throw new InvalidOperationException("Unavailable sync relationship.");
            metadata.SaveState(tx, item.State);
            Execute(tx, "UPDATE sync_states SET paused=$paused WHERE root=$r", ("$paused", paused), ("$r", item.State.Root));
            session.CommitChange(tx, id);
        }
    }

    internal void EvictSync(string pair, string id, long expectedDataChangedAt)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            var chat = ReadConversation(tx, id);
            if (chat == null || item.Paused || chat.DataChangedAt != expectedDataChangedAt || HasLiveRun(tx, id))
                throw new InvalidOperationException("Conversation changed during removal.");
            deletion.RequireIdleSync(tx, id, guardDraft: true);
            var media = new HashSet<string>(MediaComparer);
            MediaRetention.CollectMedia(tx, media, id);
            var cleanup = AgentIds(tx, id).Select(child => deletion.StageConversationDeletion(tx, child)).ToArray();
            Execute(tx, "DELETE FROM sync_members WHERE root=$r", ("$r", item.State.Root));
            metadata.SaveState(tx, item.State);
            Execute(tx, "UPDATE sync_states SET eviction=1 WHERE root=$r", ("$r", item.State.Root));
            Execute(tx, "PRAGMA defer_foreign_keys=ON");
            foreach (var table in new[] { "message_selections", "run_selections", "messages", "runs", "sync_nodes" })
                Execute(tx, $"DELETE FROM {table} WHERE conversation_id=$c", ("$c", id));
            Execute(tx, "UPDATE conversations SET payload=CASE WHEN json_extract(payload,'$.isPinned') THEN '{\"isPinned\":true}' ELSE '{}' END,unread=0 WHERE id=$c",
                ("$c", id));
            session.CommitChange(tx, id);
            foreach (var finish in cleanup) finish();
            retention.ReclaimMedia(media);
        }
    }

    internal void ReopenSync(string pair, string id)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            if (item.State.Deleted > 0 || item.Eviction != 1) throw new InvalidOperationException("Nothing to reopen.");
            Execute(tx, "UPDATE sync_states SET eviction=2 WHERE root=$r", ("$r", item.State.Root));
            session.CommitChange(tx, id);
        }
    }

    internal string[] ReopeningSyncRoots(string pair)
    {
        CheckSyncId(pair);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, """
                SELECT root FROM sync_states JOIN sync_roots USING(root)
                WHERE pair=$p AND eviction=2 AND conversation_id IS NOT NULL ORDER BY root
                """, ("$p", pair));
            using var reader = cmd.ExecuteReader();
            var ids = new List<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids.ToArray();
        }
    }

    internal void TrashSync(string pair, string id)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            deletion.RequireIdleSync(tx, id, guardDraft: true);
            if (item.State.Deleted > 0 || item.Eviction != 0 || item.Empty)
                throw new InvalidOperationException("No shared history to delete.");
            var map = ReadBindings(tx, item.State.Root);
            var seen = SyncFamilyIds(tx, id).SelectMany(owner => ReadMessages(tx, owner))
                .Select(m => map.GetValueOrDefault((1, m.Id))?.Portable).OfType<string>()
                .Concat(PlanWitnesses(tx, item.State.Root)).Distinct().Order(StringComparer.Ordinal).Take(8192).ToArray();
            metadata.SaveState(tx, new(item.State.Root, null, null, metadata.SyncNow, false, seen, []));
            Execute(tx, "UPDATE sync_states SET paused=0 WHERE root=$r", ("$r", item.State.Root));
            session.CommitChange(tx, id);
        }
    }

    internal void EmptySyncTrash(string pair, IReadOnlyList<SyncItem> items)
    {
        if (items.Count == 0) return;
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var cleanup = new List<Action>();
            foreach (var item in items)
            {
                var state = OwnedSync(tx, pair, item.Id).State;
                if (item.Recovery || item.Purged || item.Deleted <= 0 || state.Purged ||
                    state.Root != item.Root || state.Deleted != item.Deleted)
                    throw new InvalidOperationException("Shared Trash changed.");
                deletion.RequireIdleSync(tx, item.Id, guardDraft: true);
                metadata.SaveState(tx, state with { Purged = true });
                cleanup.Add(deletion.StageConversationDeletion(tx, item.Id));
            }
            session.CommitChange(tx, "");
            foreach (var finish in cleanup) finish();
        }
    }

    internal void PurgeSync(string pair, string id)
    {
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            if (item.State.Deleted == 0) throw new InvalidOperationException("Not in shared trash.");
            Purge(tx, id, item.State);
        }
    }

    private void Purge(SqliteTransaction tx, string id, SyncState state)
    {
        deletion.RequireIdleSync(tx, id, guardDraft: true);
        metadata.SaveState(tx, state with { Purged = true });
        deletion.DeleteConversationTree(tx, id);
    }

    private const long Checkpoint = 3_600_000;

    internal void ExpireSyncTrash(string pair)
    {
        CheckSyncId(pair);
        lock (session.Gate)
        {
            var due = new List<string>();
            using (var tx = session.Connection.BeginTransaction(deferred: true))
            using (var cmd = Command(tx, """
                SELECT root FROM sync_roots JOIN sync_states USING(root)
                LEFT JOIN sync_trash_clock USING(root)
                WHERE pair=$p AND json_extract(state,'$.deleted')>0 AND json_extract(state,'$.purged')=0
                AND (ticks IS NULL OR (elapsed<$duration AND ($ticks<ticks OR
                    $ticks-ticks>=min($interval,$duration-elapsed))) OR
                    (elapsed=$duration AND json_extract(state,'$.deleted')<=$cutoff))
                """, ("$p", pair), ("$cutoff", metadata.SyncNow - TrashDuration), ("$duration", TrashDuration),
                ("$ticks", metadata.SyncTicks), ("$interval", Checkpoint)))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) due.Add(reader.GetString(0));
            foreach (var root in due)
            {
                using var tx = session.Connection.BeginTransaction();
                var entry = LookupSync(tx, pair, root);
                if (entry == null || entry.State.Deleted == 0 || entry.State.Purged) continue;
                if (!metadata.TrashDue(tx, entry.State))
                {
                    tx.Commit();
                    continue;
                }
                if (entry.Id is { } id)
                {
                    try { Purge(tx, id, entry.State); }
                    catch (ConversationDeletion.SyncBusyException) { /* A later pass retries only this blocked root. */ }
                }
                else
                {
                    metadata.SaveState(tx, entry.State with { Purged = true });
                    tx.Commit();
                }
            }
        }
    }

    // Called after authentication. Unknown active roots cannot reserve membership
    // with metadata alone. A deletion, conversely, must precede any stale snapshot.
    internal bool ApplySyncState(string pair, string root, string json)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        var remote = ParseState(root, json);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            var local = LookupSync(tx, pair, root);
            if (remote.Deleted > metadata.SyncNow + 86_400_000 && remote.Deleted != local?.State.Deleted)
                throw new InvalidDataException("Future sync deletion.");
            if (local == null)
            {
                if (remote.Deleted == 0) throw new InvalidOperationException("History not received yet.");
                Execute(tx, "INSERT OR IGNORE INTO sync_roots(root,pair) VALUES($r,$p)", ("$r", root), ("$p", pair));
                metadata.SaveState(tx, remote);
                tx.Commit();
                return false;
            }
            if (local.Paused || local.Eviction == 1 && remote.Deleted == 0)
                throw new InvalidOperationException("Sync suspended on this device.");
            var next = MergeState(local.State, remote);
            if (EncodeState(next) == EncodeState(local.State)) return false;
            metadata.SaveState(tx, next);
            if (local.Id is not { } id)
            {
                tx.Commit();
                return false;
            }
            if (next.Deleted > 0)
            {
                deletion.RequireIdleSync(tx, id, guardDraft: true);
                Execute(tx, "UPDATE sync_states SET eviction=0,empty=0 WHERE root=$r", ("$r", root));
                if (local.State.Deleted == 0)
                {
                    var bindings = ReadBindings(tx, root);
                    var known = MatchingMessages(bindings, next.Seen);
                    var members = ReadMembers(tx, root);
                    var seen = next.Seen.ToHashSet(StringComparer.Ordinal);
                    if (PlanWitnesses(tx, root).Any(key => !seen.Contains(key)) ||
                        SyncFamilyIds(tx, id).Skip(1).Any(child => !members.ContainsKey(child) ||
                            ReadMessages(tx, child).Any(m => !known.Contains(m.Id))))
                    {
                        string copy = copies.CloneSharedTree(tx, id);
                        Execute(tx, "INSERT INTO sync_recovery(root,conversation_id) VALUES($r,$c)", ("$r", root), ("$c", copy));
                    }
                    else copies.PreserveUnseen(tx, root, id, ReadMessages(tx, id), bindings, known);
                }
                if (next.Purged || local.Eviction != 0 || local.Empty)
                {
                    if (!next.Purged) deletion.DeleteConversationTree(tx, id);
                    else Purge(tx, id, next);
                }
                else session.CommitChange(tx, id);
                return true;
            }

            var media = new HashSet<string>(MediaComparer);
            if (next.Removed.Length != local.State.Removed.Length)
                RemovePeerBranches(tx, id, next, media);
            if (next.Title!.Value != local.State.Title!.Value || next.Pin!.Value != local.State.Pin!.Value)
            {
                var chat = ReadConversation(tx, id, true)!;
                var payload = JsonNode.Parse(chat.Payload.Json)!.AsObject();
                payload["isPinned"] = next.Pin!.Value;
                Execute(tx, """
                    UPDATE conversations SET title=$title,payload=$payload,data_changed_at=max(data_changed_at,$now)
                    WHERE id=$id
                    """, ("$title", next.Title!.Value), ("$payload", payload.ToJsonString()), ("$now", metadata.SyncNow), ("$id", id));
            }
            session.CommitChange(tx, id);
            retention.ReclaimMedia(media);
            return true;
        }
    }

    private void RemovePeerBranches(SqliteTransaction tx, string id, SyncState state, HashSet<string> media)
    {
        var bindings = ReadBindings(tx, state.Root);
        var explicitIds = MatchingMessages(bindings, state.Removed);
        if (explicitIds.Count == 0) return;
        var messages = ReadMessages(tx, id);
        var children = messages.ToLookup(row => row.ParentId);
        var removed = messages.Where(m => explicitIds.Contains(m.Id)).Select(m => m.Id).ToHashSet();
        if (removed.Count == 0) return;
        deletion.RequireIdleSync(tx, id);
        var pending = new Queue<string>(removed);
        while (pending.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (removed.Add(child.Id)) pending.Enqueue(child.Id);
        copies.PreserveUnseen(tx, state.Root, id, messages, bindings, explicitIds, removed);
        var ancestor = messages.First(m => removed.Contains(m.Id) && !removed.Contains(m.ParentId ?? "")).ParentId;
        RemoveBranches(tx, id, messages, ReadRuns(tx, id), removed, ancestor, metadata.SyncNow, media);
        if (removed.Count == messages.Count)
            Execute(tx, "UPDATE sync_states SET empty=1 WHERE root=$r", ("$r", state.Root));
    }

    internal string SaveSyncCopy(string pair, string id) => CopySyncGraph(pair, id, restore: false);

    internal string RestoreSync(string pair, string id) => CopySyncGraph(pair, id, restore: true);

    private string CopySyncGraph(string pair, string id, bool restore)
    {
        CheckSyncId(pair);
        lock (session.Gate)
        {
            using var tx = session.Connection.BeginTransaction();
            bool recovery = ScalarLong(tx, """
                SELECT count(*) FROM sync_recovery rec JOIN sync_roots r USING(root)
                WHERE rec.conversation_id=$id AND r.pair=$p
                """, ("$id", id), ("$p", pair)) == 1;
            deletion.RequireIdleSync(tx, id);
            if (recovery)
            {
                if (restore) throw new InvalidOperationException("A recovery can only be saved locally.");
                // This private record already has fresh IDs. Reveal it once,
                // without creating a second copy or granting synchronization.
                Execute(tx, "DELETE FROM sync_recovery WHERE conversation_id=$c", ("$c", id));
                session.CommitChange(tx, id);
                return id;
            }
            var entry = OwnedSync(tx, pair, id);
            var deleted = entry.State.Deleted;
            if (entry.Eviction != 0 || entry.Empty || entry.State.Purged ||
                (restore ? deleted == 0 || metadata.TrashDue(tx, entry.State) : deleted != 0))
                throw new InvalidOperationException("This conversation cannot be copied.");
            string copy = copies.CloneSharedTree(tx, id);
            if (restore) metadata.GrantNewSync(tx, pair, copy);
            session.CommitChange(tx, copy);
            return copy;
        }
    }
}
