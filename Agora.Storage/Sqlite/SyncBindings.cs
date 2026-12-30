using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncRootRows;

namespace Agora.Storage;

internal static class SyncBindings
{
    internal sealed record SyncBinding(string Portable, byte[] Commitment);

    internal static string FreshSyncId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    internal static void AddBinding(SqliteTransaction tx, string root, string conversationId,
        int kind, string local, string portable, byte[] commitment) =>
        Execute(tx, """
            INSERT INTO sync_nodes(root,conversation_id,kind,local_id,portable,commitment)
            VALUES($root,$conversation,$kind,$id,$portable,$commitment)
            """, ("$root", root), ("$conversation", conversationId), ("$kind", kind),
            ("$id", local), ("$portable", portable), ("$commitment", commitment));

    internal static Dictionary<(int Kind, string Local), SyncBinding> ReadBindings(SqliteTransaction tx, string root,
        List<StoredMessage>? changed = null)
    {
        const string select = "SELECT kind,local_id,portable,commitment FROM sync_nodes WHERE root=$root";
        using var cmd = changed == null ? Command(tx, select, ("$root", root)) :
            Command(tx, select + " AND kind=0 UNION ALL " + select +
                " AND kind=1 AND local_id IN (SELECT value FROM json_each($ids))",
                ("$root", root), ("$ids", JsonSerializer.Serialize(changed.Select(m => m.Id))));
        using var reader = cmd.ExecuteReader();
        var map = new Dictionary<(int, string), SyncBinding>();
        while (reader.Read()) map.Add((reader.GetInt32(0), reader.GetString(1)),
            new SyncBinding(reader.GetString(2), (byte[])reader[3]));
        return map;
    }

    private static string RelinkRoot(string pair, string prior) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"agora/1/relink/{pair}/{prior}")));

    // The FK to the local conversation drops the link on deletion or replacement.
    // The original sync_roots row remains retired and can never admit a packet.
    internal static List<(string Root, string Id)> Detached(SqliteTransaction tx, string? id)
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

    internal static void MoveBindings(SqliteTransaction tx, string old, string root)
    {
        Execute(tx, "UPDATE sync_nodes SET root=$r WHERE root=$old", ("$r", root), ("$old", old));
        Execute(tx, """
            UPDATE sync_members SET root=$r,member=CASE WHEN member=$old THEN $r ELSE member END WHERE root=$old
            """, ("$r", root), ("$old", old));
    }

    internal const string Renewal = "a607a001";

    private static string GrantPrefix(string pair, string old) =>
        old.StartsWith(Renewal, StringComparison.Ordinal) ? old[..56] : Renewal + RelinkRoot(pair, old)[..48];

    internal static string NextGrant(SqliteTransaction tx, string pair, string old)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE root=$r AND pair=$p",
                ("$r", old), ("$p", pair)) == 0) return RelinkRoot(pair, old);
        uint counter = old.StartsWith(Renewal, StringComparison.Ordinal) ? Convert.ToUInt32(old[56..], 16) : 0;
        return GrantPrefix(pair, old) + checked(counter + 1u).ToString("x8");
    }

    internal sealed record PriorGrant(string Root, string Id, bool Active);

    internal static PriorGrant? RelinkTarget(SqliteTransaction tx, string pair, string incoming)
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
}
