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

    private static string? PlanField(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var value) ? value.GetString() : null;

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
            var plan = (prior ?? SyncPlan.Empty).Observe(PlanField(payload, "todoJson"), PlanField(payload, "goalJson"));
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
}
