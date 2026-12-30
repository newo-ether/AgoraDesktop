using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncTraceCompatibility;
using static Agora.Storage.SyncWireFacts;

namespace Agora.Storage;

internal static class SyncHistoryEdits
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
    internal static void ReissueGenerations(SqliteTransaction tx, string root, HashSet<string> edited,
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

    internal static HashSet<string> HiddenHistory(SqliteTransaction tx, SyncChat incoming, SyncChat? local,
        Dictionary<(int Kind, string Local), SyncBinding> known, bool acceptPriorFacts, string[] removed)
    {
        var excluded = removed.ToHashSet();
        if (known.Count == 0 && excluded.Count == 0) return excluded;
        var active = local == null ? [] : local.Runs.Select(r => r.Id).Concat(local.Messages.Select(m => m.Id)).ToHashSet();
        var retired = known.Where(pair => !active.Contains(pair.Value.Portable))
            .ToDictionary(pair => pair.Value.Portable, pair => (pair.Key.Kind, pair.Key.Local, pair.Value.Commitment));
        var replaced = new HashSet<string>();
        void Check<T>(int kind, string key, T fact)
        {
            if (!retired.TryGetValue(key, out var old)) return;
            var digest = Commitment(fact);
            if (old.Kind != kind || !old.Commitment.AsSpan().SequenceEqual(digest) &&
                !(acceptPriorFacts && fact is SyncMessage row &&
                    IsRetiredTrace(tx, row, digest, old.Commitment)))
                throw new InvalidDataException("A retired sync identity changed.");
            if (old.Local == "retired:" + key) replaced.Add(key);
            else excluded.Add(key);
        }
        foreach (var run in incoming.Runs) Check(0, run.Id, run);
        foreach (var message in incoming.Messages) Check(1, message.Id, message);
        if (excluded.Count > 0) ExpandExclusions(excluded, incoming.Runs, incoming.Messages, wholeGeneration: false);
        if (replaced.Count > 0)
        {
            var required = RequiredGenerations(incoming, excluded, known.Values.Select(v => v.Portable).ToHashSet());
            foreach (var run in incoming.Runs)
                if (replaced.Contains(run.Id) && !required.Contains(run.Id)) excluded.Add(run.Id);
            foreach (var row in incoming.Messages)
                if (replaced.Contains(row.Id) && !required.Contains(row.RunId)) excluded.Add(row.Id);
            ExpandExclusions(excluded, incoming.Runs, incoming.Messages, wholeGeneration: false);
        }
        return excluded;
    }

    // A replay alone cannot revive a replaced generation. An unseen reply needs
    // its real ancestors through both parent graphs, after explicit deletions.
    private static HashSet<string> RequiredGenerations(SyncChat incoming, HashSet<string> hidden, HashSet<string> known)
    {
        var parents = incoming.Runs.ToDictionary(r => r.Id, r => r.ParentId);
        var owners = incoming.Messages.ToDictionary(m => m.Id, m => m.RunId);
        var rows = incoming.Messages.Where(m => !hidden.Contains(m.Id)).ToLookup(m => m.RunId);
        var needed = new HashSet<string>();
        var queue = new Queue<string>();
        void Add(string? id)
        {
            if (id != null && !hidden.Contains(id) && needed.Add(id)) queue.Enqueue(id);
        }
        foreach (var run in incoming.Runs)
            if (!known.Contains(run.Id)) Add(run.Id);
        while (queue.TryDequeue(out var run))
        {
            Add(parents[run]);
            foreach (var row in rows[run])
                if (row.ParentId != null) Add(owners[row.ParentId]);
        }
        return needed;
    }

    private static bool IsRetiredTrace(SqliteTransaction tx, SyncMessage row, byte[] digest, byte[] retired)
    {
        if (row.Text == "[redacted]")
            return ScalarLong(tx, "SELECT count(*) FROM sync_prior_facts WHERE portable=$p AND commitment=$c",
                ("$p", row.Id), ("$c", digest)) == 1;
        // A message deleted while still masked may arrive unfiltered for
        // the first time. It stays excluded, as do all of its descendants.
        return LegacyFiltered(row.Text) && Commitment(row with { Text = "[redacted]" }).AsSpan().SequenceEqual(retired);
    }
}
