using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed record SyncItem(string Id, string Root, string Title, bool Paused, bool Evicted,
    long Deleted, bool Purged, bool Recovery, string? OtherTitle, string? Preview = null, bool ClockHold = false);

public sealed partial class SqliteConversationStore
{
    private const long TrashDuration = 30L * 24 * 60 * 60 * 1000;
    private readonly TimeProvider syncClock;
    private long SyncNow => syncClock.GetUtcNow().ToUnixTimeMilliseconds();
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
    private sealed record TitleCandidate(long D, long A, bool Manual, string Value, string? Other = null);
    private sealed record PinCandidate(long D, long A, bool Value);
    private sealed record SyncTitle(long D, long A, bool Manual, string Value, string? Other = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TitleCandidate[]? Candidates = null);
    private sealed record SyncPin(long D, long A, bool Value,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PinCandidate[]? Candidates = null);
    private sealed record SyncState(string Root, SyncTitle? Title, SyncPin? Pin, long Deleted,
        bool Purged, string[] Seen, string[] Removed);
    private sealed record SyncEntry(string? Id, SyncState State, bool Paused, int Eviction, bool Empty);

    private static SyncState ParseState(string root, string json)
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

    private static void CheckState(SyncState state)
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

    private static SyncState MergeState(SyncState x, SyncState y)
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

    private static string EncodeState(SyncState state)
    {
        var encoded = JsonSerializer.Serialize(state, StateEncoding);
        if (Encoding.UTF8.GetByteCount(encoded) > 1_000_000) throw new InvalidDataException("Sync state exceeds limit.");
        return encoded;
    }

    private static bool Pinned(StoredConversation chat) =>
        chat.Payload.Element.TryGetProperty("isPinned", out var p) && p.ValueKind == JsonValueKind.True;

    private static SyncState InitialState(string root, StoredConversation chat, bool publisher = false)
    {
        int d = publisher ? 1 : 0;
        return new(root, new(d, 0, false, chat.Title), new(d, 0, Pinned(chat)), 0, false, [], []);
    }

    private void SaveState(SqliteTransaction tx, SyncState state)
    {
        CheckState(state);
        Execute(tx, """
            INSERT INTO sync_states(root,state) VALUES($r,$s)
            ON CONFLICT(root) DO UPDATE SET state=excluded.state
            """, ("$r", state.Root), ("$s", EncodeState(state)));
        if (state.Purged)
            Execute(tx, "DELETE FROM sync_trash_clock WHERE root=$r", ("$r", state.Root));
        else if (state.Deleted > 0)
            Execute(tx, "INSERT OR IGNORE INTO sync_trash_clock VALUES($r,$ticks,0)",
                ("$r", state.Root), ("$ticks", SyncTicks));
    }

    private SyncEntry? LookupSync(SqliteTransaction tx, string pair, string root)
    {
        using var cmd = Command(tx, """
            SELECT pair,conversation_id,state,paused,eviction,empty FROM sync_roots
            LEFT JOIN sync_states USING(root) WHERE root=$r
            """, ("$r", root));
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        if (pair != row.GetString(0)) throw new InvalidDataException("Wrong sync relationship.");
        var id = Text(row, 1);
        if (Text(row, 2) is { } json)
        {
            var state = ParseState(root, json);
            if (id == null && state.Deleted == 0) return null;
            return new(id, state, row.GetBoolean(3), row.GetInt32(4), row.GetBoolean(5));
        }
        row.Close();
        if (id == null) return null;
        return new(id, InitialState(root, ReadConversation(tx, id, true)!), false, 0, false);
    }

    private SyncEntry OwnedSync(SqliteTransaction tx, string pair, string id)
    {
        CheckSyncId(pair);
        using var cmd = Command(tx, "SELECT root FROM sync_roots WHERE pair=$p AND conversation_id=$id",
            ("$p", pair), ("$id", id));
        if (cmd.ExecuteScalar() is not string root || LookupSync(tx, pair, root) is not { } entry)
            throw new InvalidOperationException("Missing sync grant.");
        return entry;
    }

