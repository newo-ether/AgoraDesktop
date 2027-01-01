using Microsoft.Data.Sqlite;
using static Agora.Storage.SqliteStatements;

namespace Agora.Storage;

// Proofs never authorize a transfer. A native write removes the fence in the same transaction.
public sealed class SyncProofStore
{
    private readonly ConversationWriter writer;
    internal SyncProofStore(ConversationWriter writer) => this.writer = writer;

    internal static IEnumerable<string> Schema()
    {
        yield return "CREATE TABLE sync_proofs(root TEXT PRIMARY KEY NOT NULL, pair TEXT NOT NULL, fence TEXT NOT NULL, headers TEXT NOT NULL)";
        yield return "CREATE INDEX sync_proof_owner ON sync_members(conversation_id,root)";
        foreach (var op in new[] { "INSERT", "UPDATE", "DELETE" })
        {
            string[] rows = op == "INSERT" ? ["NEW"] : op == "DELETE" ? ["OLD"] : ["OLD", "NEW"];
            string Trigger(string table, string roots, string guard = "") =>
                $"CREATE TRIGGER proof_{table}_{op} AFTER {op} ON {table} {guard}BEGIN DELETE FROM sync_proofs WHERE root IN ({roots}); END";
            foreach (string table in new[] { "sync_roots", "sync_full", "sync_nodes", "sync_members", "sync_states", "sync_recovery" })
            {
                var guard = op == "UPDATE" && table == "sync_states"
                    ? "WHEN OLD.root<>NEW.root OR OLD.state<>NEW.state OR OLD.paused<>NEW.paused OR OLD.empty<>NEW.empty OR OLD.eviction<>NEW.eviction "
                    : "";
                yield return Trigger(table, string.Join(",", rows.Select(r => r + ".root")), guard);
            }
            foreach (string table in new[] { "sync_details", "sync_media", "sync_prior_facts" })
            {
                var keys = string.Join(",", rows.Select(r => r + ".portable"));
                yield return Trigger(table, $"SELECT root FROM sync_nodes WHERE portable IN ({keys})");
            }
            foreach (string table in new[] { "conversations", "messages", "runs" })
            {
                var owners = string.Join(",", rows.Select(r => table == "conversations"
                    ? $"{r}.id,json_extract({r}.payload,'$.parentConversationId')" : $"{r}.conversation_id"));
                yield return Trigger(table, $"SELECT root FROM sync_members WHERE conversation_id IN ({owners})");
            }
        }
    }

    private T InTransaction<T>(Func<SqliteTransaction, T> work, bool deferred = false)
    {
        lock (writer.Gate)
        {
            using var tx = writer.Connection.BeginTransaction(deferred: deferred);
            var result = work(tx);
            tx.Commit();
            return result;
        }
    }

    // Null means there is no authorized local owner. A first incoming offer can
    // still be eligible, so the protocol checks receive permission independently.
    public bool? GenerationActive(string pair, string root)
    {
        SyncHistoryPolicy.CheckSyncId(pair);
        SyncHistoryPolicy.CheckSyncId(root);
        return InTransaction<bool?>(tx =>
            SyncRootRows.AuthorizedOwner(tx, pair, root) is { } id
                ? ConversationRows.HasLiveRun(tx, id) : null, deferred: true);
    }

    public string? Read(string pair, string root) => InTransaction(tx =>
    {
        using var command = Command(tx, "SELECT headers FROM sync_proofs WHERE root=$r AND pair=$p",
            ("$r", root), ("$p", pair));
        return command.ExecuteScalar() as string;
    }, deferred: true);

    public string Arm(string pair, string root) => InTransaction(tx =>
    {
        string fence = Guid.NewGuid().ToString("N");
        Execute(tx, "INSERT OR REPLACE INTO sync_proofs VALUES($r,$p,$f,'')",
            ("$r", root), ("$p", pair), ("$f", fence));
        return fence;
    });

    public bool Seal(string pair, string root, string fence, string headers) => InTransaction(tx =>
        Execute(tx, "UPDATE sync_proofs SET headers=$h WHERE root=$r AND pair=$p AND fence=$f " +
            "AND EXISTS(SELECT 1 FROM sync_members WHERE root=$r AND member=$r)",
            ("$h", headers), ("$r", root), ("$p", pair), ("$f", fence)) == 1);
}
