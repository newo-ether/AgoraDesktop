using static Agora.Storage.SyncMetadata;
using static Agora.Storage.SyncHistoryPolicy;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed record SyncItem(string Id, string Root, string Title, bool Paused, bool Evicted,
    long Deleted, bool Purged, bool Recovery, string? OtherTitle, string? Preview = null, bool ClockHold = false);

public sealed partial class SqliteConversationStore
{
    private readonly TimeProvider syncClock;
    private long SyncNow => syncClock.GetUtcNow().ToUnixTimeMilliseconds();
    private sealed record SyncEntry(string? Id, SyncState State, bool Paused, int Eviction, bool Empty);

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

    private volatile NewChatPolicy newChatPolicy = new(null, null, false, false);
    public NewChatPolicy NewChatSync => newChatPolicy;
    public event Action? NewChatPolicyChanged;

    public void ConfigureNewChatSync(NewChatPolicy policy)
    {
        if (policy.Pair != null) CheckSyncId(policy.Pair);
        lock (gate)
        {
            if (newChatPolicy == policy) return;
            newChatPolicy = policy;
        }
        NewChatPolicyChanged?.Invoke();
    }

    // Only ordinary composer owners participate. Imported, scheduled and agent-created
    // roots cannot inherit a foreground user's sharing preference.
    public static bool IsNewChatDraft(string owner) => owner == "new-chat" ||
        owner.Length == 74 && owner.StartsWith("web-", StringComparison.Ordinal) &&
        owner.EndsWith("-draft", StringComparison.Ordinal) && owner.AsSpan(4, 64).IndexOfAnyExcept("0123456789ABCDEF") < 0;

    public ComposerDraft ChooseNewChatSync(string owner, string pair, long? epoch = null, CancellationToken token = default)
    {
        if (!IsNewChatDraft(owner)) throw new ArgumentException("Expected a new chat draft.");
        return UpdateComposerDraft(owner, draft =>
        {
            token.ThrowIfCancellationRequested();
            if (epoch != null && epoch != CaptureDraftEpoch(owner) || !newChatPolicy.Allows(pair))
                throw new SyncScopeChangedException();
            return draft with { SyncPair = pair, ExplicitSyncChoice = true };
        });
    }

    public string? ActiveSyncRoot(string pair, string id)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            using var cmd = Command(tx, "SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id=$id AND conversation_id NOT IN sync_hidden",
                ("$pair", pair), ("$id", id));
            return cmd.ExecuteScalar() as string;
        }
    }

    private void AdmitNewChatScope(SqliteTransaction tx, string conversationId, DraftConsumption consumption)
    {
        if (!IsNewChatDraft(consumption.Owner)) return;
        var draft = ReadComposerDraft(tx, consumption.Owner);
        var pair = consumption.SyncPair ?? "";
        if (!newChatPolicy.Allows(pair) || (draft.SyncPair ?? "") != pair)
            throw new SyncScopeChangedException();
        if (pair.Length > 0) GrantNewSync(tx, newChatPolicy.Pair!, conversationId);
    }
}