    public bool CanSyncRoot(string pair, string root)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            return CanSyncRoot(tx, pair, root);
        }
    }

    private bool CanSyncRoot(SqliteTransaction tx, string pair, string root) =>
        ScalarLong(tx, """
            SELECT count(*) FROM sync_roots LEFT JOIN sync_states USING(root)
            WHERE root=$r AND (pair<>$p OR conversation_id IS NULL OR paused=1 OR eviction=1 OR json_extract(state,'$.deleted')>0)
            """, ("$r", root), ("$p", pair)) == 0;

    // An explicit rename supersedes both concurrent candidates even when the
    // user keeps the currently visible candidate. Automated titles cannot do so.
    private bool RecordLocalFields(SqliteTransaction tx, string id, string? title, bool? pin, bool manual = true)
    {
        using var cmd = Command(tx, "SELECT pair FROM sync_roots WHERE conversation_id=$id", ("$id", id));
        if (cmd.ExecuteScalar() is not string pair) return true;
        var entry = OwnedSync(tx, pair, id);
        if (entry.State.Deleted > 0 || entry.Eviction != 0 || entry.Empty) return false;
        var t = entry.State.Title!;
        var p = entry.State.Pin!;
        if (title != null)
        {
            if (!manual && t.Manual) return false;
            t = new(t.D + 1, t.A, manual, title);
        }
        if (pin != null) p = new(p.D + 1, p.A, pin.Value);
        SaveState(tx, entry.State with { Title = t, Pin = p });
        return true;
    }

    public void ResolveSyncTitle(string pair, string id, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            var entry = OwnedSync(tx, pair, id);
            if (entry.State.Title is not { Other: not null } t || (t.Value != title && t.Other != title) ||
                !RecordLocalFields(tx, id, title, null))
                throw new InvalidOperationException("Stale sync conflict.");
            Execute(tx, "UPDATE conversations SET title=$t,data_changed_at=max(data_changed_at,$now) WHERE id=$id",
                ("$t", title), ("$id", id), ("$now", SyncNow));
            CommitChange(tx, id);
        }
    }

    public bool CanSendSyncState(string pair, string root, string state)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            return ScalarLong(tx, """
                SELECT count(*) FROM sync_roots LEFT JOIN sync_states USING(root)
                WHERE pair=$p AND root=$r AND ifnull(paused,0)=0 AND ifnull(eviction,0)<>1
                AND (state IS NULL OR state=$s)
                AND (conversation_id IS NOT NULL OR json_extract(state,'$.deleted')>0)
                """, ("$p", pair), ("$r", root), ("$s", state)) == 1;
        }
    }

    public IReadOnlyDictionary<string, string> ReadSyncStates(string pair)
    {
        CheckSyncId(pair);
        ExpireSyncTrash(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, """
                SELECT root,state,title,json_extract(payload,'$.isPinned') FROM sync_roots
                LEFT JOIN sync_states USING(root) LEFT JOIN conversations ON conversations.id=conversation_id
                WHERE pair=$pair AND ifnull(paused,0)=0 AND ifnull(eviction,0)<>1
                AND (conversation_id IS NOT NULL OR json_extract(state,'$.deleted')>0) ORDER BY root
                """, ("$pair", pair));
            using var reader = cmd.ExecuteReader();
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                string root = reader.GetString(0);
                result.Add(root, Text(reader, 1) ?? EncodeState(new(root, new(0, 0, false, reader.GetString(2)),
                    new(0, 0, !reader.IsDBNull(3) && reader.GetBoolean(3)), 0, false, [], [])));
            }
            return result;
        }
    }

    public IReadOnlyList<SyncItem> ListSyncItems(string pair)
    {
        CheckSyncId(pair);
        ExpireSyncTrash(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, """
                SELECT ifnull(conversation_id,''), root, ifnull(title,''), ifnull(paused,0), ifnull(eviction,0),
                    ifnull(json_extract(state,'$.deleted'),0), ifnull(json_extract(state,'$.purged'),0), 0,
                    json_extract(state,'$.title.other'),NULL,ticks,elapsed
                FROM sync_roots LEFT JOIN sync_states USING(root) LEFT JOIN conversations ON conversations.id=conversation_id
                LEFT JOIN sync_trash_clock USING(root)
                WHERE pair=$p AND (conversation_id IS NOT NULL OR json_extract(state,'$.deleted')>0)
                UNION ALL
                SELECT c.id,r.root,c.title,0,0,0,0,1,NULL,
                    (SELECT substr(json_extract(m.payload,'$.text'),1,200)
                     FROM messages m WHERE m.conversation_id=c.id AND length(json_extract(m.payload,'$.text'))>0
                     ORDER BY m.timestamp,m.run_sequence,m.id LIMIT 1),NULL,NULL
                FROM sync_recovery rec
                JOIN conversations c ON c.id=rec.conversation_id JOIN sync_roots r USING(root)
                WHERE r.pair=$p
                """, ("$p", pair));
            using var r = cmd.ExecuteReader();
            var result = new List<SyncItem>();
            while (r.Read())
                result.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetInt32(4) == 1,
                    r.GetInt64(5), r.GetBoolean(6), r.GetBoolean(7), Text(r, 8), Text(r, 9),
                    !r.IsDBNull(10) && ClockHold(r.GetInt64(5), r.GetInt64(10), r.GetInt64(11))));
            return result;
        }
    }
}
