using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;
using static Agora.Execution.ProviderHistory;

namespace Agora.Execution;

internal static class ProviderAttachments
{
    internal static bool IsFileReference(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && Text(item, "type") is "file" or "image" or "pdf" or "video" &&
        Text(item, "storage") == "app_private" && Text(item, "originalUri").Length != 0 &&
        (!item.TryGetProperty("image_index", out var index) || index.ValueKind == JsonValueKind.Null) &&
        (!item.TryGetProperty("text_content", out var content) || content.ValueKind == JsonValueKind.Null) &&
        (!item.TryGetProperty("unavailable", out var missing) || missing.ValueKind != JsonValueKind.True);

    internal static string AppendFileText(string text, JsonElement payload, OpenAiChatConfiguration configuration)
    {
        if (!payload.TryGetProperty("attachmentMeta", out var raw) || raw.ValueKind != JsonValueKind.String) return text;
        using var document = JsonDocument.Parse(raw.GetString()!);
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return text;
        foreach (var item in items.EnumerateArray())
        {
            if (IsFileReference(item))
            {
                // Resolve after sync/import, so provider text never stores a sender-specific path.
                string path = Text(item, "originalUri");
                // Preserved Compact keeps ordinary attachment references but cannot execute tools.
                text += configuration.LocalFilesAvailable?.Invoke() == true &&
                    configuration.MediaRoot is { } root && SqliteConversationStore.IsManagedAttachment(path, root)
                    ? "\n\n--- File ---\n" + JsonSerializer.Serialize(new
                    {
                        server = LocalShellTools.ServerName, name = Path.GetFileName(Text(item, "file_name")), path
                    })
                    : "\n\n[Attachment unavailable]";
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object || Text(item, "type") != "file" ||
                Text(item, "storage") is "local_sandbox_pending" or "local_sandbox_runtime" ||
                item.TryGetProperty("unavailable", out var missing) && missing.ValueKind == JsonValueKind.True ||
                !item.TryGetProperty("text_content", out var content) || content.ValueKind != JsonValueKind.String) continue;
            string label = Text(item, "file_name");
            text += "\n\n--- File: " + (label.Length == 0 ? "file" : label) + " ---\n" + content.GetString();
        }
        return text;
    }

    internal static async Task<JsonArray> ImageContentAsync(string text, JsonElement images, string? mediaRoot,
        CancellationToken token, bool estimateOnly, string row, SavedImageDescriptions? descriptions)
    {
        var content = new JsonArray();
        if (!string.IsNullOrWhiteSpace(text)) content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        void AddDescription(string description) => content.Add(new JsonObject
            { ["type"] = "text", ["text"] = "[Image description]\n" + description });
        for (int index = 0; index < images.GetArrayLength(); index++)
        {
            token.ThrowIfCancellationRequested();
            if (descriptions is not null && descriptions.TryRead(row, index, out var saved))
            {
                AddDescription(saved.Text);
                index += saved.Count - 1;
                continue;
            }
            string? url = estimateOnly
                ? ImageTokenEstimate.Preview(ManagedImagePath(images[index].GetString(), mediaRoot))
                : await ReadImageAsync(images[index].GetString(), mediaRoot, token).ConfigureAwait(false);
            if (!estimateOnly && url is not null && descriptions is ImageTranscription transcription)
            {
                var batch = new List<string> { url };
                while (batch.Count < transcription.BatchSize && index + batch.Count < images.GetArrayLength())
                {
                    int next = index + batch.Count;
                    if (transcription.TryRead(row, next, out _)) break;
                    var image = await ReadImageAsync(images[next].GetString(), mediaRoot, token).ConfigureAwait(false);
                    if (image is null) break;
                    batch.Add(image);
                }
                AddDescription(await transcription.DescribeAsync(row, index, batch, token).ConfigureAwait(false));
                index += batch.Count - 1;
                continue;
            }
            content.Add(url is null ? new JsonObject { ["type"] = "text", ["text"] = "[Attachment unavailable]" } :
                new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url } });
        }
        return content;
    }

    private static string? ManagedImagePath(string? path, string? root)
    {
        if (root is null || path is null || !Path.IsPathFullyQualified(path)) return null;
        string full = Path.GetFullPath(path), owned = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(owned, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
        for (FileSystemInfo? entry = new FileInfo(full); entry is not null; entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
            if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        return full;
    }

    private static async Task<string?> ReadImageAsync(string? path, string? root, CancellationToken token)
    {
        if (ManagedImagePath(path, root) is not { } full) return null;
        const int limit = 20 * 1024 * 1024;
        using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (input.Length > limit) throw new InvalidDataException("Provider image exceeds 20 MiB.");
        using var bytes = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (read > limit - bytes.Length) throw new InvalidDataException("Provider image exceeds 20 MiB.");
            bytes.Write(buffer, 0, read);
        }
        string? mime = ImageMime(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)));
        return mime is null ? null : "data:" + mime + ";base64," + Convert.ToBase64String(bytes.GetBuffer(), 0, checked((int)bytes.Length));
    }

    private static string? ImageMime(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }
}
