using Agora.Runtime.Sync;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncMediaFiles;
using static Agora.Storage.SyncMessageDetails;
using static Agora.Storage.SyncWireFacts;

namespace Agora.Storage;

internal static class SyncMediaRows
{
    internal static Dictionary<string, long> ReadSizes(SqliteTransaction tx, string root)
    {
        using var cmd = Command(tx, """
            SELECT hash,max(size) FROM sync_media JOIN sync_nodes USING(portable)
            WHERE root=$r GROUP BY hash
            """, ("$r", root));
        using var reader = cmd.ExecuteReader();
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read()) sizes.Add(reader.GetString(0), reader.GetInt64(1));
        return sizes;
    }

    // The typed reference stays in the immutable wire. Its length survives
    // eviction of the bytes and is forgotten with that exact message.
    internal static void SaveSizes(SqliteTransaction tx, SyncChat chat, HashSet<string>? hidden = null)
    {
        if (chat.Blobs is not { Count: > 0 }) return;
        var blobs = chat.Blobs.ToDictionary(b => b.Hash);
        foreach (var row in chat.Messages)
        {
            if (hidden?.Contains(row.Id) == true || row.Detail is null) continue;
            foreach (string reference in MediaReferences(row.Detail))
            {
                if (!blobs.TryGetValue(MediaHash(reference), out var file))
                    throw new InvalidDataException("Undeclared attachment.");
                Execute(tx, """
                    INSERT INTO sync_media(portable,hash,size) VALUES($id,$hash,$size)
                    ON CONFLICT(portable,hash) DO UPDATE SET size=excluded.size
                    WHERE excluded.size>=0 AND size<>excluded.size AND (size=-1 OR $verified)
                    """, ("$id", row.Id), ("$hash", file.Hash), ("$size", file.Size), ("$verified", file.Path != ""));
            }
        }
    }

    // Pair each local file with its original typed slot, independent of JSON
    // property order. Tool arguments and user text are never path authorities.
    private static bool MapMedia(JsonObject body, JsonObject other, Func<string, string?, string?> map)
    {
        bool changed = false;
        void Field(JsonNode? node, JsonNode? peer, string key)
        {
            if (node?[key] is JsonValue path && map(path.GetValue<string>(), peer?[key]?.GetValue<string>()) is { } next)
            {
                node[key] = next;
                changed = true;
            }
        }
        static JsonNode? At(JsonNode? list, int index) => list is JsonArray array && index < array.Count ? array[index] : null;
        void Artifacts(JsonNode? local, JsonNode? remote)
        {
            if (local is not JsonArray items) return;
            for (int i = 0; i < items.Count; i++) Field(items[i], At(remote, i), "path");
        }
        if (body["images"] is JsonArray images)
            for (int i = 0; i < images.Count; i++)
                if (images[i] is JsonValue path &&
                    map(path.GetValue<string>(), At(other["images"], i)?.GetValue<string>()) is { } next)
                {
                    images[i] = next;
                    changed = true;
                }
        if (body["segments"] is JsonArray segments)
            for (int i = 0; i < segments.Count; i++)
                Artifacts(segments[i]?["toolImages"], At(other["segments"], i)?["toolImages"]);
        if (body["attachmentMeta"]?["items"] is JsonArray items)
            for (int i = 0; i < items.Count; i++)
            {
                var peer = At(other["attachmentMeta"]?["items"], i);
                Field(items[i], peer, "originalUri");
                Artifacts(items[i]?["imageArtifacts"], peer?["imageArtifacts"]);
            }
        return changed;
    }

    internal static string? ProjectBoundDetail(StoredMessage row, Func<string, string?> messageId,
        OutgoingFiles files, string? previous, bool targets)
    {
        if (previous == null)
            return ExportDetail(row, messageId, files.Map, targets);
        bool hasPaths = false;
        var raw = ExportDetail(row, messageId, path =>
        {
            hasPaths = true;
            return path;
        }, targets);
        if (raw == null) return null;
        if (!hasPaths)
        {
            // Keep the stored-wire parse boundary, including duplicate-key checks.
            _ = ReadDetail(previous);
            return raw;
        }
        var body = ReadDetail(raw);
        return MapMedia(body, ReadDetail(previous), files.Map) ? body.ToJsonString() : raw;
    }

    internal static bool RepairSyncMedia(SqliteTransaction tx, string id, string local, JsonObject mapped, IncomingFiles files)
    {
        using var cmd = Command(tx, "SELECT payload FROM messages WHERE id=$m AND conversation_id=$c",
            ("$m", local), ("$c", id));
        if (cmd.ExecuteScalar() is not string json) throw new InvalidDataException("Missing attachment owner.");
        var body = JsonNode.Parse(json)!.AsObject();
        bool embedded = body["attachmentMeta"] is JsonValue;
        bool legacy = body["segments"] == null && body["toolCallJson"] is JsonValue;
        if (embedded) body["attachmentMeta"] = Embedded(body["attachmentMeta"]!);
        if (legacy) body["segments"] = Embedded(body["toolCallJson"]!);
        if (!MapMedia(body, mapped, files.Repair)) return false;
        if (embedded) body["attachmentMeta"] = body["attachmentMeta"]?.ToJsonString();
        if (legacy)
        {
            body["toolCallJson"] = body["segments"]?.ToJsonString();
            body.Remove("segments");
        }
        Execute(tx, "UPDATE messages SET payload=$p WHERE id=$m AND conversation_id=$c",
            ("$p", body.ToJsonString()), ("$m", local), ("$c", id));
        return true;

        static JsonNode? Embedded(JsonNode field) => field.GetValue<string>() is { } text &&
            !string.IsNullOrWhiteSpace(text) ? JsonNode.Parse(text) : null;
    }
}
