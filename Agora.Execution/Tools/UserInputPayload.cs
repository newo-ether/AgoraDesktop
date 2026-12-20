using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// The same immutable input shape is admitted directly or retained by the FIFO mailbox.
internal static class UserInputPayload
{
    public static void Validate(JsonObjectPayload input)
    {
        var value = input.Element;
        if (!value.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
            value.EnumerateObject().Any(property => property.Name is not ("text" or "images" or "attachmentMeta" or "source")))
            throw new ArgumentException("Input requires text and optional image attachment fields.", nameof(input));
        if (value.TryGetProperty("source", out var source) &&
            (source.ValueKind != JsonValueKind.String || MessageSource.Decode(source.GetString()) is null))
            throw new ArgumentException("Input source must be a readable automatic message source.", nameof(input));
        bool hasImages = false;
        if (value.TryGetProperty("images", out var images))
        {
            if (images.ValueKind != JsonValueKind.Array || images.EnumerateArray().Any(image => image.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(image.GetString())))
                throw new ArgumentException("Input image references must be nonempty strings.", nameof(input));
            hasImages = images.GetArrayLength() > 0;
        }
        bool hasFile = false;
        if (value.TryGetProperty("attachmentMeta", out var meta))
        {
            if (meta.ValueKind != JsonValueKind.String) throw new ArgumentException("Attachment metadata must be serialized JSON.", nameof(input));
            using var document = JsonDocument.Parse(meta.GetString()!);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
                items.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object))
                throw new ArgumentException("Attachment metadata requires an items array.", nameof(input));
            foreach (var item in items.EnumerateArray())
            {
                hasFile |= OpenAiChatContext.IsFileReference(item);
                if (item.TryGetProperty("text_content", out var file))
                {
                    if (file.ValueKind != JsonValueKind.String || file.GetString()!.Length > 500_000)
                        throw new ArgumentException("File text must be a bounded string.", nameof(input));
                    hasFile |= item.TryGetProperty("type", out var type) && type.GetString() == "file" &&
                        (!item.TryGetProperty("unavailable", out var missing) || missing.ValueKind != JsonValueKind.True);
                }
                if (item.TryGetProperty("page_count", out var pages) && pages.ValueKind != JsonValueKind.Null &&
                    (pages.ValueKind != JsonValueKind.Number || !pages.TryGetInt32(out int count) || count <= 0))
                    throw new ArgumentException("Attachment page count must be positive.", nameof(input));
                if (item.TryGetProperty("image_index", out var index) && index.ValueKind != JsonValueKind.Null &&
                    (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int number) || number < 0 ||
                        !value.TryGetProperty("images", out var list) || number >= list.GetArrayLength()))
                    throw new ArgumentException("Attachment occurrence index is outside the input images.", nameof(input));
            }
        }
        if (string.IsNullOrWhiteSpace(text.GetString()) && !hasImages && !hasFile)
            throw new ArgumentException("Input requires text or an attachment.", nameof(input));
    }

    public static JsonObjectPayload Merge(IEnumerable<JsonObjectPayload> inputs)
    {
        var batch = inputs.ToArray();
        var merged = new JsonObject { ["text"] = string.Join("\n\n", batch.Select(input => input.Element.GetProperty("text").GetString())) };
        // A merged message has no single origin once several sends combine; only a one-item batch
        // keeps its source.
        if (batch.Length == 1 && batch[0].Element.TryGetProperty("source", out var only) && only.ValueKind == JsonValueKind.String)
            merged["source"] = only.GetString();
        var images = new JsonArray(); var items = new JsonArray();
        foreach (var input in batch)
        {
            int offset = images.Count;
            var payload = JsonNode.Parse(input.Json)!.AsObject();
            var local = payload["images"] as JsonArray;
            if (local is not null) foreach (var image in local) images.Add(image?.DeepClone());
            var claimed = new HashSet<int>();
            if (payload["attachmentMeta"] is JsonValue raw)
            {
                var metadata = JsonNode.Parse(raw.GetValue<string>())!.AsObject();
                foreach (var item in metadata["items"]!.AsArray().OfType<JsonObject>())
                {
                    if (item["image_index"] is JsonValue index)
                    {
                        int start = index.GetValue<int>(), count = Math.Max(1, item["page_count"]?.GetValue<int>() ?? 1);
                        for (int i = start; local is not null && i < local.Count && (long)i - start < count; i++) claimed.Add(i);
                        item["image_index"] = checked(start + offset);
                    }
                    items.Add(item.DeepClone());
                }
            }
            if (local is not null)
                for (int i = 0; i < local.Count; i++)
                    if (!claimed.Contains(i)) items.Add(new JsonObject { ["type"] = "image", ["image_index"] = offset + i,
                        ["file_name"] = Path.GetFileName(local[i]!.GetValue<string>()) });
        }
        if (images.Count > 0) merged["images"] = images;
        if (items.Count > 0) merged["attachmentMeta"] = new JsonObject { ["items"] = items }.ToJsonString();
        return new JsonObjectPayload(merged.ToJsonString());
    }
}
