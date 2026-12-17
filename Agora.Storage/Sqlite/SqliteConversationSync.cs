using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;

namespace Agora.Storage;

public sealed partial class SqliteConversationStore
{
    // A sync root names one explicit grant to one pair. Nulling its owner permanently
    // retires the incarnation, including when an archive replaces the local graph.
    public IReadOnlyDictionary<string, string> SharedSync(string pair)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction(deferred: true);
            var grants = ReadGrants(tx, pair);
            tx.Commit();
            return grants;
        }
    }

    private Dictionary<string, string> ReadGrants(SqliteTransaction tx, string pair)
    {
        using var cmd = Command(tx, """
            SELECT conversation_id,root FROM sync_roots
            WHERE pair=$pair AND conversation_id IS NOT NULL ORDER BY root
            """, ("$pair", pair));
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    public string ShareSync(string pair, string conversationId)
    {
        CheckSyncId(pair);
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            if (ReadConversation(tx, conversationId) is null)
                throw new InvalidOperationException("Conversation no longer exists.");
            if (!ReadGrants(tx, pair).TryGetValue(conversationId, out string? root))
            {
                root = FreshSyncId();
                GrantSync(tx, pair, root, conversationId);
            }
            CaptureText(tx, root, conversationId);
            tx.Commit();
            return root;
        }
    }

    public void UnshareSync(string pair, string conversationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        RetireSync(pair, conversationId);
    }

    public void ForgetSync(string pair) => RetireSync(pair, null);

    private void RetireSync(string pair, string? conversationId)
    {
        CheckSyncId(pair);
        lock (gate)
        {
            using var tx = connection.BeginTransaction();
            Execute(tx, """
                DELETE FROM sync_nodes WHERE root IN (
                    SELECT root FROM sync_roots WHERE pair=$pair AND conversation_id IS NOT NULL
                    AND ($id IS NULL OR conversation_id=$id))
                """, ("$pair", pair), ("$id", conversationId));
            Execute(tx, """
                UPDATE sync_roots SET conversation_id=NULL WHERE pair=$pair AND conversation_id IS NOT NULL
                    AND ($id IS NULL OR conversation_id=$id)
                """, ("$pair", pair), ("$id", conversationId));
            tx.Commit();
        }
    }

    private void GrantSync(SqliteTransaction tx, string pair, string root, string conversationId)
    {
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE conversation_id=$id",
                ("$id", conversationId)) != 0)
            throw new SyncUnavailableException("This conversation is already shared with another device pair.");
        if (ScalarLong(tx, "SELECT count(*) FROM sync_roots WHERE pair=$pair AND conversation_id IS NOT NULL",
                ("$pair", pair)) >= 128)
            throw new SyncUnavailableException("A pair can share up to 128 text chats.");
        Execute(tx, "INSERT INTO sync_roots(root,pair,conversation_id) VALUES($root,$pair,$id)",
            ("$root", root), ("$pair", pair), ("$id", conversationId));
    }

    // The full graph is the durable source of pending additions. The portable
    // identities are committed before the caller can sign or send a snapshot.
    public IReadOnlyList<SyncChat> ExportSync(string pair)
    {
        var snapshots = new List<SyncChat>();
        foreach (var (id, root) in SharedSync(pair))
        {
            lock (gate)
            {
                using var tx = connection.BeginTransaction();
                if (ScalarLong(tx, """
                    SELECT count(*) FROM sync_roots WHERE root=$root AND pair=$pair AND conversation_id=$id
                    """, ("$root", root), ("$pair", pair), ("$id", id)) == 0) continue;
                try
                {
                    var chat = CaptureText(tx, root, id);
                    tx.Commit();
                    snapshots.Add(chat);
                }
                catch (SyncUnavailableException)
                {
                    // A busy or unsupported root must not block unrelated roots. The
                    // caller can compare SharedSync with exported roots to show pending.
                }
            }
        }
        return snapshots;
    }

    private sealed class SyncUnavailableException(string message) : InvalidOperationException(message);

    private sealed record SyncBinding(string Portable, byte[] Commitment);

    private static string FreshSyncId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static byte[] Commitment<T>(T value) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value));

    private void AddBinding(SqliteTransaction tx, string root, string conversationId,
        int kind, string local, string portable, byte[] commitment) =>
        Execute(tx, """
            INSERT INTO sync_nodes(root,conversation_id,kind,local_id,portable,commitment)
            VALUES($root,$conversation,$kind,$id,$portable,$commitment)
            """, ("$root", root), ("$conversation", conversationId), ("$kind", kind),
            ("$id", local), ("$portable", portable), ("$commitment", commitment));

    private Dictionary<(int Kind, string Local), SyncBinding> ReadBindings(SqliteTransaction tx, string root)
    {
        using var cmd = Command(tx, """
            SELECT kind,local_id,portable,commitment FROM sync_nodes WHERE root=$root
            """, ("$root", root));
        using var reader = cmd.ExecuteReader();
        var map = new Dictionary<(int, string), SyncBinding>();
        while (reader.Read()) map.Add((reader.GetInt32(0), reader.GetString(1)),
            new SyncBinding(reader.GetString(2), (byte[])reader[3]));
        return map;
    }

    private SyncChat CaptureText(SqliteTransaction tx, string root, string id)
    {
        var chat = ReadConversation(tx, id) ?? throw new SyncUnavailableException("Conversation no longer exists.");
        var metadata = chat.Payload.Element;
        if ((metadata.TryGetProperty("origin", out var origin) && origin.ToString() != "user") ||
            (metadata.TryGetProperty("parentConversationId", out var parent) && parent.ValueKind != JsonValueKind.Null) ||
            (metadata.TryGetProperty("taskId", out var task) && task.ValueKind != JsonValueKind.Null))
            throw new SyncUnavailableException("Choose a user chat without linked agent or task ownership.");
        if (ScalarLong(tx, "SELECT count(*) FROM runs WHERE conversation_id=$id", ("$id", id)) > 256 ||
            ScalarLong(tx, "SELECT count(*) FROM messages WHERE conversation_id=$id", ("$id", id)) > 512)
            throw new SyncUnavailableException("Text sync supports at most 256 runs and 512 messages per chat.");

        var runs = ReadRuns(tx, id);
        if (runs.Any(run => run.IsLive))
            throw new SyncUnavailableException("Wait for generation to finish before sharing.");
        if (runs.Any(run => run.Payload.Element.TryGetProperty("legacyAmbiguous", out var marker) &&
                marker.ValueKind != JsonValueKind.False))
            throw new SyncUnavailableException("Cannot share imported history with ambiguous generations.");
        var rows = ReadMessages(tx, id);
        if (rows.Count == 0) throw new SyncUnavailableException("Send a text message before sharing.");
        var map = ReadBindings(tx, root);
        var portable = map.ToDictionary(kv => kv.Key, kv => kv.Value.Portable);
        foreach (var run in runs)
            if (!portable.ContainsKey((0, run.Id))) portable.Add((0, run.Id), FreshSyncId());
        foreach (var row in rows)
            if (!portable.ContainsKey((1, row.Id))) portable.Add((1, row.Id), FreshSyncId());
        if (portable.Count != runs.Count + rows.Count)
            throw new SyncUnavailableException("Shared history was removed. Stop sharing before creating a new copy.");

        void Bind<T>(int kind, string local, T value)
        {
            var seal = Commitment(value);
            if (map.TryGetValue((kind, local), out var stored))
            {
                if (!seal.AsSpan().SequenceEqual(stored.Commitment))
                    throw new SyncUnavailableException("Shared history changed. Stop sharing before creating a new copy.");
            }
            else AddBinding(tx, root, id, kind, local, portable[(kind, local)], seal);
        }

        var outgoingRuns = runs.Select(run =>
        {
            var entry = new SyncRun(portable[(0, run.Id)],
                run.ParentRunId is null ? null : portable[(0, run.ParentRunId)],
                (int)run.Status, run.StartedAt, run.EndedAt!.Value);
            Bind(0, run.Id, entry);
            return entry;
        }).OrderBy(run => run.Id, StringComparer.Ordinal).ToArray();
        var outgoingMessages = rows.Select(row =>
        {
            var entry = new SyncMessage(portable[(1, row.Id)],
                row.ParentId is null ? null : portable[(1, row.ParentId)], portable[(0, row.RunId)],
                row.RunSequence, (int)row.Role, (int)row.Status, row.Timestamp, PlainText(row), row.ModelName);
            Bind(1, row.Id, entry);
            return entry;
        }).OrderBy(row => row.Id, StringComparer.Ordinal).ToArray();
        var result = new SyncChat(root, chat.Title, outgoingRuns, outgoingMessages);
        try { ValidateSyncChat(result); }
        catch (InvalidDataException e) { throw new SyncUnavailableException(e.Message); }
        return result;
    }

    private static string PlainText(StoredMessage row)
    {
        var payload = row.Payload.Element;
        static bool Present(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null => false,
            JsonValueKind.String => !string.IsNullOrEmpty(value.GetString()),
            JsonValueKind.Array => value.GetArrayLength() > 0,
            _ => true
        };
        static bool HasAttachments(JsonElement value)
        {
            if (!Present(value)) return false;
            // The desktop composer emits encoded {"items":[]} even for a text-only send.
            if (value.ValueKind != JsonValueKind.String) return true;
            try
            {
                using var document = JsonDocument.Parse(value.GetString()!);
                return document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("items", out var items) ||
                    items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 0;
            }
            catch (JsonException) { return true; }
        }
        static bool Restricted(JsonElement block) =>
            block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("type", out var type) ||
            type.ToString() is not ("answer" or "thinking" or "thought" or "error" or "text") ||
            block.EnumerateObject().Any(field => field.Name.StartsWith("tool", StringComparison.Ordinal)
                && Present(field.Value));

        if (row.Id.StartsWith("compact_", StringComparison.Ordinal) ||
            row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
            row.Id.StartsWith("result_", StringComparison.Ordinal) ||
            payload.EnumerateObject().Any(field => field.Name == "attachmentMeta"
                ? HasAttachments(field.Value)
                : field.Name is "toolCallJson" or "toolCall" or "images" or "draftAttachments" or "subagentReceipts"
                    or "source" && Present(field.Value)) ||
            payload.TryGetProperty("segments", out var segments) && Present(segments) &&
                (segments.ValueKind != JsonValueKind.Array || segments.EnumerateArray().Any(Restricted)) ||
            !payload.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            throw new SyncUnavailableException("Choose a plain text chat without attachments, tools or automation.");
        return text.GetString()!;
    }
}
