using static Agora.Storage.SyncWireFacts;
using static Agora.Storage.SyncMetadata;
using static Agora.Storage.SyncHistoryPolicy;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Record only explicitly deleted portable identities. In-place edits reissue
    // identities on capture and must never be interpreted as a branch deletion.
    private bool RecordBranchRemoval(SqliteTransaction tx, string id, HashSet<string> removed, bool empty)
    {
        using var cmd = Command(tx, "SELECT pair FROM sync_roots WHERE conversation_id=$id", ("$id", id));
        if (cmd.ExecuteScalar() is not string pair) return false;
        var entry = OwnedSync(tx, pair, id);
        var state = entry.State;
        var deleted = ReadBindings(tx, state.Root)
            .Where(kv => kv.Key.Kind == 1 && removed.Contains(kv.Key.Local))
            .Select(kv => kv.Value.Portable);
        SaveState(tx, state with { Removed = state.Removed.Union(deleted).Order(StringComparer.Ordinal).ToArray() });
        if (empty) Execute(tx, "UPDATE sync_states SET empty=1 WHERE root=$r", ("$r", state.Root));
        return true;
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
        RequireIdleSync(tx, id);
        var pending = new Queue<string>(removed);
        while (pending.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (removed.Add(child.Id)) pending.Enqueue(child.Id);
        PreserveUnseen(tx, state.Root, id, messages, bindings, explicitIds, removed);
        var ancestor = messages.First(m => removed.Contains(m.Id) && !removed.Contains(m.ParentId ?? "")).ParentId;
        RemoveBranches(tx, id, messages, ReadRuns(tx, id), removed, ancestor, SyncNow, media);
        if (removed.Count == messages.Count)
            Execute(tx, "UPDATE sync_states SET empty=1 WHERE root=$r", ("$r", state.Root));
    }

    private static HashSet<string> MatchingMessages(Dictionary<(int Kind, string Local), SyncBinding> bindings,
        IEnumerable<string> portable)
    {
        var keys = portable.ToHashSet();
        return bindings.Where(kv => kv.Key.Kind == 1 && keys.Contains(kv.Value.Portable))
            .Select(kv => kv.Key.Local).ToHashSet();
    }

    private string CloneSharedTree(SqliteTransaction tx, string id)
    {
        string copy = CloneSyncGraph(tx, id, null);
        var copies = new Dictionary<string, string> { [id] = copy };
        foreach (var child in SyncFamilyIds(tx, id).Skip(1))
            copies[child] = CloneSyncGraph(tx, child, null, copies[AgentParent(ReadConversation(tx, child, true))!]);
        return copy;
    }

    private IEnumerable<string> PlanWitnesses(SqliteTransaction tx, string root)
    {
        static string Versions(SyncPlan.Head[] heads) => string.Join(",", heads.Select(h =>
            FormattableString.Invariant($"{h.A}/{h.D}")));
        foreach (var (member, plan) in ReadMembers(tx, root).Values)
        {
            if (member == root && plan.Todo.Length == 0 && plan.Goal.Length == 0) continue;
            var stamp = $"family-v4:{member}:{Versions(plan.Todo)}:{Versions(plan.Goal)}";
            yield return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stamp)));
        }
    }

    private void PreserveUnseen(SqliteTransaction tx, string root, string source, IReadOnlyList<StoredMessage> rows,
        Dictionary<(int Kind, string Local), SyncBinding> bindings, HashSet<string> seen, HashSet<string>? removed = null)
    {
        // An inbound deletion can race a local rewrite before capture rotates its ID.
        // Check the last published fact, without exporting or rebinding the local graph.
        bool full = ScalarLong(tx, "SELECT count(*) FROM sync_full WHERE root=$r", ("$r", root)) != 0;
        var unseen = new HashSet<string>();
        foreach (var row in rows)
        {
            if (removed != null && !removed.Contains(row.Id)) continue;
            if (seen.Contains(row.Id) && bindings.TryGetValue((0, row.RunId), out var run))
            {
                var stored = bindings[(1, row.Id)];
                var parent = row.ParentId == null ? null : bindings.GetValueOrDefault((1, row.ParentId))?.Portable;
                var fact = MessageFact(row, stored.Portable, parent, run.Portable, full);
                if ((row.ParentId == null || parent != null) && Commitment(fact).AsSpan().SequenceEqual(stored.Commitment))
                    continue;
            }
            unseen.Add(row.Id);
        }
        if (unseen.Count == 0) return;
        string copy = CloneSyncGraph(tx, source, unseen);
        Execute(tx, "INSERT INTO sync_recovery(root,conversation_id) VALUES($r,$c)", ("$r", root), ("$c", copy));
    }

    public string SaveSyncCopy(string pair, string id) => CopySyncGraph(pair, id, restore: false);

    public string RestoreSync(string pair, string id) => CopySyncGraph(pair, id, restore: true);

    private string CopySyncGraph(string pair, string id, bool restore)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            bool recovery = ScalarLong(tx, """
                SELECT count(*) FROM sync_recovery rec JOIN sync_roots r USING(root)
                WHERE rec.conversation_id=$id AND r.pair=$p
                """, ("$id", id), ("$p", pair)) == 1;
            RequireIdleSync(tx, id);
            if (recovery)
            {
                if (restore) throw new InvalidOperationException("A recovery can only be saved locally.");
                // This private record already has fresh IDs. Reveal it once,
                // without creating a second copy or granting synchronization.
                Execute(tx, "DELETE FROM sync_recovery WHERE conversation_id=$c", ("$c", id));
                CommitChange(tx, id);
                return id;
            }
            var entry = OwnedSync(tx, pair, id);
            var deleted = entry.State.Deleted;
            if (entry.Eviction != 0 || entry.Empty || entry.State.Purged ||
                (restore ? deleted == 0 || TrashDue(tx, entry.State) : deleted != 0))
                throw new InvalidOperationException("This conversation cannot be copied.");
            string copy = CloneSharedTree(tx, id);
            if (restore) GrantNewSync(tx, pair, copy);
            CommitChange(tx, copy);
            return copy;
        }
    }

    // Managed files are immutable. The clone owns ordinary message references
    // checked by ReclaimMedia in its guarded scan even after the source is purged.
    // Recovery deliberately drops edges to old history; unseen text cannot revive it.
    private string CloneSyncGraph(SqliteTransaction tx, string source, HashSet<string>? only, string? parent = null)
    {
        var chat = ReadConversation(tx, source, true) ?? throw new InvalidOperationException("Missing source.");
        var messages = ReadMessages(tx, source).Where(m => only == null || only.Contains(m.Id)).ToArray();
        if (messages.Length == 0 && parent == null) throw new InvalidOperationException("No history available.");
        var owners = messages.Select(m => m.RunId).ToHashSet();
        var runs = ReadRuns(tx, source).Where(r => only == null || owners.Contains(r.Id)).ToArray();
        if (runs.Any(r => r.IsLive)) throw new InvalidOperationException("Conversation is busy.");
        if (only == null)
        {
            var paths = new HashSet<string>(MediaComparer);
            CollectMedia(tx, paths, source);
            foreach (var path in paths) CheckMediaPath(path, MediaDirectory);
        }

        static string Fresh() => Guid.NewGuid().ToString("N");
        string id = Fresh();
        var runIds = runs.ToDictionary(r => r.Id, _ => Fresh());
        var messageIds = messages.ToDictionary(m => m.Id, m => new[] { "compact_", "tool_", "result_" }
            .FirstOrDefault(prefix => m.Id.StartsWith(prefix, StringComparison.Ordinal)) + Fresh());
        static string? Map(Dictionary<string, string> ids, string? key) => key == null ? null : ids.GetValueOrDefault(key);
        long now = SyncNow;
        var meta = only == null ? JsonNode.Parse(chat.Payload.Json)!.AsObject() : new JsonObject();
        foreach (var name in new[] { "isPinned", "agoraDesktopArchivedLoops", "selectedBranchesJson", "selectedRunBranchesJson", "draft",
                                     "parentConversationId", "taskId", "draftText", "draftAttachments", "subagentReceipts" })
            meta.Remove(name);
        meta["origin"] = parent == null ? "user" : "subagent";
        if (parent != null)
        {
            meta["parentConversationId"] = parent;
            foreach (var key in new[] { "subagentResultId", "subagentResultStatus", "subagentResultJson", "subagentDeliveredResultId" })
                meta.Remove(key);
        }
        InsertConversation(tx, new(id, chat.Title, chat.ModelId, now, now,
            payload: new JsonObjectPayload(meta.ToJsonString())));
        foreach (var run in runs)
            InsertRun(tx, new(runIds[run.Id], id, Map(runIds, run.ParentRunId), run.Status, run.CurrentPass,
                run.StartedAt, run.LastCheckpointAt, run.StopRequestedAt, run.EndedAt, run.EndReason, run.Payload));
        foreach (var row in messages)
        {
            var payload = JsonNode.Parse(row.Payload.Json)!.AsObject();
            if (payload["segments"] is JsonArray segments)
                foreach (var segment in segments.OfType<JsonObject>())
                    if (segment["toolRoundId"]?.ToString() is { } old)
                    {
                        if (messageIds.TryGetValue(old, out var mapped)) segment["toolRoundId"] = mapped;
                        else segment.Remove("toolRoundId");
                    }
            InsertMessage(tx, new(messageIds[row.Id], id, Map(messageIds, row.ParentId), runIds[row.RunId],
                row.RunSequence, row.Role, row.Status, row.Timestamp, row.ModelName, row.ConsumedAtPass,
                new JsonObjectPayload(payload.ToJsonString())));
        }
        CopySelection(SelectionKind.Run, runIds);
        CopySelection(SelectionKind.Message, messageIds);
        return id;

        void CopySelection(SelectionKind table, Dictionary<string, string> ids)
        {
            foreach (var edge in ReadSelections(tx, table, source))
                if (ids.TryGetValue(edge.ChildId, out var child) && (edge.ParentId == null || ids.ContainsKey(edge.ParentId)))
                    WriteSelection(tx, table, id, new BranchSelection(Map(ids, edge.ParentId), child));
        }
    }
}
