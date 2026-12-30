using static Agora.Storage.SyncHistoryPolicy;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agora.Storage;

internal static class SyncMetadata
{
    internal const long TrashDuration = 30L * 24 * 60 * 60 * 1000;
    private static readonly JsonSerializerOptions StateEncoding = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 6
    };

    // Each field tracks a separate pair of logical counters. Local edits only
    // advance the desktop component. Wall clock never arbitrates metadata changes.
    private const int MaxCandidates = 16;
    internal sealed record TitleCandidate(long D, long A, bool Manual, string Value, string? Other = null);
    internal sealed record PinCandidate(long D, long A, bool Value);
    internal sealed record SyncTitle(long D, long A, bool Manual, string Value, string? Other = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TitleCandidate[]? Candidates = null);
    internal sealed record SyncPin(long D, long A, bool Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PinCandidate[]? Candidates = null);
    internal sealed record SyncState(string Root, SyncTitle? Title, SyncPin? Pin, long Deleted,
        bool Purged, string[] Seen, string[] Removed);
    internal static SyncState ParseState(string root, string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > 1_000_000) throw new InvalidDataException("Sync state exceeds limit.");
        try
        {
            var state = JsonSerializer.Deserialize<SyncState>(json, StateEncoding);
            if (state is null || state.Root != root) throw new InvalidDataException("Wrong sync root.");
            CheckState(state);
            return state;
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed sync state.", ex); }
    }

    internal static void CheckState(SyncState state)
    {
        static void CheckList(string[] keys)
        {
            if (keys is not { Length: <= 8192 }) throw new InvalidDataException("Invalid sync history set.");
            string? last = null;
            foreach (var key in keys)
            {
                CheckSyncId(key);
                if (string.CompareOrdinal(last, key) >= 0) throw new InvalidDataException("Expected unique ordered identifiers.");
                last = key;
            }
        }
        CheckList(state.Seen);
        CheckList(state.Removed);
        if (state.Deleted == 0)
        {
            if (state.Purged || state.Seen.Length != 0 || state.Title is not { } t || state.Pin is not { } p)
                throw new InvalidDataException("Invalid sync metadata.");
            CheckCandidates(t, p);
        }
        // Persisted state must stay readable if the device's clock moves backwards.
        else if (state.Deleted < 0 || state.Deleted > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() - TrashDuration ||
                 state.Title != null || state.Pin != null || state.Removed.Length != 0)
            throw new InvalidDataException("Invalid sync deletion.");
    }

    // A legacy summary counts as one compacted event. A merged clock alone cannot
    // order later writes against the distinct events that produced that summary.
    private static TitleCandidate[] Events(SyncTitle t) =>
        t.Candidates ?? [new(t.D, t.A, t.Manual, t.Value, t.Other)];
    private static PinCandidate[] Events(SyncPin p) => p.Candidates ?? [new(p.D, p.A, p.Value)];

    private static void CheckCandidates(SyncTitle title, SyncPin pin)
    {
        static bool Valid(long clock) => clock is >= 0 and <= 9_000_000_000_000_000;
        static bool ValidText(string? text) => text != null && Encoding.UTF8.GetByteCount(text) <= 4096;
        if (title.Candidates is { Length: < 2 or > MaxCandidates } || pin.Candidates is { Length: < 2 or > MaxCandidates })
            throw new InvalidDataException("Invalid sync candidate count.");
        foreach (var t in Events(title))
            if (t == null || !Valid(t.D) || !Valid(t.A) || !ValidText(t.Value) ||
                t.Other != null && (!ValidText(t.Other) || !t.Manual || string.CompareOrdinal(t.Value, t.Other) >= 0))
                throw new InvalidDataException("Invalid title candidate.");
        foreach (var p in Events(pin))
            if (p == null || !Valid(p.D) || !Valid(p.A))
                throw new InvalidDataException("Invalid pin candidate.");
        if (title.Candidates is { } titles)
        {
            var canonical = ProjectTitle(titles);
            if (canonical.Candidates == null || !titles.SequenceEqual(canonical.Candidates) ||
                title != (canonical with { Candidates = titles }))
                throw new InvalidDataException("Inconsistent sync title.");
        }
        if (pin.Candidates is { } pins)
        {
            var canonical = ProjectPin(pins);
            if (canonical.Candidates == null || !pins.SequenceEqual(canonical.Candidates) ||
                pin != (canonical with { Candidates = pins }))
                throw new InvalidDataException("Inconsistent sync pin.");
        }
    }

    private static TitleCandidate SelectTitle(IEnumerable<TitleCandidate> group)
    {
        var items = group.ToArray();
        bool manual = items.Any(c => c.Manual);
        var options = items.Where(c => c.Manual == manual).SelectMany(c => new[] { c.Value, c.Other })
            .OfType<string>().Order(StringComparer.Ordinal).ToArray();
        return new(items.Max(c => c.D), items.Max(c => c.A), manual, options[0],
            manual && options[0] != options[^1] ? options[^1] : null);
    }

    private static SyncTitle ProjectTitle(IEnumerable<TitleCandidate> input)
    {
        var unique = input.GroupBy(c => (c.D, c.A)).Select(SelectTitle).ToArray();
        // A suggestion never supersedes a manual title. Its version still
        // participates in the next local edit, which replaces the whole frontier.
        var live = unique.Where(old => !unique.Any(c => c != old && c.D >= old.D && c.A >= old.A &&
            (c.Manual || !old.Manual))).OrderBy(c => c.D).ThenBy(c => c.A).ToArray();
        var result = SelectTitle(live);
        return new(result.D, result.A, result.Manual, result.Value, result.Other, live.Length > 1 ? live : null);
    }

    private static SyncPin ProjectPin(IEnumerable<PinCandidate> input)
    {
        var unique = input.GroupBy(c => (c.D, c.A))
            .Select(g => g.First() with { Value = g.All(c => c.Value) }).ToArray();
        var live = unique.Where(old => !unique.Any(c => c != old && c.D >= old.D && c.A >= old.A))
            .OrderBy(c => c.D).ToArray();
        return new(live.Max(c => c.D), live.Max(c => c.A), live.All(c => c.Value), live.Length > 1 ? live : null);
    }

    internal static SyncState MergeState(SyncState x, SyncState y)
    {
        if (x.Deleted == 0 && y.Deleted == 0)
            return x with
            {
                Title = ProjectTitle(Events(x.Title!).Concat(Events(y.Title!))),
                Pin = ProjectPin(Events(x.Pin!).Concat(Events(y.Pin!))),
                Removed = x.Removed.Union(y.Removed).Order(StringComparer.Ordinal).ToArray()
            };
        if (x.Deleted == 0) return y;
        if (y.Deleted == 0) return x;
        return x with
        {
            Deleted = Math.Min(x.Deleted, y.Deleted), Purged = x.Purged || y.Purged,
            Seen = x.Seen.Intersect(y.Seen).Order(StringComparer.Ordinal).ToArray()
        };
    }

    internal static string EncodeState(SyncState state)
    {
        var encoded = JsonSerializer.Serialize(state, StateEncoding);
        if (Encoding.UTF8.GetByteCount(encoded) > 1_000_000) throw new InvalidDataException("Sync state exceeds limit.");
        return encoded;
    }

    private static bool Pinned(StoredConversation chat) =>
        chat.Payload.Element.TryGetProperty("isPinned", out var p) && p.ValueKind == JsonValueKind.True;

    internal static SyncState InitialState(string root, StoredConversation chat, bool publisher = false)
    {
        int d = publisher ? 1 : 0;
        return new(root, new(d, 0, false, chat.Title), new(d, 0, Pinned(chat)), 0, false, [], []);
    }
}
