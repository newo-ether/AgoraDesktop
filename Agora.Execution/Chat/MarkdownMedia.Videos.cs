using System.Text.Json;
using System.Text.RegularExpressions;
using Agora.Execution.Sync;
using Agora.Storage;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Agora.Execution;

public sealed partial class MarkdownMedia
{
    public static bool IsVideo(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl)) return false;
        string link = raw.Trim().Trim('<', '>');
        if (Path.GetExtension(link.Split('?', '#')[0]).ToLowerInvariant() is not
            (".mp4" or ".webm" or ".mov" or ".mkv" or ".m4v" or ".avi" or ".3gp" or ".ogv")) return false;
        if (Uri.TryCreate(link, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
            return url.Host.Length > 0 && url.UserInfo.Length == 0;
        return link.StartsWith("shell://", StringComparison.OrdinalIgnoreCase) ||
            (link.StartsWith('/') && !link.StartsWith("//") && Path.IsPathFullyQualified(link)) ||
            link.StartsWith("/home/agora/") || link.StartsWith("/mnt/shared/") ||
            link.StartsWith("/storage/") || link.StartsWith("/sdcard/") ||
            link.Length > 3 && char.IsAsciiLetter(link[0]) && link[1] == ':' && link[2] is '/' or '\\';
    }

    public static string? VideoBlock(string text)
    {
        text = text.Trim();
        if (text.StartsWith("<video", StringComparison.OrdinalIgnoreCase))
        {
            var match = Regex.Match(text, """^<video\b[^>]*?\s+src\s*=\s*["']([^"']+)["'][^>]*>(?:\s*</video>)?$""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            return match.Success && IsVideo(match.Groups[1].Value) ? match.Groups[1].Value : null;
        }
        return !text.Any(char.IsWhiteSpace) && IsVideo(text) ? text : null;
    }

    private static (string Video, string? Poster)? AttachedVideo(string home, string link, IEnumerable<StoredMessage> branch)
    {
        var name = Uri.UnescapeDataString(link).Replace('\\','/');
        string prefix = $"shell://{LocalShellTools.ServerName}/";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) name = LocalShellTools.FromLink(name[prefix.Length..]);
        if (!Path.IsPathFullyQualified(name) || name.StartsWith("//")) return null;
        var media = Path.Combine(home, "media");
        foreach (var row in branch.Where(x => x.Role == StoredMessageRole.User))
        {
            var payload = row.Payload.Element;
            if (!payload.TryGetProperty("attachmentMeta", out var meta) || meta.ValueKind != JsonValueKind.String) continue;
            using var json = JsonDocument.Parse(meta.GetString()!);
            if (!json.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var type) || type.GetString() != "video" ||
                    !item.TryGetProperty("originalUri", out var uri) || uri.GetString() is not { } file ||
                    !file.Replace('\\','/').Equals(name, ExecutionPlatform.Current.PathComparison) ||
                    !SqliteConversationStore.IsManagedAttachment(file, media)) continue;
                string? poster = null;
                if (item.TryGetProperty("image_index", out var i) && i.TryGetInt32(out int index) &&
                    payload.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array &&
                    index >= 0 && index < images.GetArrayLength() && images[index].GetString() is { } frame &&
                    SqliteConversationStore.IsManagedAttachment(frame, media)) poster = frame;
                return (file, poster);
            }
        }
        return null;
    }

    // Old peer messages keep a placeholder for sandbox originals. Display receipts
    // are local and never change the conversation or its provider input.
    public async Task<string?> UserVideoAsync(string message, int index, bool cachedOnly, CancellationToken token)
    {
        if (Transfers == null || index < 0) return null;
        try { return await Task.Run(() => Transfers.UserVideo(message, index, token, cachedOnly), token); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException
            or InvalidDataException or ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { return null; }
    }

    // A poster request must never cause the original video to be transferred.
    public async Task<string?> LoadVideoAsync(string message, string link, bool poster, StoredMessage[] branch,
        CancellationToken token = default)
    {
        if (!IsVideo(link) || branch.Length == 0 || branch[^1].Id != message || branch[^1].Role != StoredMessageRole.Model)
            return null;
        try
        {
            return await Task.Run(async () =>
            {
                if (AttachedVideo(runtime.Paths.Root, link, branch) is { } local)
                {
                    Transfers?.Publish(message, link, AnswerTransfers.Video, 0, local.Video);
                    if (local.Poster != null) Transfers?.Publish(message, link, AnswerTransfers.Poster, 0, local.Poster);
                    return poster ? local.Poster : local.Video;
                }
                return Transfers == null ? null : await Transfers.Pull(message, link,
                    poster ? AnswerTransfers.Poster : AnswerTransfers.Video, 0, token, fallback: true);
            }, token);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or
            JsonException or UnauthorizedAccessException) { return null; }
    }

    internal async Task<string?> WebFileAsync(string conversation, string id, string link, int start, bool videoOnly,
        CancellationToken token, string? preview = null)
    {
        if (preview is not (null or "poster" or "local") || (preview != null && !videoOnly)) return null;
        var graph = runtime.Store.ReadSnapshot(conversation);
        if (graph == null) return null;
        var path = DesktopRuntime.SelectedMessages(graph).ToArray();
        int pos = Array.FindIndex(path, row => row.Id == id);
        if (pos < 0 || path[pos].Role != StoredMessageRole.Model || !DesktopRuntime.IsVisibleMessage(path[pos])) return null;
        var source = Document(DesktopRuntime.ResolveDisplayMessage(graph, path[pos]), "answer");
        if (source == null || start < 0 || start >= source.Length) return null;
        var parsed = Markdown.Parse(source, Pipeline);
        bool match = parsed.Descendants<LinkInline>().Any(i => i.Span.Start >= start && i.Url == link) ||
            parsed.Descendants<LeafBlock>().Any(b => b is ParagraphBlock or HtmlBlock && b.Span.Start >= start &&
                VideoBlock(source[b.Span.Start..(b.Span.End + 1)]) == link);
        if (!match && !videoOnly)
            match = parsed.Descendants<LiteralInline>().Any(i => i.Content.ToString().Trim() == link);
        if (!match) return null;
        if (IsVideo(link))
        {
            if (preview == "local") return AttachedVideo(runtime.Paths.Root, link, path[..(pos + 1)])?.Video;
            return await LoadVideoAsync(id, link, preview == "poster", path[..(pos + 1)], token);
        }
        return videoOnly ? null : ManagedCopy(runtime.Paths.Root, link, path[..(pos + 1)]);
    }
}
