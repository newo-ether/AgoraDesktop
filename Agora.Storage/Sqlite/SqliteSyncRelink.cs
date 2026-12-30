using static Agora.Storage.SyncMetadata;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    private static string RelinkRoot(string pair, string prior) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"agora/1/relink/{pair}/{prior}")));

    // The FK to the local conversation drops the link on deletion or replacement.
    // The original sync_roots row remains retired and can never admit a packet.
    private List<(string Root, string Id)> Detached(SqliteTransaction tx, string? id)
    {
        using var cmd = Command(tx, """
            SELECT m.root,m.conversation_id FROM sync_members m JOIN sync_roots r USING(root)
            JOIN sync_full USING(root) WHERE r.conversation_id IS NULL AND m.root=m.member
            AND ($id IS NULL OR m.conversation_id=$id)
            """, ("$id", id));
        using var reader = cmd.ExecuteReader();
        var result = new List<(string, string)>();
        while (reader.Read()) result.Add((reader.GetString(0), reader.GetString(1)));
        return result;
    }
    private void MoveBindings(SqliteTransaction tx, string old, string root)
    {
        Execute(tx, "UPDATE sync_nodes SET root=$r WHERE root=$old", ("$r", root), ("$old", old));
        Execute(tx, """
            UPDATE sync_members SET root=$r,member=CASE WHEN member=$old THEN $r ELSE member END WHERE root=$old
            """, ("$r", root), ("$old", old));
    }
    private const string Renewal = "a607a001";

    private static string GrantPrefix(string pair, string old) =>
        old.StartsWith(Renewal, StringComparison.Ordinal) ? old[..56] : Renewal + RelinkRoot(pair, old)[..48];

    private string NextGrant(SqliteTransaction tx, string pair, string old)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE root=$r AND pair=$p",
                ("$r", old), ("$p", pair)) == 0) return RelinkRoot(pair, old);
        uint counter = old.StartsWith(Renewal, StringComparison.Ordinal) ? Convert.ToUInt32(old[56..], 16) : 0;
        return GrantPrefix(pair, old) + checked(counter + 1u).ToString("x8");
    }

    private sealed record PriorGrant(string Root, string Id, bool Active);

    private PriorGrant? RelinkTarget(string pair, string incoming)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            return RelinkTarget(tx, pair, incoming);
        }
    }

    private PriorGrant? RelinkTarget(SqliteTransaction tx, string pair, string incoming)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE root=$r", ("$r", incoming)) != 0) return null;
        if (incoming.StartsWith(Renewal, StringComparison.Ordinal))
        {
            using var cmd = Command(tx, """
                SELECT root, conversation_id FROM sync_roots JOIN sync_full USING(root)
                WHERE pair=$p AND (conversation_id IS NOT NULL OR EXISTS
                    (SELECT 1 FROM sync_members m WHERE m.root=sync_roots.root AND m.member=m.root))
                """, ("$p", pair));
            using var rows = cmd.ExecuteReader();
            PriorGrant? match = null;
            while (rows.Read())
            {
                var root = rows.GetString(0);
                if (!incoming.StartsWith(GrantPrefix(pair, root), StringComparison.Ordinal)) continue;
                if (match != null || rows.IsDBNull(1)) throw new InvalidDataException("Stopped or ambiguous sync grant.");
                match = new(root, rows.GetString(1), true);
            }
            rows.Close();
            if (match != null)
            {
                if (!CanSyncRoot(tx, pair, match.Root) ||
                    string.CompareOrdinal(incoming, NextGrant(tx, pair, match.Root)) < 0)
                    throw new InvalidDataException("Inactive or stale sync grant.");
                return match;
            }
        }
        var old = Detached(tx, null).SingleOrDefault(p => RelinkRoot(pair, p.Root) == incoming);
        if (old.Root == null) return null;
        if (NextGrant(tx, pair, old.Root) != incoming) throw new InvalidDataException("Stopped sync grant.");
        return new(old.Root, old.Id, false);
    }

    private void AdoptGrant(SqliteTransaction tx, string pair, string root, PriorGrant prior)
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
