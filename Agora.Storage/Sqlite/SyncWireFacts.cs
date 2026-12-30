using System.Text.Json;
using System.Security.Cryptography;
using Agora.Runtime.Sync;
using static Agora.Storage.SyncMessageDetails;
using SyncUnavailableException = Agora.Storage.SqliteConversationStore.SyncUnavailableException;

namespace Agora.Storage;

internal static class SyncWireFacts
{
    // Retain the original v4 commitment byte sequence when enriching a text grant.
    internal static byte[] Commitment<T>(T value)
    {
        // Preserve the existing JSON representation, including escaping and property order.
        // Stream large seals through the serializer's pooled writer instead of copying the
        // entire serialized object into a second, short-lived array.
        static byte[] Digest<TValue>(TValue item, bool large)
        {
            if (!large) return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(item));
            using var hash = SHA256.Create();
            using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            JsonSerializer.Serialize(sink, item);
            sink.FlushFinalBlock();
            return hash.Hash!;
        }

        return value is SyncMessage m
            ? Digest(new { m.Id, m.ParentId, m.RunId, m.Sequence, m.Role, m.Status, m.Timestamp, m.Text, m.Model },
                m.Text.Length >= 16384)
            : Digest(value, value is string { Length: >= 16384 });
    }

    // The seal covers the whole detail, but only the attachment references are
    // immutable between two projections of one message. A real text-only
    // edit can be reissued as a new generation without reauthorizing files.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, HashSet<string>> MediaByDetail = new();

    internal static IReadOnlySet<string> MediaReferences(string? wire) =>
        wire == null ? new HashSet<string>() : MediaByDetail.GetValue(wire, ParseMediaReferences);

    private static HashSet<string> ParseMediaReferences(string wire)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        if (wire is null) return references;
        try
        {
            using var document = JsonDocument.Parse(wire);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new SyncUnavailableException("A previously shared attachment changed.", "media");
            static void AddArtifacts(JsonElement parent, string property, HashSet<string> target)
            {
                if (!parent.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array) return;
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("path", out var path) &&
                        path.ValueKind == JsonValueKind.String)
                        target.Add(path.GetString()!);
            }
            if (root.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                foreach (var image in images.EnumerateArray())
                    if (image.ValueKind == JsonValueKind.String) references.Add(image.GetString()!);
            if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
                foreach (var segment in segments.EnumerateArray())
                    if (segment.ValueKind == JsonValueKind.Object) AddArtifacts(segment, "toolImages", references);
            if (root.TryGetProperty("attachmentMeta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (item.TryGetProperty("originalUri", out var uri) && uri.ValueKind == JsonValueKind.String)
                        references.Add(uri.GetString()!);
                    AddArtifacts(item, "imageArtifacts", references);
                }
            return references;
        }
        catch (JsonException)
        {
            throw new SyncUnavailableException("A previously shared attachment changed.", "media");
        }
    }

    internal static SyncMessage MessageFact(StoredMessage row, string key, string? parent, string owner, bool full) =>
        new(key, parent, owner, row.RunSequence, (int)row.Role, (int)row.Status, row.Timestamp,
            full ? HistoryText(row) : PlainText(row), row.ModelName);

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
