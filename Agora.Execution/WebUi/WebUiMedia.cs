using System.Text.Json;
using Agora.Storage;
using Microsoft.AspNetCore.Http;

namespace Agora.Execution;

public sealed partial class WebUiService
{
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
    private static bool IsDetail(JsonElement item) => Text(item, "type") is
        "thinking" or "thought" or "tool" or "hosted_tool" or "reasoning" or "transcription";

    private static IEnumerable<JsonElement> Details(StoredMessage row) => Segments(row).Where(IsDetail);

    private static IEnumerable<JsonElement> Items(JsonElement value, string key) =>
        Value(value, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    internal static string? MediaReference(StoredMessage row, string[] parts, int index)
    {
        if (parts.Length == 6 && parts[2] == "message-attachments" && row.Role == StoredMessageRole.User)
        {
            var image = Items(row.Payload.Element, "images").ElementAtOrDefault(index);
            return image.ValueKind == JsonValueKind.String ? image.GetString() : null;
        }
        if (parts.Length == 7 && parts[2] == "tool-images" && row.Role == StoredMessageRole.Model &&
            int.TryParse(parts[5], out int position) && position >= 0)
            return Text(Items(Details(row).ElementAtOrDefault(position), "toolImages").ElementAtOrDefault(index), "path");
        return null;
    }

    private object[] HistoryAttachments(StoredMessage row)
    {
        if (row.Role != StoredMessageRole.User) return [];
        var images = Items(row.Payload.Element, "images").Take(512).ToArray();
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
        var entries = new List<object>();
        foreach (var image in images)
        {
            int index = entries.Count;
            var meta = metadata.FirstOrDefault(item => Value(item, "image_index").ValueKind == JsonValueKind.Number &&
                Number(item, "image_index") <= index && index - Number(item, "image_index") < Math.Max(1, Number(item, "page_count")));
            string? path = image.ValueKind == JsonValueKind.String ? image.GetString() : null;
            entries.Add(new { index, type = Text(meta, "type") ?? "image", fileName = Path.GetFileName(Text(meta, "file_name") ?? path),
                unavailable = Value(meta, "unavailable").ValueKind == JsonValueKind.True ||
                    !WebUiService.ValidMediaPath(runtime.Paths.Root, path, out _) });
        }
        foreach (var file in metadata.Where(item => Text(item, "type") == "file"))
        {
            string? text = Text(file, "text_content");
            entries.Add(new { index = entries.Count, type = "file", fileName = Path.GetFileName(Text(file, "file_name")),
                unavailable = text == null, text });
        }
        return entries.ToArray();
    }

    private object ToolDetail(JsonElement item, string content)
    {
        var images = Items(item, "toolImages").Select((image, index) => new
        {
            index, width = Number(image, "width"), height = Number(image, "height"),
            unavailable = !WebUiService.ValidMediaPath(runtime.Paths.Root, Text(image, "path"), out _)
        });
        return new
        {
            kind = "GENERIC", argumentsLabel = "Arguments", resultLabel = "Result", imageLabel = "Image",
            imageFailedLabel = "Image unavailable", images, arguments = new { text = Text(item, "toolArgs") ?? "" },
            body = new { type = "documents", values = new[] { new { text = content } } }
        };
    }
}
