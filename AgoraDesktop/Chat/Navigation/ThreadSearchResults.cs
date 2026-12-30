using System;
using System.Collections.Generic;
using System.Threading;
using Agora.Storage;

namespace AgoraDesktop;

// One immutable publication per query. Preserve path order and global cursor
// offsets while letting recycled controls fetch only their own highlights.
internal sealed class ThreadSearchResults
{
    private readonly record struct Group(StoredMessage Row, int Position, int First, IReadOnlyList<TextSearchMatch> Hits);
    private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);
    private readonly List<TextSearchMatch> _matches = [];
    private readonly string _query;

    private ThreadSearchResults(string query) => _query = query;

    public IReadOnlyList<TextSearchMatch> Matches => _matches;
    public IReadOnlyList<TextSearchMatch> ForRow(string id) => _groups.TryGetValue(id, out var group) ? group.Hits : [];
    public int FirstIndex(string id) => _groups.TryGetValue(id, out var group) ? group.First : -1;

    public int NearestRow(string id)
    {
        int anchor = _groups.GetValueOrDefault(id).Position;
        int best = 0, distance = int.MaxValue;
        foreach (var group in _groups.Values)
        {
            if (group.Hits.Count == 0) continue;
            int delta = Math.Abs(group.Position - anchor);
            if (delta > distance || delta == distance && group.First >= best) continue;
            distance = delta;
            best = group.First;
        }
        return best;
    }

    public static bool SameRows(IReadOnlyList<StoredMessage> before, IReadOnlyList<StoredMessage> after)
    {
        if (ReferenceEquals(before, after)) return true;
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
            if (!SameInput(before[i], after[i])) return false;
        return true;
    }

    // Eligibility, visible segments and hidden citations can all change with
    // an identical message ID and payload.text. Compare the immutable payload.
    private static bool SameInput(StoredMessage before, StoredMessage after) =>
        ReferenceEquals(before, after) || before.Id == after.Id && before.ConversationId == after.ConversationId &&
        before.Role == after.Role && before.Payload == after.Payload;

    public static ThreadSearchResults Build(IReadOnlyList<StoredMessage> selected, string query,
        ThreadSearchResults? previous, CancellationToken token)
    {
        var result = new ThreadSearchResults(query);
        if (string.IsNullOrWhiteSpace(query)) return result;
        if (previous?._query != query) previous = null;
        for (int i = 0; i < selected.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = selected[i];
            var hits = previous != null && previous._groups.TryGetValue(row.Id, out var old) && SameInput(old.Row, row)
                ? old.Hits : ConversationSearchIndex.FindInRow(row, query, token);
            result._groups.Add(row.Id, new(row, i, result._matches.Count, hits));
            result._matches.AddRange(hits);
        }
        return result;
    }
}
