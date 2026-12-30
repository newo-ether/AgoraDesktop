using System.Text.Json;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

internal sealed class SyncProjectionCache
{
    // The cache holds only immutable, validated projections. Its tickets live on this
    // connection, in the same transaction as edits. A rollback restores the old ticket,
    // never a match for a speculative projection. A second writer invalidates all tickets.
    internal sealed record ProjectedRow(string Local, SyncMessage Row, string? Plan, FileSlot[] Files);
    internal sealed record FileSlot(string Path, string Reference);
    private sealed record ProjectedRun(long Ticket, ProjectedRow[] Rows, long Weight);

    private readonly Dictionary<string, ProjectedRun> projectedRuns = new();
    private long projectionBytes, nextTicket, projectionVersion;
    private bool projectionReady;
    private const long ProjectionLimit = 128L * 1024 * 1024;

    private void EnsureProjectionIndex(SqliteTransaction tx)
    {
        if (!projectionReady || ScalarLong(tx,
                "SELECT count(*) FROM sqlite_temp_master WHERE name='verified_runs'") == 0)
        {
            Execute(tx, """
                CREATE TEMP TABLE verified_runs(
                    id TEXT PRIMARY KEY, root TEXT NOT NULL, owner TEXT NOT NULL, ticket INTEGER NOT NULL);
                CREATE INDEX temp.verified_owner ON verified_runs(owner,root);
                CREATE TEMP TRIGGER invalidate_new_message AFTER INSERT ON main.messages BEGIN
                    DELETE FROM verified_runs WHERE id=NEW.run_id;
                END;
                CREATE TEMP TRIGGER invalidate_message AFTER UPDATE ON main.messages BEGIN
                    DELETE FROM verified_runs WHERE id IN (OLD.run_id,NEW.run_id);
                END;
                CREATE TEMP TRIGGER invalidate_deleted_message AFTER DELETE ON main.messages BEGIN
                    DELETE FROM verified_runs WHERE id=OLD.run_id;
                END;
                CREATE TEMP TRIGGER invalidate_run AFTER UPDATE ON main.runs BEGIN
                    DELETE FROM verified_runs WHERE id IN (OLD.id,NEW.id);
                END;
                CREATE TEMP TRIGGER invalidate_deleted_run AFTER DELETE ON main.runs BEGIN
                    DELETE FROM verified_runs WHERE id=OLD.id;
                END;
                CREATE TEMP TRIGGER invalidate_identity AFTER UPDATE ON main.sync_nodes BEGIN
                    DELETE FROM verified_runs WHERE root IN (OLD.root,NEW.root);
                END;
                CREATE TEMP TRIGGER invalidate_removed_identity AFTER DELETE ON main.sync_nodes BEGIN
                    DELETE FROM verified_runs WHERE root=OLD.root;
                END;
                """);
            foreach (var (op, keys) in new[] { ("INSERT", "NEW.portable"), ("DELETE", "OLD.portable"),
                         ("UPDATE", "OLD.portable,NEW.portable") })
                Execute(tx, $"""
                    CREATE TEMP TRIGGER invalidate_detail_{op} AFTER {op} ON main.sync_details BEGIN
                        DELETE FROM verified_runs WHERE id IN
                            (SELECT m.run_id FROM sync_nodes n JOIN messages m ON m.id=n.local_id
                             WHERE n.portable IN ({keys}) AND n.kind=1);
                    END;
                    """);
            projectionReady = true;
        }
        var version = ScalarLong(tx, "PRAGMA main.data_version");
        if (version == projectionVersion) return;
        projectedRuns.Clear();
        projectionBytes = 0;
        projectionVersion = version;
    }

    internal sealed class ReusableRows
    {
        internal IReadOnlyList<ProjectedRow> Rows { get; }
        internal IReadOnlyList<string> Runs { get; }

        internal ReusableRows() : this([], []) { }

        internal ReusableRows(IReadOnlyList<ProjectedRow> rows, IReadOnlyList<string> runs)
        {
            Rows = rows;
            Runs = runs;
        }

        public string Missing(IEnumerable<StoredRun> runs) =>
            JsonSerializer.Serialize(runs.Select(r => r.Id).Except(Runs));
    }

    internal ReusableRows Reuse(SqliteTransaction tx, string root, string owner)
    {
        EnsureProjectionIndex(tx);
        var rows = new List<ProjectedRow>();
        var runs = new List<string>();
        using var cmd = Command(tx, "SELECT id,ticket FROM verified_runs WHERE root=$r AND owner=$id",
            ("$r", root), ("$id", owner));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string id = reader.GetString(0);
            if (!projectedRuns.TryGetValue(id, out var value) || value.Ticket != reader.GetInt64(1)) continue;
            runs.Add(id);
            rows.AddRange(value.Rows);
        }
        return new(rows, runs);
    }

    internal void RememberProjections(SqliteTransaction tx, string root, string owner,
        List<ProjectedRow> added, Dictionary<(int Kind, string Local), string> portable, HashSet<string> external)
    {
        if (added.Count == 0) return;
        var locals = portable.Where(p => p.Key.Kind == 0).ToDictionary(p => p.Value, p => p.Key.Local);
        foreach (var group in added.GroupBy(p => p.Row.RunId))
        {
            var id = locals[group.Key];
            if (external.Contains(id)) continue;
            var rows = group.ToArray();
            long weight = rows.Sum(p => 1024L + 2L * (p.Local.Length + p.Row.Text.Length +
                (p.Row.Detail?.Length ?? 0) + (p.Plan?.Length ?? 0) + (p.Row.Model?.Length ?? 0)) +
                p.Files.Sum(f => 256L + f.Path.Length * 2L));
            if (weight > ProjectionLimit) continue;
            if (projectedRuns.Remove(id, out var prior)) projectionBytes -= prior.Weight;
            while (projectionBytes + weight > ProjectionLimit)
            {
                var victim = projectedRuns.First();
                projectedRuns.Remove(victim.Key);
                projectionBytes -= victim.Value.Weight;
                Execute(tx, "DELETE FROM verified_runs WHERE id=$id", ("$id", victim.Key));
            }
            var ticket = ++nextTicket;
            Execute(tx, "INSERT OR REPLACE INTO verified_runs VALUES($id,$r,$o,$t)",
                ("$id", id), ("$r", root), ("$o", owner), ("$t", ticket));
            projectedRuns[id] = new(ticket, rows, weight);
            projectionBytes += weight;
        }
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object Value)[] values)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static long ScalarLong(SqliteTransaction tx, string sql)
    {
        using var command = Command(tx, sql);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Execute(SqliteTransaction tx, string sql, params (string Name, object Value)[] values)
    {
        using var command = Command(tx, sql, values);
        command.ExecuteNonQuery();
    }
}
