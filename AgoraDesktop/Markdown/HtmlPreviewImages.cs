using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    internal HtmlImageSet? HtmlImages { get; init; }
}

public partial class MainWindow
{
    private HtmlImageSet PreviewImagesFor(string id) => new(Path.Combine(_runtime.Paths.Root, "media"), () =>
    {
        int index = Array.FindIndex(_windowRows, row => row.Id == id && row.ConversationId == _conversationId);
        return index < 0 ? [] : _windowRows[..(index + 1)];
    });
}

// Resolve only existing display copies from this branch. Rendering a synced answer
// must never issue a Shell request or open an arbitrary file named in generated HTML.
internal sealed class HtmlImageSet(string root, Func<StoredMessage[]> visibleRows)
{
    public string Root { get; } = root;

    private static string Text(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string Key(string server, string path) =>
        server.ToUpperInvariant() + "\0" + path.Replace('\\', '/');

    internal Dictionary<string, string> Allowed()
    {
        var allowed = new Dictionary<string, string>(StringComparer.Ordinal);
        void Local(string path)
        {
            if (path.Length > 0) allowed[Key(LocalShellTools.ServerName, path)] = path;
        }
        foreach (var row in visibleRows())
        {
            var payload = row.Payload.Element;
            if (row.Role == StoredMessageRole.User)
            {
                foreach (var item in MessageAttachments.Read(row))
                    if (item.Type == "image" && !item.Unavailable) Local(item.Path);
                if (Text(payload, "attachmentMeta") is { Length: > 0 } meta)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(meta);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                            foreach (var item in items.EnumerateArray())
                                if (Text(item, "type") == "image" && OpenAiChatContext.IsFileReference(item))
                                    Local(Text(item, "originalUri"));
                    }
                    catch (JsonException) { }
                }
            }
            if (!payload.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array) continue;
            foreach (var tool in segments.EnumerateArray())
            {
                if (Text(tool, "type") is not ("tool" or "hosted_tool") ||
                    !tool.TryGetProperty("toolImages", out var images) || images.ValueKind != JsonValueKind.Array) continue;
                foreach (var image in images.EnumerateArray()) Local(Text(image, "path"));
                if (Text(tool, "toolName") != "file_view_image" || images.GetArrayLength() != 1 ||
                    Text(images[0], "path") is not { Length: > 0 } stored) continue;
                try
                {
                    using var result = JsonDocument.Parse(Text(tool, "toolResult"));
                    if (Text(result.RootElement, "server") is { Length: > 0 } server &&
                        Text(result.RootElement, "path") is { Length: > 0 } original)
                        allowed[Key(server, original)] = stored;
                }
                catch (JsonException) { }
            }
        }
        return allowed;
    }

    public static string? Parse(string source)
    {
        string raw = WebUtility.HtmlDecode(source).Trim();
        if (!raw.StartsWith("shell://", StringComparison.OrdinalIgnoreCase)) return null;
        int separator = raw.IndexOf('/', 8);
        if (separator <= 8 || separator == raw.Length - 1) return null;
        string server = Uri.UnescapeDataString(raw[8..separator]);
        string path = Uri.UnescapeDataString(raw[(separator + 1)..]);
        if (server.Contains('\0') || path.Contains('\0')) return null;
        if (!path.StartsWith('/') && (path.Length < 2 || path[1] != ':')) path = "/" + path;
        return Key(server, path);
    }

    // Only a literal quoted src in an img start tag may request an image capability.
    // Preserve every other source byte, including raw-text elements and comments.
    internal static string Rewrite(string source, Func<string, string?> resolve)
    {
        if (!source.Contains("shell://", StringComparison.OrdinalIgnoreCase)) return source;
        int cursor = 0, copied = 0;
        string? raw = null;
        var output = new StringBuilder();
        while (cursor < source.Length)
        {
            int start = raw == null ? source.IndexOf('<', cursor) :
                source.IndexOf("</" + raw, cursor, StringComparison.OrdinalIgnoreCase);
            if (start < 0) break;
            if (source.AsSpan(start).StartsWith("<!--"))
            {
                int stop = source.IndexOf("-->", start + 4, StringComparison.Ordinal);
                if (stop < 0) break;
                cursor = stop + 3;
                continue;
            }
            int p = start + 1;
            bool closing = p < source.Length && source[p] == '/';
            if (closing) p++;
            int nameStart = p;
            while (p < source.Length && !char.IsWhiteSpace(source[p]) && source[p] is not ('/' or '>')) p++;
            string tag = source[nameStart..p].ToLowerInvariant();
            int end = p;
            char quote = '\0';
            for (; end < source.Length; end++)
            {
                char c = source[end];
                if (quote != '\0') { if (c == quote) quote = '\0'; }
                else if (c is '\'' or '"') quote = c;
                else if (c == '>') break;
            }
            if (end == source.Length) break;
            cursor = end + 1;
            if (closing) { if (tag == raw) raw = null; continue; }
            if (tag == "plaintext") break;
            if (tag is "script" or "style" or "textarea" or "title" or "xmp" or "iframe" or "noembed" or "noframes" or "noscript")
                raw = tag;
            if (tag != "img") continue;
            while (p < end)
            {
                while (p < end && char.IsWhiteSpace(source[p])) p++;
                int attr = p;
                while (p < end && !char.IsWhiteSpace(source[p]) && source[p] is not ('=' or '/')) p++;
                if (attr == p) break;
                bool src = source.AsSpan(attr, p - attr).Equals("src", StringComparison.OrdinalIgnoreCase);
                while (p < end && char.IsWhiteSpace(source[p])) p++;
                if (p == end || source[p] != '=') { if (src) break; continue; }
                p++;
                while (p < end && char.IsWhiteSpace(source[p])) p++;
                if (p == end) break;
                if (source[p] is not ('\'' or '"'))
                {
                    if (src) break;
                    while (p < end && !char.IsWhiteSpace(source[p])) p++;
                    continue;
                }
                char delimiter = source[p++];
                int value = p;
                while (p < end && source[p] != delimiter) p++;
                if (src)
                {
                    if (p < end && Parse(source[value..p]) is { } key && resolve(key) is { } url)
                    {
                        output.Append(source, copied, value - copied).Append(url);
                        copied = p;
                    }
                    break;
                }
                p++;
            }
        }
        return copied == 0 ? source : output.Append(source, copied, source.Length - copied).ToString();
    }
}
