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
    private string? RelinkTarget(string pair, string incoming)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE root=$r", ("$r", incoming)) != 0) return null;
            return Detached(tx, null).SingleOrDefault(p => RelinkRoot(pair, p.Root) == incoming).Id;
        }
    }
}
