using Agora.Runtime;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

namespace Agora.Storage;

// The store owns the connection and notifications. Each target gets a new transaction.
public sealed class ConversationRecovery
{
    private readonly object gate;
    private readonly SqliteConnection db;
    private readonly Action<string> publish;

    internal ConversationRecovery(object gate, SqliteConnection db, Action<string> publish)
    {
        this.gate = gate;
        this.db = db;
        this.publish = publish;
    }

    private SqliteCommand Query(SqliteTransaction tx, string sql, params (string Name, object? Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return cmd;
    }

    private string? Family(SqliteTransaction tx, string selected)
    {
        using var cmd = Query(tx, """
            SELECT r.id FROM conversations c JOIN conversations r ON r.id =
                CASE WHEN json_extract(c.payload,'$.origin')='subagent'
                     THEN json_extract(c.payload,'$.parentConversationId') ELSE c.id END
            WHERE c.id=$id AND c.id NOT IN sync_hidden AND r.id NOT IN sync_hidden
                AND json_extract(r.payload,'$.origin') IS NOT 'subagent'
            """, ("$id", selected));
        return cmd.ExecuteScalar() as string;
    }

    public (string? Root, List<string> Children) ReadFamily(string selected)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            var root = Family(tx, selected);
            if (root == null) return (null, []);
            using var cmd = Query(tx, """
                SELECT id FROM conversations WHERE json_extract(payload,'$.origin')='subagent'
                    AND json_extract(payload,'$.parentConversationId')=$root AND id NOT IN sync_hidden
                ORDER BY rowid
                """, ("$root", root));
            using var reader = cmd.ExecuteReader();
            List<string> children = [];
            while (reader.Read()) children.Add(reader.GetString(0));
            return (root, children);
        }
    }

    public bool RecoverOrphan(RunRecoverySnapshot expected, long at)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return Validate(expected.ConversationId, expected.ConversationId, null, at, live => live == expected);
    }

    // Ownership validation is synchronous and must not wait for a mailbox or perform I/O.
    public bool Validate(string selected, string id, string? family, long at, Func<RunRecoverySnapshot?, bool> admit)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            var root = Family(tx, id);
            if (family != null && (family != root || family == id || Family(tx, selected) != family)) return false;
            if (family == null && selected != id) return false;
            using var cmd = Query(tx, """
                SELECT r.id,r.current_pass,r.status FROM runs r
                WHERE r.conversation_id=$id AND r.active_slot=1 AND r.conversation_id NOT IN sync_hidden
                """, ("$id", id));
            RunRecoverySnapshot? live = null;
            using (var reader = cmd.ExecuteReader())
                if (reader.Read()) live = new(id, reader.GetString(0), reader.GetInt32(1), (RunStatus)reader.GetInt32(2));
            if (!admit(live)) return false;
            if (live != null) Interrupt(tx, live, at);
            bool repaired = root != null && root != id && RepairStatus(tx, id, live != null, at);
            if (!repaired && live == null) return false;
            tx.Commit();
            publish(id);
            return true;
        }
    }

    private void Interrupt(SqliteTransaction tx, RunRecoverySnapshot run, long at)
    {
        using var stop = Query(tx, """
            UPDATE runs SET status=3,active_slot=NULL,ended_at=$at,end_reason=2,checkpoint_at=max(checkpoint_at,$at)
            WHERE id=$id AND conversation_id=$c AND current_pass=$pass AND status=$status AND active_slot=1
            """, ("$at", at), ("$id", run.RunId), ("$c", run.ConversationId), ("$pass", run.Pass), ("$status", (int)run.Status));
        if (stop.ExecuteNonQuery() != 1) throw new InvalidOperationException("Recovery target changed.");
        using var rows = Query(tx, """
            SELECT id,status,payload FROM messages WHERE conversation_id=$c AND run_id=$r AND role=1
            """, ("$c", run.ConversationId), ("$r", run.RunId));
        List<(string Id, StoredMessageStatus Status, string Payload)> changes = [];
        using (var reader = rows.ExecuteReader())
        {
            while (reader.Read())
            {
                var status = (StoredMessageStatus)reader.GetInt32(1);
                var payload = new JsonObjectPayload(reader.GetString(2));
                var patched = StopIncompleteTools(payload);
                var next = status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.Transcribing or
                    StoredMessageStatus.ToolCalling ? StoredMessageStatus.Stopped : status;
                if (next == status && payload == patched) continue;
                changes.Add((reader.GetString(0), next, patched.Json));
            }
        }
        foreach (var change in changes)
        {
            using var update = Query(tx, "UPDATE messages SET status=$status,payload=$p WHERE id=$id",
                ("$status", (int)change.Status), ("$p", change.Payload), ("$id", change.Id));
            update.ExecuteNonQuery();
        }
        using var cleanup = Query(tx, """
            DELETE FROM run_selections WHERE conversation_id=$c AND NOT EXISTS (
                SELECT 1 FROM runs WHERE conversation_id=$c AND id=run_selections.child_id
                    AND parent_run_id IS run_selections.parent_id);
            UPDATE conversations SET data_changed_at=max(data_changed_at+1,$at) WHERE id=$c;
            """, ("$c", run.ConversationId), ("$at", at));
        cleanup.ExecuteNonQuery();
    }

    private bool RepairStatus(SqliteTransaction tx, string id, bool interrupted, long at)
    {
        string? status = interrupted ? "failed" : LatestStatus(tx, id);
        if (status == null) return false;
        // The immediate transaction protects both the status projection and this conditional write.
        using var cmd = Query(tx, """
            UPDATE conversations SET payload=json_set(payload,'$.subagentResultStatus',$state),
                data_changed_at=max(data_changed_at+1,$at)
            WHERE id=$id AND json_extract(payload,'$.subagentResultStatus') IS NOT $state
            """, ("$id", id), ("$state", status), ("$at", at));
        return cmd.ExecuteNonQuery() == 1;
    }

    private string? LatestStatus(SqliteTransaction tx, string id)
    {
        // Choose the newest ordinary Run before testing eligibility. Ties and synthetic
        // old result IDs have no ordering proof and must leave the cached status intact.
        using var cmd = Query(tx, """
            WITH recent AS (
                SELECT r.id,r.status,r.started_at,r.end_reason,r.payload FROM runs r
                WHERE r.conversation_id=$id AND EXISTS (
                    SELECT 1 FROM messages m WHERE m.run_id=r.id AND m.role=1 AND substr(m.id,1,8)<>'compact_')
                ORDER BY r.started_at DESC LIMIT 2)
            SELECT CASE WHEN r.end_reason=2 THEN 'failed'
                        WHEN r.status=2 AND m.status=4 THEN 'completed'
                        WHEN r.status=3 AND m.status=5 THEN 'stopped'
                        WHEN r.status=4 AND m.status=6 THEN 'failed' END
            FROM recent r JOIN messages m ON m.run_id=r.id JOIN conversations c ON c.id=$id
            WHERE r.started_at=(SELECT max(started_at) FROM recent)
              AND (SELECT count(*) FROM recent WHERE started_at=r.started_at)=1
              AND coalesce(json_extract(r.payload,'$.legacyAmbiguous'),0)=0
              AND m.role=1 AND substr(m.id,1,8)<>'compact_'
              AND m.run_sequence=(SELECT max(run_sequence) FROM messages WHERE run_id=r.id AND role=1)
              AND (json_extract(c.payload,'$.subagentResultId') IS NULL OR EXISTS (
                  SELECT 1 FROM messages old JOIN runs prev ON old.run_id=prev.id
                  WHERE old.id=json_extract(c.payload,'$.subagentResultId') AND old.role=1
                  AND old.conversation_id=$id AND coalesce(json_extract(prev.payload,'$.legacyAmbiguous'),0)=0
                  AND (prev.id=r.id OR prev.started_at<r.started_at)))
            """, ("$id", id));
        return cmd.ExecuteScalar() as string;
    }
    internal static JsonObjectPayload StopIncompleteTools(JsonObjectPayload payload)
    {
        var root = JsonNode.Parse(payload.Json)!.AsObject();
        if (root["segments"] is not JsonArray segments) return payload;
        bool changed = false;
        foreach (var segment in segments.OfType<JsonObject>())
        {
            if (segment["type"]?.ToString() != "tool") continue;
            var state = segment["toolState"]?.ToString();
            if (state is "succeeded" or "empty" or "failed" or "stopped" or "background_running") continue;
            segment["toolState"] = "stopped";
            changed = true;
        }
        return changed ? new JsonObjectPayload(root.ToJsonString()) : payload;
    }
}
