using Microsoft.Data.Sqlite;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncHistoryPolicy;
using static Agora.Storage.SyncMetadata;

namespace Agora.Storage;

internal static class SyncRootRows
{
    internal sealed record SyncEntry(string? Id, SyncState State, bool Paused, int Eviction, bool Empty);

    internal static SyncEntry? LookupSync(SqliteTransaction tx, string pair, string root)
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

    internal static SyncEntry OwnedSync(SqliteTransaction tx, string pair, string id)
    {
        CheckSyncId(pair);
        using var cmd = Command(tx, "SELECT root FROM sync_roots WHERE pair=$p AND conversation_id=$id",
            ("$p", pair), ("$id", id));
        if (cmd.ExecuteScalar() is not string root || LookupSync(tx, pair, root) is not { } entry)
            throw new InvalidOperationException("Missing sync grant.");
        return entry;
    }

    internal static string? AuthorizedOwner(SqliteTransaction tx, string pair, string root)
    {
        if (!CanSyncRoot(tx, pair, root)) return null;
        using var cmd = Command(tx, "SELECT conversation_id FROM sync_roots WHERE root=$root AND pair=$pair",
            ("$root", root), ("$pair", pair));
        return cmd.ExecuteScalar() as string;
    }

    internal static bool CanSyncRoot(SqliteTransaction tx, string pair, string root) =>
        ScalarLong(tx, """
            SELECT count(*) FROM sync_roots LEFT JOIN sync_states USING(root)
            WHERE root=$r AND (pair<>$p OR conversation_id IS NULL OR paused=1 OR eviction=1 OR json_extract(state,'$.deleted')>0)
            """, ("$r", root), ("$p", pair)) == 0;
}
