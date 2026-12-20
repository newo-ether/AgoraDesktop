using System.Numerics;
using System.Text;

namespace Agora.Execution;

public static class O200kCounter
{
    private const int MaxMergeBytes = 512;
    private const int MinCachedChars = 64;
    private const int MaxCachedChars = 4_000_000;
    private static readonly Lazy<O200kVocabulary> Vocabulary = new(() => new O200kVocabulary());
    private static readonly LinkedList<(string Text, int Count)> Recent = new();
    private static readonly Dictionary<string, LinkedListNode<(string Text, int Count)>> Cache = new(StringComparer.Ordinal);
    private static int storedChars;

    public static int Count(string text)
    {
        if (text.Length == 0) return 0;
        if (text.Length is < MinCachedChars or > MaxCachedChars) return CountText(text);
        lock (Cache)
        {
            if (Cache.TryGetValue(text, out var hit))
            {
                Recent.Remove(hit);
                Recent.AddFirst(hit);
                return hit.Value.Count;
            }
        }
        // Vocabulary loading and merges never hold up unrelated cache hits.
        int count = CountText(text);
        lock (Cache)
        {
            if (Cache.ContainsKey(text)) return count;
            Cache.Add(text, Recent.AddFirst((text, count)));
            storedChars += text.Length;
            while (storedChars > MaxCachedChars)
            {
                string oldest = Recent.Last!.Value.Text;
                Cache.Remove(oldest);
                Recent.RemoveLast();
                storedChars -= oldest.Length;
            }
        }
        return count;
    }

    private static int CountText(string text)
    {
        var vocabulary = Vocabulary.Value;
        long total = 0;
        Span<byte> bytes = stackalloc byte[MaxMergeBytes + 4];
        int end;
        for (int at = 0; at < text.Length; at = end)
        {
            end = O200kPieces.End(text, at);
            var piece = text.AsSpan(at, end - at);
            if (piece.Length <= MaxMergeBytes / 3)
            {
                int length = Encoding.UTF8.GetBytes(piece, bytes);
                total += MergeCount(bytes[..length], vocabulary);
                continue;
            }
            // The Android split is at byte 512 even if that falls inside a scalar.
            int used = 0;
            foreach (Rune rune in piece.EnumerateRunes())
            {
                used += rune.EncodeToUtf8(bytes[used..]);
                if (used < MaxMergeBytes) continue;
                total += MergeCount(bytes[..MaxMergeBytes], vocabulary);
                bytes[MaxMergeBytes..used].CopyTo(bytes);
                used -= MaxMergeBytes;
            }
            if (used != 0) total += MergeCount(bytes[..used], vocabulary);
        }
        return (int)Math.Min(total, int.MaxValue);
    }

    // Each surviving part is identified by its starting byte. A minimum tree picks
    // the earliest pair of lowest rank; only the two pairs touching a merge change.
    private static int MergeCount(ReadOnlySpan<byte> bytes, O200kVocabulary vocabulary)
    {
        int count = bytes.Length;
        if (count <= 1 || vocabulary.Rank(bytes) != int.MaxValue) return 1;
        if (count == 2) return 2;
        int leaves = (int)BitOperations.RoundUpToPowerOf2((uint)count);
        Span<int> tree = stackalloc int[2 * leaves];
        Span<int> previous = stackalloc int[count];
        Span<int> next = stackalloc int[count];
        for (int i = 0; i < count; i++)
        {
            previous[i] = i - 1;
            next[i] = i + 1;
            tree[leaves + i] = i + 1 == count ? int.MaxValue : Priority(vocabulary, bytes, i, i + 2);
        }
        tree[(leaves + count)..].Fill(int.MaxValue);
        for (int i = leaves - 1; i > 0; i--) tree[i] = Math.Min(tree[2 * i], tree[2 * i + 1]);
        while (tree[1] != int.MaxValue)
        {
            int start = tree[1] % MaxMergeBytes;
            int removed = next[start];
            int end = next[removed];
            next[start] = end;
            if (end < bytes.Length) previous[end] = start;
            SetPriority(tree, removed, int.MaxValue);
            SetPriority(tree, start, end == bytes.Length ? int.MaxValue : Priority(vocabulary, bytes, start, next[end]));
            int before = previous[start];
            if (before >= 0) SetPriority(tree, before, Priority(vocabulary, bytes, before, end));
            count--;
        }
        return count;
    }

    private static int Priority(O200kVocabulary vocabulary, ReadOnlySpan<byte> bytes, int start, int end)
    {
        int rank = vocabulary.Rank(bytes[start..end]);
        return rank == int.MaxValue ? int.MaxValue : rank * MaxMergeBytes + start;
    }

    private static void SetPriority(Span<int> tree, int start, int priority)
    {
        int index = tree.Length / 2 + start;
        while (index > 0 && tree[index] != priority)
        {
            tree[index] = priority;
            if (index == 1) break;
            priority = Math.Min(priority, tree[index ^ 1]);
            index /= 2;
        }
    }
}
