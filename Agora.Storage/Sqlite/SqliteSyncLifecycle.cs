using static Agora.Storage.StoredPayloadFields;
using static Agora.Storage.SyncMetadata;
using static Agora.Storage.SyncHistoryPolicy;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public void SetSyncPaused(string pair, string id, bool paused)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            if (item.State.Deleted > 0 || item.Eviction != 0)
                throw new InvalidOperationException("Unavailable sync relationship.");
            SaveState(tx, item.State);
            Execute(tx, "UPDATE sync_states SET paused=$paused WHERE root=$r", ("$paused", paused), ("$r", item.State.Root));
            CommitChange(tx, id);
        }
    }

    private sealed class SyncBusyException(string reason) : InvalidOperationException(reason);

    private void RequireIdleSync(SqliteTransaction tx, string id, bool guardDraft = false)
    {
        var ids = SyncFamilyIds(tx, id).ToHashSet();
        if (ids.Any(owner => queuedMedia.ContainsKey(owner) || HasLiveRun(tx, owner)) ||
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
            if (OwnedDraft(reader.GetString(0), ids)) throw new SyncBusyException("Save the draft first.");
    }

    public void EvictSync(string pair, string id, long expectedDataChangedAt)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            var chat = ReadConversation(tx, id);
            if (chat == null || item.Paused || chat.DataChangedAt != expectedDataChangedAt || HasLiveRun(tx, id))
                throw new InvalidOperationException("Conversation changed during removal.");
            RequireIdleSync(tx, id, guardDraft: true);
            var media = new HashSet<string>(MediaComparer);
            CollectMedia(tx, media, id);
            var cleanup = AgentIds(tx, id).Select(child => StageConversationDeletion(tx, child)).ToArray();
            Execute(tx, "DELETE FROM sync_members WHERE root=$r", ("$r", item.State.Root));
            SaveState(tx, item.State);
            Execute(tx, "UPDATE sync_states SET eviction=1 WHERE root=$r", ("$r", item.State.Root));
            Execute(tx, "PRAGMA defer_foreign_keys=ON");
            foreach (var table in new[] { "message_selections", "run_selections", "messages", "runs", "sync_nodes" })
                Execute(tx, $"DELETE FROM {table} WHERE conversation_id=$c", ("$c", id));
            Execute(tx, "UPDATE conversations SET payload=CASE WHEN json_extract(payload,'$.isPinned') THEN '{\"isPinned\":true}' ELSE '{}' END,unread=0 WHERE id=$c",
                ("$c", id));
            CommitChange(tx, id);
            foreach (var finish in cleanup) finish();
            ReclaimMedia(media);
        }
    }

    public void ReopenSync(string pair, string id)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            if (item.State.Deleted > 0 || item.Eviction != 1) throw new InvalidOperationException("Nothing to reopen.");
            Execute(tx, "UPDATE sync_states SET eviction=2 WHERE root=$r", ("$r", item.State.Root));
            CommitChange(tx, id);
        }
    }

    public string[] ReopeningSyncRoots(string pair)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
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

    public void TrashSync(string pair, string id)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            RequireIdleSync(tx, id, guardDraft: true);
            if (item.State.Deleted > 0 || item.Eviction != 0 || item.Empty)
                throw new InvalidOperationException("No shared history to delete.");
            var map = ReadBindings(tx, item.State.Root);
            var seen = SyncFamilyIds(tx, id).SelectMany(owner => ReadMessages(tx, owner))
                .Select(m => map.GetValueOrDefault((1, m.Id))?.Portable).OfType<string>()
                .Concat(PlanWitnesses(tx, item.State.Root)).Distinct().Order(StringComparer.Ordinal).Take(8192).ToArray();
            SaveState(tx, new(item.State.Root, null, null, SyncNow, false, seen, []));
            Execute(tx, "UPDATE sync_states SET paused=0 WHERE root=$r", ("$r", item.State.Root));
            CommitChange(tx, id);
        }
    }

    public void EmptySyncTrash(string pair, IReadOnlyList<SyncItem> items)
    {
        if (items.Count == 0) return;
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var cleanup = new List<Action>();
            foreach (var item in items)
            {
                var state = OwnedSync(tx, pair, item.Id).State;
                if (item.Recovery || item.Purged || item.Deleted <= 0 || state.Purged ||
                    state.Root != item.Root || state.Deleted != item.Deleted)
                    throw new InvalidOperationException("Shared Trash changed.");
                RequireIdleSync(tx, item.Id, guardDraft: true);
                SaveState(tx, state with { Purged = true });
                cleanup.Add(StageConversationDeletion(tx, item.Id));
            }
            CommitChange(tx, "");
            foreach (var finish in cleanup) finish();
        }
    }

    public void PurgeSync(string pair, string id)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var item = OwnedSync(tx, pair, id);
            if (item.State.Deleted == 0) throw new InvalidOperationException("Not in shared trash.");
            Purge(tx, id, item.State);
        }
    }

    private void Purge(SqliteTransaction tx, string id, SyncState state)
    {
        RequireIdleSync(tx, id, guardDraft: true);
        SaveState(tx, state with { Purged = true });
        DeleteConversationTree(tx, id);
    }

    // The system timestamp is monotonic across process restarts. A lower value
    // means a reboot. Only credit time since that boot, never a wall-clock gap.
    private long SyncTicks => syncClock.GetElapsedTime(0, syncClock.GetTimestamp()).Ticks / TimeSpan.TicksPerMillisecond;
    private const long Checkpoint = 3_600_000;
    private static long TrashAge(long previous, long elapsed, long ticks) =>
        elapsed + Math.Min(TrashDuration - elapsed, ticks >= previous ? ticks - previous : ticks);

    private bool ClockHold(long deleted, long previous, long elapsed)
    {
        var wallAge = SyncNow - deleted;
        var age = TrashAge(previous, elapsed, SyncTicks);
        return Math.Abs(wallAge - age) >= 86_400_000 || (wallAge >= TrashDuration) != (age >= TrashDuration);
    }

    // Both restore and expiry use the original deadline AND locally proven elapsed time.
    // Old databases have no proof. Start their timer on first observation.
    private bool TrashDue(SqliteTransaction tx, SyncState state)
    {
        long ticks = SyncTicks;
        using var cmd = Command(tx, "SELECT ticks,elapsed FROM sync_trash_clock WHERE root=$r", ("$r", state.Root));
        using var reader = cmd.ExecuteReader();
        bool known = reader.Read();
        long age = known ? TrashAge(reader.GetInt64(0), reader.GetInt64(1), ticks) : 0;
        reader.Close();
        if (age >= TrashDuration && SyncNow >= state.Deleted + TrashDuration) return true;
        Execute(tx, """
            INSERT INTO sync_trash_clock VALUES($r,$ticks,$age)
            ON CONFLICT(root) DO UPDATE SET ticks=excluded.ticks,elapsed=excluded.elapsed
            """, ("$r", state.Root), ("$ticks", ticks), ("$age", age));
        return false;
    }

    public void ExpireSyncTrash(string pair)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            var due = new List<string>();
            using (var tx = connection.BeginTransaction(deferred: true))
            using (var cmd = Command(tx, """
                SELECT root FROM sync_roots JOIN sync_states USING(root)
                LEFT JOIN sync_trash_clock USING(root)
                WHERE pair=$p AND json_extract(state,'$.deleted')>0 AND json_extract(state,'$.purged')=0
                AND (ticks IS NULL OR (elapsed<$duration AND ($ticks<ticks OR
                    $ticks-ticks>=min($interval,$duration-elapsed))) OR
                    (elapsed=$duration AND json_extract(state,'$.deleted')<=$cutoff))
                """, ("$p", pair), ("$cutoff", SyncNow - TrashDuration), ("$duration", TrashDuration),
                ("$ticks", SyncTicks), ("$interval", Checkpoint)))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) due.Add(reader.GetString(0));
            foreach (var root in due)
            {
                using var tx = connection.BeginTransaction();
                var entry = LookupSync(tx, pair, root);
                if (entry == null || entry.State.Deleted == 0 || entry.State.Purged) continue;
                if (!TrashDue(tx, entry.State))
                {
                    tx.Commit();
                    continue;
                }
                if (entry.Id is { } id)
                {
                    try { Purge(tx, id, entry.State); }
                    catch (SyncBusyException) { /* A later pass retries only this blocked root. */ }
                }
                else
                {
                    SaveState(tx, entry.State with { Purged = true });
                    tx.Commit();
                }
            }
        }
    }

    // Called after authentication. Unknown active roots cannot reserve membership
    // with metadata alone. A deletion, conversely, must precede any stale snapshot.
    public bool ApplySyncState(string pair, string root, string json)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        var remote = ParseState(root, json);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var local = LookupSync(tx, pair, root);
            if (remote.Deleted > SyncNow + 86_400_000 && remote.Deleted != local?.State.Deleted)
                throw new InvalidDataException("Future sync deletion.");
            if (local == null)
            {
                if (remote.Deleted == 0) throw new InvalidOperationException("History not received yet.");
                Execute(tx, "INSERT OR IGNORE INTO sync_roots(root,pair) VALUES($r,$p)", ("$r", root), ("$p", pair));
                SaveState(tx, remote);
                tx.Commit();
                return false;
            }
            if (local.Paused || local.Eviction == 1 && remote.Deleted == 0)
                throw new InvalidOperationException("Sync suspended on this device.");
            var next = MergeState(local.State, remote);
            if (EncodeState(next) == EncodeState(local.State)) return false;
            SaveState(tx, next);
            if (local.Id is not { } id)
            {
                tx.Commit();
                return false;
            }
            if (next.Deleted > 0)
            {
                RequireIdleSync(tx, id, guardDraft: true);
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
                        string copy = CloneSharedTree(tx, id);
                        Execute(tx, "INSERT INTO sync_recovery(root,conversation_id) VALUES($r,$c)", ("$r", root), ("$c", copy));
                    }
                    else PreserveUnseen(tx, root, id, ReadMessages(tx, id), bindings, known);
                }
                if (next.Purged || local.Eviction != 0 || local.Empty)
                {
                    if (!next.Purged) DeleteConversationTree(tx, id);
                    else Purge(tx, id, next);
                }
                else CommitChange(tx, id);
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
                    """, ("$title", next.Title!.Value), ("$payload", payload.ToJsonString()), ("$now", SyncNow), ("$id", id));
            }
            CommitChange(tx, id);
            ReclaimMedia(media);
            return true;
        }
    }
}
