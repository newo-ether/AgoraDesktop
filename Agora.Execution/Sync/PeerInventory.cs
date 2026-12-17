namespace Agora.Execution.Sync;

/// <summary>One worker, one device pair. Losing the cursor only repeats authenticated inventories.</summary>
internal sealed class PeerInventory
{
    internal const int PageSize = 128;
    private string? after;

    // At most one digest per active root plus the current page. Preserve receipts across
    // pages so a periodic check of a large library does not redownload every attachment.
    internal Dictionary<string, string> Receipts { get; } = new(StringComparer.Ordinal);

    internal void Prune(IEnumerable<string> active)
    {
        if (Receipts.Count == 0) return;
        var keep = active.ToHashSet(StringComparer.Ordinal);
        foreach (var key in Receipts.Keys.Where(key => !keep.Contains(key)).ToArray()) Receipts.Remove(key);
    }

    // Circular keyset order. Never retain more than one page of candidates, regardless
    // of insertion order. Advance on each attempt, even if the connection then drops.
    internal IEnumerable<string> Page(IEnumerable<string> pending)
    {
        string? pivot = after;
        int Rank(string key) => string.CompareOrdinal(key, pivot) > 0 ? 0 : 1;
        var page = new SortedSet<string>(Comparer<string>.Create((left, right) =>
            Rank(left) == Rank(right) ? string.CompareOrdinal(left, right) : Rank(left) - Rank(right)));
        foreach (string key in pending)
        {
            page.Add(key);
            if (page.Count > PageSize) page.Remove(page.Max!);
        }
        foreach (string key in page)
        {
            after = key;
            yield return key;
        }
    }

    internal static void Accept(HashSet<string> seen, string key) =>
        Wire.Check(seen.Count < PageSize && seen.Add(key));
}
