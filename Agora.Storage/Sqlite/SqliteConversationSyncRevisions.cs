using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // Run and message trees have separate parent edges. A regenerate can depend on a
    // message from a different generation even when the Run parents are siblings.
    private static void ExpandExclusions(HashSet<string> excluded, IReadOnlyList<SyncRun> runs,
        IReadOnlyList<SyncMessage> messages, bool wholeGeneration)
    {
        var dependents = new Dictionary<string, List<string>>();
        void Edge(string? parent, string child)
        {
            if (parent == null) return;
            if (!dependents.TryGetValue(parent, out var children)) dependents[parent] = children = [];
            children.Add(child);
        }
        foreach (var run in runs) Edge(run.ParentId, run.Id);
        foreach (var message in messages)
        {
            Edge(message.RunId, message.Id);
            Edge(message.ParentId, message.Id);
            if (wholeGeneration) Edge(message.Id, message.RunId);
        }

        var counts = messages.GroupBy(m => m.RunId).ToDictionary(g => g.Key, g => g.Count());
        var owners = messages.ToDictionary(m => m.Id, m => m.RunId);
        var queue = new Queue<string>(excluded);
        while (queue.TryDequeue(out var id))
        {
            if (owners.TryGetValue(id, out var owner) && --counts[owner] == 0 && excluded.Add(owner))
                queue.Enqueue(owner);
            if (dependents.TryGetValue(id, out var children))
                foreach (var child in children)
                    if (excluded.Add(child)) queue.Enqueue(child);
        }
    }

    // A published generation is immutable. An in-place local rewrite is a new branch on
    // the other device. Preserve the old IDs as replay barriers without retaining content.
    private void ReissueGenerations(SqliteTransaction tx, string root, HashSet<string> edited,
        IReadOnlyList<SyncRun> runs, IReadOnlyList<SyncMessage> messages,
        Dictionary<(int Kind, string Local), string> portable)
    {
        var excluded = edited.Select(id => portable[(0, id)]).ToHashSet();
        ExpandExclusions(excluded, runs, messages, wholeGeneration: true);
        foreach (string key in excluded)
        {
            Execute(tx, "DELETE FROM sync_details WHERE portable=$p", ("$p", key));
            Execute(tx, """
                UPDATE sync_nodes SET local_id='retired:' || portable
                WHERE root=$r AND portable=$p
                """, ("$r", root), ("$p", key));
        }
    }

    private HashSet<string> HiddenHistory(SqliteTransaction tx, SyncChat incoming, SyncChat? local,
        Dictionary<(int Kind, string Local), SyncBinding> known, bool acceptPriorFacts)
    {
        var excluded = new HashSet<string>();
        if (local is not { Full: true }) return excluded;
        var active = local.Runs.Select(r => r.Id).Concat(local.Messages.Select(m => m.Id)).ToHashSet();
        var retired = known.Where(pair => !active.Contains(pair.Value.Portable))
            .ToDictionary(pair => pair.Value.Portable, pair => (pair.Key.Kind, pair.Value.Commitment));
        if (retired.Count == 0) return excluded;
        void Check<T>(int kind, string key, T fact)
        {
            if (!retired.TryGetValue(key, out var old)) return;
            var digest = Commitment(fact);
            if (old.Kind != kind || !old.Commitment.AsSpan().SequenceEqual(digest) &&
                !(acceptPriorFacts && fact is SyncMessage row &&
                    IsRetiredTrace(tx, row, digest, old.Commitment)))
                throw new InvalidDataException("A retired sync identity changed.");
            excluded.Add(key);
        }
        foreach (var run in incoming.Runs) Check(0, run.Id, run);
        foreach (var message in incoming.Messages) Check(1, message.Id, message);
        if (excluded.Count > 0) ExpandExclusions(excluded, incoming.Runs, incoming.Messages, wholeGeneration: false);
        return excluded;
    }

    private bool IsRetiredTrace(SqliteTransaction tx, SyncMessage row, byte[] digest, byte[] retired)
    {
        if (row.Text == "[redacted]")
            return ScalarLong(tx, "SELECT count(*) FROM sync_prior_facts WHERE portable=$p AND commitment=$c",
                ("$p", row.Id), ("$c", digest)) == 1;
        // A message deleted while still masked may arrive unfiltered for
        // the first time. It stays excluded, as do all of its descendants.
        return LegacyFiltered(row.Text) && Commitment(row with { Text = "[redacted]" }).AsSpan().SequenceEqual(retired);
    }
}
