using System.Text.Json;
using Agora.Storage;
using Microsoft.AspNetCore.Http;

namespace Agora.Execution;

public sealed partial class WebUiService
{
    private async Task MarkdownFileAsync(HttpContext context, string path, CancellationToken token)
    {
        context.Response.StatusCode = 404;
        var query = context.Request.Query;
        if (path.Split('/') is not [_, _, var route, var chat, var id] || query["link"].Count != 1 ||
            chat.Length is 0 or > 256 || id.Length is 0 or > 256 || query["document"].Count > 1 ||
            (query["document"].FirstOrDefault() ?? "answer") != "answer") return;
        int start = 0;
        if (query.ContainsKey("start") && !int.TryParse(query["start"], out start)) return;
        string link = query["link"].ToString();
        if (query["preview"].Count > 1 || link.Length is 0 or > 8192) return;
        var preview = query["preview"].FirstOrDefault();
        var file = await runtime.MarkdownMedia.WebFileAsync(chat, id, link, start, route == "markdown-videos", token, preview);
        if (file == null) return;
        string? type;
        if (preview == "poster")
        {
            type = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".jpeg" or ".jpg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp", _ => null
            };
            if (type == null) return;
        }
        else if (MarkdownMedia.IsVideo(link))
            type = Path.GetExtension(link.Split('?', '#')[0]).ToLowerInvariant() switch
            {
                ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska",
                ".avi" => "video/x-msvideo", ".3gp" => "video/3gpp", ".ogv" => "video/ogg", _ => "video/mp4"
            };
        else if (!ValidMediaPath(runtime.Paths.Root, file, out type)) return;
        token.ThrowIfCancellationRequested();
        context.Response.StatusCode = 200;
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        context.Response.Headers.CacheControl = "no-store";
        await Results.File(file, type, enableRangeProcessing: true).ExecuteAsync(context);
    }

    private async Task MarkdownImageAsync(HttpContext context, string path, CancellationToken token)
    {
        context.Response.StatusCode = 404;
        var query = context.Request.Query;
        if (path.Split('/') is not [_, _, _, var conversation, var message] ||
            conversation.Length is 0 or > 256 || message.Length is 0 or > 256 ||
            query["link"].Count != 1 || query["document"].Count > 1 ||
            !Number("start", out int start) || !Number("ordinal", out int ordinal)) return;

        bool Number(string name, out int value)
        {
            value = 0;
            return !query.ContainsKey(name) || query[name].Count == 1 &&
                int.TryParse(query[name][0], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        string? file = await runtime.MarkdownMedia.LoadAsync(conversation, message,
            query["document"].FirstOrDefault() ?? "answer", start, ordinal, query["link"].ToString(), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (file == null) return;
        string? mime = Path.GetExtension(file) switch
        {
            ".jpg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif",
            ".webp" => "image/webp", ".bmp" => "image/bmp", _ => null
        };
        if (mime == null) return;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        context.Response.StatusCode = 200;
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        context.Response.ContentType = mime;
        context.Response.ContentLength = stream.Length;
        await stream.CopyToAsync(context.Response.Body, token).ConfigureAwait(false);
    }

    private async Task HistoryMediaAsync(HttpContext context, string path, CancellationToken token)
    {
        context.Response.StatusCode = 404;
        string[] parts = path.Split('/');
        if (parts.Length is not (6 or 7) || !int.TryParse(parts[^1], out int index) || index < 0 ||
            parts[3].Length is 0 or > 256 || parts[4].Length is 0 or > 256 ||
            runtime.Store.ReadSnapshot(parts[3]) is not { } graph) return;
        var row = DesktopRuntime.SelectedMessages(graph).FirstOrDefault(message => message.Id == parts[4]);
        if (row == null || !DesktopRuntime.IsVisibleMessage(row)) return;
        string? file = WebBrowserSession.MediaReference(DesktopRuntime.ResolveDisplayMessage(graph, row), parts, index);
        if (!ValidMediaPath(runtime.Paths.Root, file, out string? mime)) return;
        await using var stream = new FileStream(file!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (stream.Length > 20 * 1024 * 1024) return;
        context.Response.StatusCode = 200;
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        context.Response.ContentType = mime;
        context.Response.ContentLength = stream.Length;
        await stream.CopyToAsync(context.Response.Body, token);
    }

    // Neither a request nor an imported message can name an arbitrary local
    // file. Only app-owned raster assets under the private media tree qualify.
    internal static bool ValidMediaPath(string root, string? file, out string? mime)
    {
        mime = null;
        if (string.IsNullOrEmpty(file) || !Path.IsPathFullyQualified(file)) return false;
        string directory = Path.GetFullPath(Path.Combine(root, "media")) + Path.DirectorySeparatorChar;
        try
        {
            string path = Path.GetFullPath(file);
            if (!path.StartsWith(directory, StringComparison.Ordinal) || path[directory.Length..].Contains(':')) return false;
            mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp",
                ".gif" => "image/gif", ".bmp" => "image/bmp", _ => null
            };
            if (mime == null) return false;
            string current = directory;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var part in path[directory.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return File.Exists(path);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }
}

internal sealed partial class WebBrowserSession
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
            catch (JsonException) { }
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
