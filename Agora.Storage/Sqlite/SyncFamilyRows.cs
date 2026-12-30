using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using SyncUnavailableException = Agora.Storage.SqliteConversationStore.SyncUnavailableException;
using static Agora.Storage.AgentRows;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.GraphWrites;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncHistoryPolicy;

namespace Agora.Storage;

internal static class SyncFamilyRows
{
    internal static List<string> SyncFamilyIds(SqliteTransaction tx, string id)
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

    internal static Dictionary<string, (string Member, SyncPlan Plan)> ReadMembers(SqliteTransaction tx, string root)
    {
        var result = new Dictionary<string, (string, SyncPlan)>();
        using var cmd = Command(tx, "SELECT conversation_id,member,plan FROM sync_members WHERE root=$r", ("$r", root));
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0), (reader.GetString(1), SyncPlan.Read(reader.GetString(2))));
        return result;
    }

    internal static void SaveMember(SqliteTransaction tx, string root, string key, string id, SyncPlan plan) =>
        Execute(tx, """
            INSERT INTO sync_members(root,member,conversation_id,plan) VALUES($r,$m,$id,$plan)
            ON CONFLICT(root,member) DO UPDATE SET plan=excluded.plan WHERE plan<>excluded.plan
            """, ("$r", root), ("$m", key), ("$id", id), ("$plan", plan.Encode()));

    internal static Dictionary<string, string> FamilyOwners(SyncChat chat)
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

    internal static Dictionary<string, string> MergeFamily(SqliteTransaction tx, SyncChat chat, SyncChat? existing,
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

    internal static HashSet<string> MatchingMessages(Dictionary<(int Kind, string Local), SyncBinding> bindings,
        IEnumerable<string> portable)
    {
        var keys = portable.ToHashSet();
        return bindings.Where(kv => kv.Key.Kind == 1 && keys.Contains(kv.Value.Portable))
            .Select(kv => kv.Key.Local).ToHashSet();
    }

    internal static IEnumerable<string> PlanWitnesses(SqliteTransaction tx, string root)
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
}
