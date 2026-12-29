using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

internal sealed record MessageAttachment(string Path, string Name, string Type, bool Unavailable, string? Text = null, string? VideoPath = null, int VideoSlot = -1);

internal static class MessageAttachments
{
    public static IReadOnlyList<MessageAttachment> Read(StoredMessage row)
    {
        var payload = row.Payload.Element;
        var images = payload.TryGetProperty("images", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "").ToArray() : [];
        var metadata = new List<JsonElement>();
        if (payload.TryGetProperty("attachmentMeta", out var raw) && raw.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var document = JsonDocument.Parse(raw.GetString() ?? "{}");
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    metadata.AddRange(items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Select(item => item.Clone()));
            }
            catch (JsonException) { }
        }
        var result = new List<MessageAttachment>();
        var claimed = new HashSet<int>();
        for (int slot = 0; slot < metadata.Count; slot++)
        {
            var item = metadata[slot];
            string type = Text(item, "type", "image"), name = Text(item, "file_name");
            if (type == "video" && Number(item, "image_index", -1) < 0)
            {
                if (OpenAiChatContext.IsFileReference(item))
                    result.Add(new("", name, type, false, VideoPath: Text(item, "originalUri")));
                else if (row.Role == StoredMessageRole.User && (row.RunId.StartsWith("peer_", StringComparison.Ordinal) ||
                    payload.TryGetProperty("syncHistory", out var synced) && synced.ValueKind == JsonValueKind.True))
                    result.Add(new("", name, type, true, VideoSlot: slot));
                else result.Add(new("", name, type, true));
                continue;
            }
            if (OpenAiChatContext.IsFileReference(item))
            {
                result.Add(type == "image" ? new(Text(item, "originalUri"), name, "image", false) : new("", name, "file", false));
                continue;
            }
            if (Text(item, "storage") is "local_sandbox_pending" or "local_sandbox_runtime") continue;
            bool unavailable = item.TryGetProperty("unavailable", out var missing) && missing.ValueKind == JsonValueKind.True ||
                Text(item, "storage") is "local_sandbox_pending" or "local_sandbox_runtime";
            int start = Number(item, "image_index", -1), count = Math.Max(1, Number(item, "page_count", 1));
            bool found = false;
            for (int i = 0; i < images.Length; i++)
            {
                if (i < start || start < 0 || (long)i - start >= count) continue;
                claimed.Add(i); found = true;
                if (type != "video" || i == start)
                    result.Add(new(images[i], name.Length == 0 ? FileName(images[i]) : name, type, unavailable,
                        VideoPath: type == "video" ? Text(item, "originalUri") : null));
            }
            if (!found) result.Add(new("", name, type, unavailable || type != "file" ||
                !item.TryGetProperty("text_content", out var content) || content.ValueKind != JsonValueKind.String,
                type == "file" && item.TryGetProperty("text_content", out var fileText) && fileText.ValueKind == JsonValueKind.String ? fileText.GetString() : null));
        }
        for (int i = 0; i < images.Length; i++)
            if (!claimed.Contains(i)) result.Add(new(images[i], FileName(images[i]), "image", false));
        return result;
    }

    internal static MessageAttachment ForViewer(MessageAttachment item) => item.Type == "video" && item.VideoPath is { Length: > 0 } source
        ? item with { Path = source } : item.Type == "video" ? item with { Type = "image" } : item;

    // Resolve only copies already attached on this branch. Generated paths must never
    // start a shell command or launch a local executable through the Windows handler.
    internal static MessageAttachment? FindMarkdownAttachment(string root, string link, StoredMessage[] branch)
    {
        try
        {
            string raw = link.Replace('\\', '/');
            string local = Uri.UnescapeDataString(raw);
            string prefix = $"shell://{LocalShellTools.ServerName}/";
            if (local.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) local = LocalShellTools.FromLink(local[prefix.Length..]);
            if (local.Length > 2 && local[1] == ':' && local[2] == '/')
                raw = prefix + Uri.EscapeDataString(local);
            if (MarkdownMedia.ManagedCopy(root, raw, branch) is { } image)
                return new MessageAttachment(image, Path.GetFileName(image), "image", false);

            if (!Path.IsPathFullyQualified(local) || local.StartsWith("//")) return null;
            foreach (var row in branch.Where(x => x.Role == StoredMessageRole.User))
            {
                var payload = row.Payload.Element;
                if (!payload.TryGetProperty("attachmentMeta", out var meta) || meta.ValueKind != JsonValueKind.String)
                    continue;
                using var data = JsonDocument.Parse(meta.GetString()!);
                if (data.RootElement.ValueKind != JsonValueKind.Object ||
                    !data.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (!OpenAiChatContext.IsFileReference(item)) continue;
                    string file = Text(item, "originalUri");
                    if (!file.Replace('\\', '/').Equals(local, ExecutionPlatform.Current.PathComparison)) continue;
                    using var stream = MessageAttachments.OpenOwned(file, Path.Combine(root, "media"));
                    string name = Path.GetFileName(file);
                    if (Text(item, "type") == "video") return new(file, name, "video", false, VideoPath: file);
                    if (stream.Length > 2 * 1024 * 1024 || Path.GetExtension(file).ToLowerInvariant() is not
                        (".txt" or ".md" or ".markdown" or ".csv" or ".json" or ".log" or ".xml" or ".html")) return null;
                    using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
                    return new(file, name, "file", false, reader.ReadToEnd());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or FormatException or NotSupportedException)
        {
            System.Diagnostics.Trace.WriteLine($"Markdown attachment unavailable ({ex.GetType().Name})");
        }
        return null;
    }

    internal static Stream OpenOwned(string path, string root, bool video = false)
    {
        if (!System.IO.Path.IsPathFullyQualified(path)) throw new IOException(UiText.Get("Attachment is unavailable."));
        string full = System.IO.Path.GetFullPath(path);
        string owned = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        if (!full.StartsWith(owned, ExecutionPlatform.Current.PathComparison)) throw new IOException(UiText.Get("Attachment is unavailable."));
        for (FileSystemInfo? item = new FileInfo(full); item is not null; item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException(UiText.Get("Attachment is unavailable."));
        var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > (video ? 128 : 20) * 1024 * 1024) { stream.Dispose(); throw new IOException(UiText.Get("Attachment is too large.")); }
        return stream;
    }

    private static string FileName(string path) => path.Replace('\\', '/').Split('/')[^1];
    private static string Text(JsonElement item, string key, string fallback = "") => item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    private static int Number(JsonElement item, string key, int fallback) => item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : fallback;
}
