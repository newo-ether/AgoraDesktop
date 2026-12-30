using static Agora.Storage.SyncWireFacts;
using static Agora.Storage.SyncMetadata;
using System.Security.Cryptography;
using System.Text;
using static Agora.Storage.StoredPayloadFields;
using static Agora.Storage.SyncHistoryPolicy;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private List<string> SyncFamilyIds(SqliteTransaction tx, string id)
    {
        var result = new List<string> { id };
        var depths = new Dictionary<string, int> { [id] = 0 };
        for (int i = 0; i < result.Count; i++)
            foreach (var child in AgentIds(tx, result[i]))
            {
                if (result.Count >= 256 || depths[result[i]] >= 16 || !depths.TryAdd(child, depths[result[i]] + 1))
                    throw new SyncUnavailableException("Invalid or oversized agent tree.", "limit");
                result.Add(child);
            }
        return result;
    }

    private Dictionary<string, (string Member, SyncPlan Plan)> ReadMembers(SqliteTransaction tx, string root)
    {
        var result = new Dictionary<string, (string, SyncPlan)>();
        using var cmd = Command(tx, "SELECT conversation_id,member,plan FROM sync_members WHERE root=$r", ("$r", root));
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0), (reader.GetString(1), SyncPlan.Read(reader.GetString(2))));
        return result;
    }

    private void SaveMember(SqliteTransaction tx, string root, string key, string id, SyncPlan plan) =>
        Execute(tx, """
            INSERT INTO sync_members(root,member,conversation_id,plan) VALUES($r,$m,$id,$plan)
            ON CONFLICT(root,member) DO UPDATE SET plan=excluded.plan WHERE plan<>excluded.plan
            """, ("$r", root), ("$m", key), ("$id", id), ("$plan", plan.Encode()));

    private SyncChat CaptureSync(SqliteTransaction tx, string root, string id, SyncMediaIndex media)
    {
        var first = CaptureMember(tx, root, id, media, false);
        if (!first.Full) return first;
        var saved = ReadMembers(tx, root);
        var ids = new Dictionary<string, string> { [id] = root };
        var parts = new List<SyncChat>();
        var members = new List<SyncMember>();
        foreach (var local in SyncFamilyIds(tx, id))
        {
            var chat = ReadConversation(tx, local)!;
            var part = local == id ? first : CaptureMember(tx, root, local, media, true);
            parts.Add(part);
            var (key, prior) = saved.GetValueOrDefault(local);
            key ??= local == id ? root : FreshSyncId();
            ids[local] = key;
            var payload = chat.Payload.Element;
            var plan = (prior ?? SyncPlan.Empty).Observe(StringField(payload, "todoJson"), StringField(payload, "goalJson"));
            SaveMember(tx, root, key, local, plan);
            members.Add(new(key, local == id ? null : ids[AgentParent(chat)!], chat.Title,
                part.Runs.Select(r => r.Id).ToArray(), plan.Encode()));
        }
        if (saved.Keys.Any(k => !ids.ContainsKey(k))) throw new InvalidDataException("Missing family member.");
        var snapshots = parts.SelectMany(c => c.Snapshots ?? new Dictionary<string, string>()).ToDictionary();
        var result = first with
        {
            Runs = parts.SelectMany(c => c.Runs).OrderBy(r => r.Id, StringComparer.Ordinal).ToArray(),
            Messages = parts.SelectMany(c => c.Messages).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(),
            Blobs = parts.SelectMany(c => c.Blobs ?? []).OrderByDescending(b => b.Size).DistinctBy(b => b.Hash)
                .OrderBy(b => b.Hash, StringComparer.Ordinal).ToArray(),
            Members = members.Count == 1 && members[0].Plan == SyncPlan.Empty.Encode() ? null :
                members.OrderBy(m => m.Id, StringComparer.Ordinal).ToArray(),
            Snapshots = snapshots.Count == 0 ? null : snapshots
        };
        // CaptureMember already checked the entire graph for a single owner.
        // Only new membership metadata or merged subtrees need another pass.
        if (parts.Count != 1 || result.Members != null) ValidateSyncChat(result);
        FamilyOwners(result);
        return result;
    }

    private static Dictionary<string, string> FamilyOwners(SyncChat chat)
    {
        if (chat.Members is not { Count: > 0 } members)
            return chat.Runs.ToDictionary(r => r.Id, _ => chat.Root);
        if (!chat.Full || members.Count > 256) throw new InvalidDataException("Invalid membership.");
        var byId = members.ToDictionary(m => m.Id);
        if (!byId.TryGetValue(chat.Root, out var root) || root.Parent != null) throw new InvalidDataException();
        var owners = new Dictionary<string, string>();
        foreach (var member in members)
        {
            CheckSyncId(member.Id);
            var cursor = member;
            int hops = 0;
            while (cursor.Id != chat.Root)
                if (++hops > 16 || cursor.Parent == null || !byId.TryGetValue(cursor.Parent, out cursor))
                    throw new InvalidDataException("Invalid agent parent.");
            foreach (var run in member.Runs)
                if (!owners.TryAdd(run, member.Id)) throw new InvalidDataException("Duplicate run owner.");
            SyncPlan.Read(member.Plan);
        }
        if (owners.Count != chat.Runs.Count || !owners.ContainsValue(chat.Root)) throw new InvalidDataException();
        foreach (var run in chat.Runs)
            if (byId.ContainsKey(run.Id) || !owners.TryGetValue(run.Id, out var owner) ||
                run.ParentId != null && owners.GetValueOrDefault(run.ParentId) != owner)
                throw new InvalidDataException("Invalid generation owner.");
        var messageOwners = chat.Messages.ToDictionary(m => m.Id, m => owners[m.RunId]);
        foreach (var row in chat.Messages)
            if (byId.ContainsKey(row.Id) || row.ParentId != null && messageOwners.GetValueOrDefault(row.ParentId) != messageOwners[row.Id])
                throw new InvalidDataException("Invalid message owner.");
        return owners;
    }

    private Dictionary<string, string> MergeFamily(SqliteTransaction tx, SyncChat chat, SyncChat? existing,
        string id, long now, out bool changed)
    {
        changed = false;
        var owners = FamilyOwners(chat);
        if (existing != null)
            foreach (var (run, owner) in FamilyOwners(existing))
                if (owners.TryGetValue(run, out var next) && owner != next)
                    throw new InvalidDataException("Cannot move a run between agents.");
        var saved = ReadMembers(tx, chat.Root).ToDictionary(x => x.Value.Member, x => (x.Key, x.Value.Plan));
        var ids = new Dictionary<string, string> { [chat.Root] = id };
        foreach (var m in chat.Members ?? [])
            if (m.Id != chat.Root) ids[m.Id] = saved.GetValueOrDefault(m.Id).Key ?? Guid.NewGuid().ToString("N");
        foreach (var m in chat.Members ?? [])
        {
            var local = ids[m.Id];
            var parent = m.Parent == null ? null : ids[m.Parent];
            var prior = saved.GetValueOrDefault(m.Id).Plan;
            var plan = (prior ?? SyncPlan.Empty).Merge(SyncPlan.Read(m.Plan));
            var row = ReadConversation(tx, local, true);
            if (row != null && AgentParent(row) != parent) throw new InvalidDataException("Cannot reparent a child.");
            if (prior?.Encode() == plan.Encode()) continue;
            var data = row == null ? new JsonObject { ["origin"] = "subagent", ["parentConversationId"] = parent }
                : JsonNode.Parse(row.Payload.Json)!.AsObject();
            data["todoJson"] = plan.Todo.FirstOrDefault()?.Value;
            data["goalJson"] = plan.Goal.FirstOrDefault()?.Value;
            if (row == null) InsertConversation(tx, new(local, m.Title, null, now, now, payload: new(data.ToJsonString())));
            else WriteAgentFields(tx, local, data, now);
            SaveMember(tx, chat.Root, m.Id, local, plan);
            changed = true;
        }
        return owners.ToDictionary(k => k.Key, k => ids[k.Value]);
    }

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

    private static string RelinkRoot(string pair, string prior) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"agora/1/relink/{pair}/{prior}")));

    // The FK to the local conversation drops the link on deletion or replacement.
    // The original sync_roots row remains retired and can never admit a packet.
    private List<(string Root, string Id)> Detached(SqliteTransaction tx, string? id)
    {
        using var cmd = Command(tx, """
            SELECT m.root,m.conversation_id FROM sync_members m JOIN sync_roots r USING(root)
            JOIN sync_full USING(root) WHERE r.conversation_id IS NULL AND m.root=m.member
            AND ($id IS NULL OR m.conversation_id=$id)
            """, ("$id", id));
        using var reader = cmd.ExecuteReader();
        var result = new List<(string, string)>();
        while (reader.Read()) result.Add((reader.GetString(0), reader.GetString(1)));
        return result;
    }
    private void MoveBindings(SqliteTransaction tx, string old, string root)
    {
        Execute(tx, "UPDATE sync_nodes SET root=$r WHERE root=$old", ("$r", root), ("$old", old));
        Execute(tx, """
            UPDATE sync_members SET root=$r,member=CASE WHEN member=$old THEN $r ELSE member END WHERE root=$old
            """, ("$r", root), ("$old", old));
    }
    private const string Renewal = "a607a001";

    private static string GrantPrefix(string pair, string old) =>
        old.StartsWith(Renewal, StringComparison.Ordinal) ? old[..56] : Renewal + RelinkRoot(pair, old)[..48];

    private string NextGrant(SqliteTransaction tx, string pair, string old)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE root=$r AND pair=$p",
                ("$r", old), ("$p", pair)) == 0) return RelinkRoot(pair, old);
        uint counter = old.StartsWith(Renewal, StringComparison.Ordinal) ? Convert.ToUInt32(old[56..], 16) : 0;
        return GrantPrefix(pair, old) + checked(counter + 1u).ToString("x8");
    }

    private sealed record PriorGrant(string Root, string Id, bool Active);

    private PriorGrant? RelinkTarget(string pair, string incoming)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            return RelinkTarget(tx, pair, incoming);
        }
    }

    private PriorGrant? RelinkTarget(SqliteTransaction tx, string pair, string incoming)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE root=$r", ("$r", incoming)) != 0) return null;
        if (incoming.StartsWith(Renewal, StringComparison.Ordinal))
        {
            using var cmd = Command(tx, """
                SELECT root, conversation_id FROM sync_roots JOIN sync_full USING(root)
                WHERE pair=$p AND (conversation_id IS NOT NULL OR EXISTS
                    (SELECT 1 FROM sync_members m WHERE m.root=sync_roots.root AND m.member=m.root))
                """, ("$p", pair));
            using var rows = cmd.ExecuteReader();
            PriorGrant? match = null;
            while (rows.Read())
            {
                var root = rows.GetString(0);
                if (!incoming.StartsWith(GrantPrefix(pair, root), StringComparison.Ordinal)) continue;
                if (match != null || rows.IsDBNull(1)) throw new InvalidDataException("Stopped or ambiguous sync grant.");
                match = new(root, rows.GetString(1), true);
            }
            rows.Close();
            if (match != null)
            {
                if (!CanSyncRoot(tx, pair, match.Root) ||
                    string.CompareOrdinal(incoming, NextGrant(tx, pair, match.Root)) < 0)
                    throw new InvalidDataException("Inactive or stale sync grant.");
                return match;
            }
        }
        var old = Detached(tx, null).SingleOrDefault(p => RelinkRoot(pair, p.Root) == incoming);
        if (old.Root == null) return null;
        if (NextGrant(tx, pair, old.Root) != incoming) throw new InvalidDataException("Stopped sync grant.");
        return new(old.Root, old.Id, false);
    }

    private void AdoptGrant(SqliteTransaction tx, string pair, string root, PriorGrant prior)
    {
        SyncState? state = null;
        if (prior.Active)
        {
            state = OwnedSync(tx, pair, prior.Id).State;
            Execute(tx, "DELETE FROM sync_states WHERE root=$r", ("$r", prior.Root));
            Execute(tx, "UPDATE sync_roots SET conversation_id=NULL WHERE root=$r", ("$r", prior.Root));
        }
        GrantSync(tx, pair, root, prior.Id, publisher: false);
        Execute(tx, "INSERT INTO sync_full(root) VALUES($r)", ("$r", root));
        MoveBindings(tx, prior.Root, root);
        if (state != null) SaveState(tx, state with { Root = root });
    }
}
