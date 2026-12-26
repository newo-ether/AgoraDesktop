using System.Text.Json;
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

    private static bool ProtocolResult(StoredMessage row)
    {
        var data = row.Payload.Element;
        return row.Role == StoredMessageRole.User && row.ParentId != null &&
            data.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array &&
            segments.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Object &&
                s.TryGetProperty("type", out var type) && type.ToString() == "tool" &&
                s.TryGetProperty("toolResult", out var result) && result.ValueKind == JsonValueKind.String);
    }

    private static string HistoryText(StoredMessage row)
    {
        var data = row.Payload.Element;
        return data.TryGetProperty("text", out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()! : "";
    }

    private static string? ExportDetail(StoredMessage row, Func<string, string?> messageId, Func<string, string> file,
        bool targets = false)
    {
        var body = JsonObject.Create(row.Payload.Element)!;
        if (body["segments"] == null && body["toolCallJson"] is JsonValue tools &&
            tools.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw))
            body["segments"] = JsonNode.Parse(raw);
        if (body["attachmentMeta"] is JsonValue metadata && metadata.TryGetValue<string>(out var json))
            body["attachmentMeta"] = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json);
        if (row.ConsumedAtPass is > 0) body["consumedAtPass"] = row.ConsumedAtPass;
        if (row.Id.StartsWith("compact_", StringComparison.Ordinal)) body["kind"] = "compact";
        else if (row.Id.StartsWith("tool_", StringComparison.Ordinal)) body["kind"] = "tool";
        else if (row.Id.StartsWith("result_", StringComparison.Ordinal) ||
            body["syncHistory"] is null && ProtocolResult(row)) body["kind"] = "result";
        else body.Remove("kind");
        var detail = new DetailMapper(false, messageId, file, targets).Project(body);
        return detail.Count == 0 ? null : detail.ToJsonString();
    }

    private static JsonObject ReadDetail(string wire)
    {
        try
        {
            var body = JsonNode.Parse(wire, documentOptions: new JsonDocumentOptions
                { MaxDepth = 16, AllowDuplicateProperties = false }) as JsonObject;
            return body ?? throw new InvalidDataException("Expected a message detail object.");
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid message detail.", error); }
    }

    private static string SyncRowPrefix(SyncMessage row, JsonObject input) => input["kind"] switch
    {
        null => "",
        JsonValue kind when kind.TryGetValue<string>(out var text) => text switch
        {
            "tool" when row.Role == 1 => "tool_",
            "compact" when row.Role == 1 => "compact_",
            "result" when row.Role == 0 => "result_",
            _ => throw new InvalidDataException("Invalid message kind.")
        },
        _ => throw new InvalidDataException("Invalid message kind.")
    };

    // Both directions pass through the same typed projection. No deserialized peer
    // object can become a native payload, a file path or an execution capability.
    private sealed class DetailMapper(bool incoming, Func<string, string?> messageId, Func<string, string> file,
        bool targets = false)
    {
        private static InvalidDataException Bad() => new("Invalid or unavailable synced message detail.");

        private static string Text(JsonNode? node) =>
            node is JsonValue field && field.TryGetValue<string>(out var text) ? text : throw Bad();

        private static long Number(JsonNode node, long maximum = int.MaxValue)
        {
            if (node is not JsonValue field) throw Bad();
            long number = field.TryGetValue<long>(out var value) ? value :
                field.TryGetValue<int>(out var integer) ? integer : throw Bad();
            return number >= 0 && number <= maximum ? number : throw Bad();
        }

        private static JsonArray Items(JsonNode node, Func<JsonNode, JsonNode> map)
        {
            if (node is not JsonArray array || array.Count > 8192) throw Bad();
            var result = new JsonArray();
            foreach (var item in array) result.Add(map(item ?? throw Bad()));
            return result;
        }

        private JsonNode? Unknown()
        {
            if (incoming) throw Bad();
            return null;
        }

        private static JsonObject Copy(JsonNode node, Func<string, JsonNode, JsonNode?> map)
        {
            if (node is not JsonObject source) throw Bad();
            var target = new JsonObject();
            foreach (var (key, value) in source)
            {
                if (value is null) continue;
                var converted = map(key, value);
                if (converted is not null) target.Add(key, converted);
            }
            return target;
        }

        public JsonObject Project(JsonObject body)
        {
            var result = Copy(body, (key, value) => key switch
            {
                "kind" => Text(value),
                "thoughts" or "thoughtTitle" => Text(value),
                "thoughtTimeMs" => Number(value, long.MaxValue),
                "tokenCount" or "consumedAtPass" => Number(value),
                "generationDurationMs" when targets => Number(value, long.MaxValue),
                _ when targets && TraceCounts.Contains(key) => Number(value),
                "segments" => Items(value, Segment),
                "images" => Items(value, image => JsonValue.Create(file(Text(image)))!),
                "attachmentMeta" => Copy(value, (name, item) => name == "items" ? Items(item, Attachment) : Unknown()),
                _ => Unknown()
            });
            foreach (string key in new[] { "images", "segments", "thoughts", "thoughtTitle", "tokenCount", "consumedAtPass" })
            {
                if (result[key] is JsonArray { Count: 0 } || result[key] is JsonValue v &&
                    (v.TryGetValue<string>(out var text) && text.Length == 0 || v.TryGetValue<long>(out var n) && n == 0))
                    result.Remove(key);
            }
            if (result["attachmentMeta"]?["items"] is not JsonArray { Count: > 0 } items) result.Remove("attachmentMeta");
            else foreach (var item in items)
                if (item?["image_index"]?.GetValue<long>() > (result["images"]?.AsArray().Count ?? 0)) throw Bad();
            return result;
        }

        private JsonObject Attachment(JsonNode source)
        {
            var result = Copy(source, (key, value) => key switch
            {
                "type" or "text_content" => Text(value),
                "transcription" => Text(value),
                "unavailable" => value.GetValue<bool>(),
                "file_name" => FileName(Text(value)),
                "mime_type" => Text(value),
                "originalUri" => file(Text(value)),
                "file_size" => Number(value, long.MaxValue),
                "page_count" => Number(value, 8192),
                "image_index" or "pixel_width" or "pixel_height" => Number(value),
                "imageArtifacts" => Items(value, Artifact),
                _ => Unknown()
            });
            if (Text(result["type"]) is not ("image" or "video" or "pdf" or "file" or "audio")) throw Bad();
            if (incoming) result["storage"] = "app_private";
            return result;
        }

        private string FileName(string name)
        {
            string display = name.Replace('\\', '/').Split('/')[^1];
            if (incoming && display != name) throw Bad();
            if (display.Contains(':') || display.Contains('\0') || display is "." or "..") throw Bad();
            return display;
        }

        private JsonObject Artifact(JsonNode source)
        {
            var result = Copy(source, (key, value) => key switch
            {
                "path" => file(Text(value)),
                "mimeType" => Text(value),
                "sizeBytes" => Number(value, SyncFileLimit),
                "policyVersion" => Number(value) >= 0 ? 0 : throw Bad(),
                "width" or "height" => Number(value),
                "unavailable" when !value.GetValue<bool>() => false,
                _ => Unknown()
            });
            string mime = Text(result["mimeType"]);
            if (result["path"] == null || result["sizeBytes"] == null ||
                mime.Length > 128 || !mime.StartsWith("image/", StringComparison.Ordinal)) throw Bad();
            return result;
        }

        private JsonObject Segment(JsonNode source)
        {
            string type = Text(source["type"]);
            if (!incoming && type == "hosted_tool") type = "tool";
            if (!incoming && type == "thinking") type = "thought";
            if (!incoming && type == "text") type = "answer";
            if (type is not ("answer" or "thought" or "tool" or "citation" or "transcription" or "error"))
                throw Bad();
            var result = Copy(source, (key, value) => key switch
            {
                "type" => type,
                "content" => Text(value),
                "toolName" or "toolDisplayName" or "toolCallId" or "toolResultText" or "toolResult" or
                    "toolTranscription" or "errorCode" => Text(value),
                "toolArgs" or "toolStructuredResult" => Text(value),
                "toolTarget" when targets => Text(value),
                "durationMs" => Number(value, long.MaxValue),
                "toolState" => Text(value) is "succeeded" or "empty" or "failed" or "stopped"
                    ? Text(value) : incoming ? throw Bad() : "stopped",
                "toolRoundId" => messageId(Text(value)) ?? throw Bad(),
                "toolImages" => Items(value, Artifact),
                _ => Unknown()
            });
            if (incoming && type == "tool" && result["toolName"]?.GetValue<string>() is
                "openai_search" or "deepseek_search" or "gemini_google_search" or "gemini_code_execution")
                result["type"] = "hosted_tool";
            return result;
        }
    }
}
