using static Agora.Execution.WebBrowserJson;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal static class WebUiMedia
{
    private static IEnumerable<JsonElement> Details(StoredMessage row) => ToolCards.Parts(row).Where(ToolCards.IsDetail);

    private static IEnumerable<JsonElement> Items(JsonElement value, string key) =>
        Value(value, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    internal static string? MediaReference(StoredMessage row, string[] parts, int index)
    {
        if (parts.Length == 6 && parts[2] == "message-attachments" && row.Role == StoredMessageRole.User)
        {
            if (index < 0 || index >= 512 + 64) return null;
            var images = Items(row.Payload.Element, "images").Take(512).ToArray();
            if (index < images.Length)
                return images[index].ValueKind == JsonValueKind.String ? images[index].GetString() : null;
            var entry = FileEntries(AttachmentMetadata(row)).ElementAtOrDefault(index - images.Length);
            return OpenAiChatContext.IsFileReference(entry) && Text(entry, "type") == "image"
                ? Text(entry, "originalUri") : null;
        }
        if (parts.Length == 7 && parts[2] == "tool-images" && row.Role == StoredMessageRole.Model &&
            int.TryParse(parts[5], out int position) && position >= 0)
        {
            var detail = Details(row).ElementAtOrDefault(position);
            if (!ToolCards.IsTool(detail) || index < 0) return null;
            var image = Items(detail, "toolImages").ElementAtOrDefault(index);
            return Value(image, "unavailable").ValueKind == JsonValueKind.True ? null : Text(image, "path");
        }
        return null;
    }

    internal static List<JsonElement> AttachmentMetadata(StoredMessage row)
    {
        var metadata = new List<JsonElement>();
        if (Text(row.Payload.Element, "attachmentMeta") is { Length: > 0 } json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                metadata.AddRange(Items(document.RootElement, "items").Take(64).Select(item => item.Clone()));
            }
            catch (JsonException) { return metadata; }
        }
        return metadata;
    }

    // Keep file-backed images at their metadata index after the inline image occurrences.
    // Only the authenticated media route resolves originalUri to a managed raster.
    private static IEnumerable<JsonElement> FileEntries(List<JsonElement> metadata) =>
        metadata.Where(item => Text(item, "type") == "file" || OpenAiChatContext.IsFileReference(item));

    internal static object[] HistoryAttachments(StoredMessage row)
    {
        if (row.Role != StoredMessageRole.User) return [];
        var images = Items(row.Payload.Element, "images").Take(512).ToArray();
        var metadata = AttachmentMetadata(row);
        var entries = new List<object>();
        for (int index = 0; index < images.Length; index++)
        {
            string? path = images[index].ValueKind == JsonValueKind.String ? images[index].GetString() : null;
            var meta = FindMetaForIndex(metadata, index);
            var occurrence = ArtifactOccurrence(meta, index);
            bool unavailable = string.IsNullOrWhiteSpace(path) ||
                Value(occurrence, "unavailable").ValueKind == JsonValueKind.True ||
                Value(meta, "unavailable").ValueKind == JsonValueKind.True && Text(meta, "type") is not ("pdf" or "video");
            entries.Add(new
            {
                index, type = ResolveAttachmentType(path, meta), fileName = Text(meta, "file_name") ?? Path.GetFileName(path ?? ""),
                unavailable
            });
        }
        int fileIndex = 0;
        foreach (var file in FileEntries(metadata))
        {
            string? text = Text(file, "text_content");
            entries.Add(new
            {
                index = images.Length + fileIndex++, type = Text(file, "type") == "image" ? "image" : "file",
                fileName = Text(file, "file_name") ?? "",
                unavailable = Value(file, "unavailable").ValueKind == JsonValueKind.True, text
            });
        }
        return entries.ToArray();
    }

    // AttachmentThumbnail.kt findMetaForIndex: an exact image_index match wins, then the item
    // whose page range covers the index.
    private static JsonElement FindMetaForIndex(List<JsonElement> items, int index)
    {
        foreach (var item in items)
            if (Value(item, "image_index").ValueKind == JsonValueKind.Number && Number(item, "image_index") == index) return item;
        foreach (var item in items)
        {
            if (Value(item, "image_index").ValueKind != JsonValueKind.Number) continue;
            long start = Number(item, "image_index");
            long count = Value(item, "page_count").ValueKind == JsonValueKind.Number ? Number(item, "page_count") : 1;
            if (count > 0 && index >= start && index < start + count) return item;
        }
        return default;
    }

    // The measured artifact of one image occurrence, when the payload carries image_artifacts.
    private static JsonElement ArtifactOccurrence(JsonElement meta, int index)
    {
        if (Value(meta, "image_index").ValueKind != JsonValueKind.Number ||
            Value(meta, "image_artifacts") is not { ValueKind: JsonValueKind.Array } artifacts) return default;
        long offset = index - Number(meta, "image_index");
        return offset >= 0 && offset < artifacts.GetArrayLength() ? artifacts[(int)offset] : default;
    }

    // AttachmentThumbnail.kt resolveAttachmentType.
    private static string ResolveAttachmentType(string? path, JsonElement meta)
    {
        if (Text(meta, "type") is { } declared) return declared;
        string normalized = path ?? "";
        int cut = normalized.IndexOfAny(['?', '#']);
        if (cut >= 0) normalized = normalized[..cut];
        normalized = normalized.ToLowerInvariant();
        if (normalized.EndsWith(".pdf", StringComparison.Ordinal)) return "pdf";
        if (normalized.EndsWith(".mp4", StringComparison.Ordinal) || normalized.EndsWith(".webm", StringComparison.Ordinal) ||
            normalized.EndsWith(".mov", StringComparison.Ordinal) || normalized.EndsWith(".avi", StringComparison.Ordinal) ||
            normalized.Contains("vid_original_", StringComparison.Ordinal)) return "video";
        return "image";
    }
}
