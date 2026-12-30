using static Agora.Storage.StoredPayloadFields;
using static Agora.Storage.SyncWireFacts;
using static Agora.Storage.SyncTraceCompatibility;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncHistoryPolicy;
using System.Text.Json.Nodes;
using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    public bool CanReceiveFull(string pair, string root)
    {
        CheckSyncId(pair);
        CheckSyncId(root);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            if (!CanSyncRoot(tx, pair, root)) return false;
            using var cmd = Command(tx, """
                SELECT pair,conversation_id,EXISTS(SELECT 1 FROM sync_full WHERE root=$r)
                FROM sync_roots WHERE root=$r
                """, ("$r", root));
            using var reader = cmd.ExecuteReader();
            if (reader.Read()) return reader.GetString(0) == pair && !reader.IsDBNull(1) && reader.GetBoolean(2);
            reader.Close();
            if (root.StartsWith(Renewal, StringComparison.Ordinal))
            {
                try { RelinkTarget(tx, pair, root); }
                catch (InvalidDataException) { return false; }
            }
            return true;
        }
    }

    private Dictionary<string, (string Wire, byte[] Seal)> ReadDetails(SqliteTransaction tx, string root, string member, string runIds)
    {
        using var cmd = Command(tx, """
            SELECT d.portable,d.wire,d.commitment FROM sync_details d
            JOIN sync_nodes n ON n.portable=d.portable
            JOIN messages m ON m.id=n.local_id
            WHERE n.root=$r AND n.kind=1 AND m.conversation_id=$member
                AND m.run_id IN (SELECT value FROM json_each($runs))
            """, ("$r", root), ("$member", member), ("$runs", runIds));
        using var reader = cmd.ExecuteReader();
        var details = new Dictionary<string, (string, byte[])>(StringComparer.Ordinal);
        while (reader.Read()) details.Add(reader.GetString(0), (reader.GetString(1), (byte[])reader[2]));
        return details;
    }

    // Keep the original validated representation, including the other encoder's JSON
    // escaping. Only reuse it while the local projection still matches the seal.
    private void RememberDetail(SqliteTransaction tx, string portable, string wire, string? local, string text) =>
        Execute(tx, "INSERT INTO sync_details(portable,wire,commitment) VALUES($p,$w,$c)",
            ("$p", portable), ("$w", wire),
            ("$c", HasTracePlaceholder(text, local) ? TraceSeal(text, local) : Commitment(local)));

    private void UpgradeDetail(SqliteTransaction tx, SyncMessage row, string? local)
    {
        // Preserve only the previous commitment. The original masked message
        // may still be in flight after a revision or deletion erased its wire.
        var digest = Commitment(row);
        Execute(tx, """
            INSERT OR IGNORE INTO sync_prior_facts(portable,commitment)
            SELECT portable,commitment FROM sync_nodes WHERE portable=$p AND commitment<>$c
            """, ("$p", row.Id), ("$c", digest));
        Execute(tx, "UPDATE sync_nodes SET commitment=$c WHERE portable=$p",
            ("$c", digest), ("$p", row.Id));
        if (row.Detail is null) return;
        Execute(tx, """
            INSERT INTO sync_details(portable,wire,commitment) VALUES($p,$w,$c)
            ON CONFLICT(portable) DO UPDATE SET wire=excluded.wire,commitment=excluded.commitment
            """, ("$p", row.Id), ("$w", row.Detail),
            ("$c", HasTracePlaceholder(row.Text, local) ? TraceSeal(row.Text, local) : Commitment(local)));
    }

    // A removed or replaced branch keeps its opaque binding to block resurrection,
    // but no longer needs a second copy of the deleted message's private content.
    private void EraseStaleSyncDetails(SqliteTransaction tx, string conversationId, string? replaced = null) =>
        Execute(tx, """
            DELETE FROM sync_details WHERE portable IN (
                SELECT n.portable FROM sync_roots r JOIN sync_nodes n ON n.root=r.root
                WHERE r.conversation_id=$id AND n.kind=1 AND (n.local_id=$old OR
                    NOT EXISTS (SELECT 1 FROM messages WHERE id=n.local_id AND conversation_id=$id)))
            """, ("$id", conversationId), ("$old", replaced));

    private bool UsePublishedTrace(SqliteTransaction tx, StoredMessage row, bool call, ref SyncMessage fact,
        ref string? detail, byte[] commitment, (string Wire, byte[] Seal) saved, bool allowUpgrade)
    {
        var raw = fact with { Detail = detail };
        var baseline = PriorDetail(saved.Wire) == saved.Wire ? PriorDetail(detail) : detail;
        if (!MatchesTrace(tx, row, call, ref fact, baseline, commitment, saved.Seal)) return false;
        if (allowUpgrade && (fact.Text != raw.Text || saved.Wire != detail) &&
            CanEnrichTrace(fact with { Detail = saved.Wire }, raw, call))
        {
            UpgradeDetail(tx, raw, detail);
            fact = raw with { Detail = null };
        }
        else detail = allowUpgrade ? saved.Wire : PriorDetail(saved.Wire);
        return true;
    }

    // Patching an array with SQLite json_patch would replace every segment,
    // stripping local-only metadata even from untouched fields. Keep that data
    // local and only overlay verified fields at their exact original index.
    private JsonObject EnrichLocalTrace(SqliteTransaction tx, string id, string local, JsonObject projected)
    {
        using var cmd = Command(tx, "SELECT payload FROM messages WHERE conversation_id=$c AND id=$id",
            ("$c", id), ("$id", local));
        if (cmd.ExecuteScalar() is not string json) throw new InvalidDataException("Missing trace to enrich.");
        var original = JsonNode.Parse(json)!.AsObject();
        bool embedded = original["attachmentMeta"] is JsonValue && projected["attachmentMeta"] != null;
        bool legacy = original["segments"] == null && original["toolCallJson"] is JsonValue && projected["segments"] != null;
        if (embedded) original["attachmentMeta"] = JsonNode.Parse(original["attachmentMeta"]!.GetValue<string>());
        if (legacy) original["segments"] = JsonNode.Parse(original["toolCallJson"]!.GetValue<string>());
        Merge(original, projected);
        if (embedded) original["attachmentMeta"] = original["attachmentMeta"]?.ToJsonString();
        if (legacy)
        {
            original["toolCallJson"] = original["segments"]?.ToJsonString();
            original.Remove("segments");
        }
        return original;

        static void Merge(JsonObject target, JsonObject fields)
        {
            foreach (var (key, value) in fields)
            {
                if (target[key] is JsonObject obj && value is JsonObject source) Merge(obj, source);
                else if (target[key] is JsonArray array && value is JsonArray incoming && array.Count == incoming.Count)
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonObject item && incoming[i] is JsonObject next) Merge(item, next);
                        else array[i] = incoming[i]?.DeepClone();
                    }
                else target[key] = value?.DeepClone();
            }
        }
    }

    // Local only. Pin the unfiltered values so a later change from one sensitive
    // value to another cannot be mistaken for the same old placeholder.
    private static byte[] TraceSeal(string text, string? detail) => Commitment(new { Trace = 1, text, detail });

    private bool MatchesTrace(SqliteTransaction tx, StoredMessage row, bool hasResult, ref SyncMessage fact,
        string? detail, byte[] published, byte[] saved)
    {
        bool sameDetail = Commitment(detail).AsSpan().SequenceEqual(saved);
        bool sameFact = Commitment(fact).AsSpan().SequenceEqual(published);
        if (sameDetail && sameFact && !HasTracePlaceholder(fact.Text, detail)) return true;

        var local = TraceSeal(fact.Text, detail);
        if (local.AsSpan().SequenceEqual(saved))
        {
            if (sameFact) return true;
            fact = fact with { Text = "[redacted]" };
            return Commitment(fact).AsSpan().SequenceEqual(published);
        }

        var original = fact;
        if (!sameDetail || !sameFact)
        {
            bool call = row.Role == StoredMessageRole.Model && hasResult && !row.Payload.Element.TryGetProperty("syncHistory", out _);
            if ((call || row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
                row.Id.StartsWith("result_", StringComparison.Ordinal) || ProtocolResult(row)) && LegacyFiltered(fact.Text))
                original = fact with { Text = "[redacted]" };
            if (!Commitment(original).AsSpan().SequenceEqual(published) ||
                !Commitment(LegacyDetail(detail)).AsSpan().SequenceEqual(saved)) return false;
        }
        Execute(tx, "UPDATE sync_details SET commitment=$seal WHERE portable=$id", ("$seal", local), ("$id", fact.Id));
        fact = original;
        return true;
    }

    public sealed record AnswerBinding(string Root, string Wire, string Local, string Conversation, bool Imported, bool UserVideo = false);

    // Resolve the exact active message, never a peer-supplied path or an entire history snapshot.
    public AnswerBinding? AnswerMediaBinding(string pair, string message, string? root = null, bool userVideo = false)
    {
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            const string query = """
                SELECT n.root,n.portable,n.local_id,m.conversation_id,
                    CASE WHEN m.run_id GLOB 'peer_*' THEN 1
                         WHEN $role=0 AND json_extract(m.payload,'$.syncHistory')=1 THEN 1 ELSE 0 END
                FROM sync_nodes n JOIN messages m ON m.id=n.local_id
                JOIN sync_roots r ON r.root=n.root JOIN sync_full f ON f.root=r.root
                JOIN sync_states s ON s.root=r.root
                WHERE r.pair=$pair AND r.conversation_id IS NOT NULL AND s.paused=0 AND s.eviction=0
                AND s.empty=0 AND m.role=$role AND n.kind=1 AND
                """;
            using var cmd = root == null
                ? Command(tx, query + " n.local_id=$id AND n.root IN (SELECT root FROM sync_roots WHERE pair=$pair)",
                    ("$pair", pair), ("$id", message))
                : Command(tx, query + " n.portable=$id AND n.root=$r", ("$pair", pair), ("$id", message), ("$r", root));
            cmd.Parameters.AddWithValue("$role", userVideo ? 0 : 1);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var result = new AnswerBinding(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetBoolean(4), userVideo);
            reader.Close();
            return CanSyncRoot(tx, pair, result.Root) ? result : null;
        }
    }
}
