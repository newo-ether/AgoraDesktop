using Microsoft.Data.Sqlite;
using SyncUnavailableException = Agora.Storage.SqliteConversationStore.SyncUnavailableException;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncBindings;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncMetadata;
using static Agora.Storage.SyncRootRows;

namespace Agora.Storage;

// The injected clock is shared by metadata and trash aging. All writes require the caller’s transaction.
internal sealed class SyncMetadataRows(TimeProvider syncClock)
{
    internal long SyncNow => syncClock.GetUtcNow().ToUnixTimeMilliseconds();

    internal void SaveState(SqliteTransaction tx, SyncState state)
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

    // An explicit rename supersedes both concurrent candidates even when the
    // user keeps the currently visible candidate. Automated titles cannot do so.
    internal bool RecordLocalFields(SqliteTransaction tx, string id, string? title, bool? pin, bool manual = true)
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

    // The system timestamp is monotonic across process restarts. A lower value
    // means a reboot. Only credit time since that boot, never a wall-clock gap.
    internal long SyncTicks => syncClock.GetElapsedTime(0, syncClock.GetTimestamp()).Ticks / TimeSpan.TicksPerMillisecond;

    private static long TrashAge(long previous, long elapsed, long ticks) =>
        elapsed + Math.Min(TrashDuration - elapsed, ticks >= previous ? ticks - previous : ticks);

    internal bool ClockHold(long deleted, long previous, long elapsed)
    {
        var wallAge = SyncNow - deleted;
        var age = TrashAge(previous, elapsed, SyncTicks);
        return Math.Abs(wallAge - age) >= 86_400_000 || (wallAge >= TrashDuration) != (age >= TrashDuration);
    }

    // Both restore and expiry use the original deadline AND locally proven elapsed time.
    // Old databases have no proof. Start their timer on first observation.
    internal bool TrashDue(SqliteTransaction tx, SyncState state)
    {
        long ticks = SyncTicks;
        using var cmd = Command(tx, "SELECT ticks,elapsed FROM sync_trash_clock WHERE root=$r", ("$r", state.Root));
        using var reader = cmd.ExecuteReader();
        bool known = reader.Read();
        long age = known ? TrashAge(reader.GetInt64(0), reader.GetInt64(1), ticks) : 0;
        reader.Close();
        if (age >= TrashDuration && SyncNow >= state.Deleted + TrashDuration) return true;
        Execute(tx, """
            INSERT INTO sync_trash_clock VALUES($r,$ticks,$age)
            ON CONFLICT(root) DO UPDATE SET ticks=excluded.ticks,elapsed=excluded.elapsed
            """, ("$r", state.Root), ("$ticks", ticks), ("$age", age));
        return false;
    }

    // The first accepted input and its grant share the caller's write transaction.
    // The active generation is exported only once its terminal state is committed.
    internal void GrantNewSync(SqliteTransaction tx, string pair, string conversationId)
    {
        CheckSyncId(pair);
        var root = FreshSyncId();
        GrantSync(tx, pair, root, conversationId);
        Execute(tx, "INSERT INTO sync_full(root) VALUES($r)", ("$r", root));
    }

    internal void GrantSync(SqliteTransaction tx, string pair, string root, string conversationId, bool publisher = true)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE conversation_id=$id",
                ("$id", conversationId)) != 0)
            throw new SyncUnavailableException("This conversation is already shared with another device pair.");
        Execute(tx, "INSERT INTO sync_roots(root,pair,conversation_id) VALUES($root,$pair,$id)",
            ("$root", root), ("$pair", pair), ("$id", conversationId));
        SaveState(tx, InitialState(root, ReadConversation(tx, conversationId)!, publisher));
    }

    // Record only explicitly deleted portable identities. In-place edits reissue
    // identities on capture and must never be interpreted as a branch deletion.
    internal bool RecordBranchRemoval(SqliteTransaction tx, string id, HashSet<string> removed, bool empty)
    {
        using var cmd = Command(tx, "SELECT pair FROM sync_roots WHERE conversation_id=$id", ("$id", id));
        if (cmd.ExecuteScalar() is not string pair) return false;
        var entry = OwnedSync(tx, pair, id);
        var state = entry.State;
        var deleted = ReadBindings(tx, state.Root)
            .Where(kv => kv.Key.Kind == 1 && removed.Contains(kv.Key.Local))
            .Select(kv => kv.Value.Portable);
        SaveState(tx, state with { Removed = state.Removed.Union(deleted).Order(StringComparer.Ordinal).ToArray() });
        if (empty) Execute(tx, "UPDATE sync_states SET empty=1 WHERE root=$r", ("$r", state.Root));
        return true;
    }

    internal void AdoptGrant(SqliteTransaction tx, string pair, string root, PriorGrant prior)
    {
        SyncState? state = null;
        if (prior.Active)
        {
            state = OwnedSync(tx, pair, prior.Id).State;
            Execute(tx, "DELETE FROM sync_states WHERE root=$r", ("$r", prior.Root));
            Execute(tx, "UPDATE sync_roots SET conversation_id=NULL WHERE root=$r", ("$r", prior.Root));
        }
        GrantSync(tx, pair, root, prior.Id, publisher: false);
        Execute(tx, "INSERT INTO sync_full(root) VALUES($r)", ("$r", root));
        MoveBindings(tx, prior.Root, root);
        if (state != null) SaveState(tx, state with { Root = root });
    }
}
