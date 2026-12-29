using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void BindMarkdownMedia(MarkdownView view, StoredMessage row, string document, int start)
    {
        string messageId = row.Id, conversation = row.ConversationId, run = row.RunId;
        string? parent = row.ParentId;
        long epoch = _selectionEpoch;
        MarkdownMediaBinding? binding = null;
        bool Current() => CurrentPage(conversation, epoch) && ReferenceEquals(view.Media, binding) &&
            view.IsAttachedToVisualTree();
        string root = Path.Combine(_runtime.Paths.Root, "markdown-media");

        StoredMessage[] Branch()
        {
            if (_path == null || !Current()) return [];
            var path = _path.Selected;
            for (int index = 0; index < path.Count; index++)
                if (path[index].Id == messageId && path[index].RunId == run && path[index].ParentId == parent)
                    return path.Take(index + 1).ToArray();
            return [];
        }

        async Task<string?> Load(int ordinal, string destination, CancellationToken token)
        {
            if (!Current() || token.IsCancellationRequested) return null;
            // Timeline chunks count from their own start. Supply their prefix too,
            // so the snapshot ordinal survives switching to compact rendering.
            string source = view.Source;
            bool web = destination.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                destination.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
            var path = web && start == 0 ? null : Branch();
            if (path is { Length: 0 }) return null;
            if (start > 0)
            {
                string full = string.Concat(AssistantBlocks(path![^1]).Where(x => StringValue(x, "type") == "answer")
                    .Select(x => StringValue(x, "content")));
                if (full.Length < start) return null;
                source = full[..start] + source;
            }
            return await _runtime.MarkdownMedia.LoadAsync(conversation, messageId, document, start,
                ordinal, destination, token, source: source, branch: path);
        }

        async Task<bool> OpenLocal(string link, CancellationToken token)
        {
            var path = Branch();
            if (path.Length == 0 || token.IsCancellationRequested) return false;
            bool StillVisible()
            {
                if (token.IsCancellationRequested) return false;
                var visible = Branch();
                // A streamed answer may grow while opening a link. Its user
                // attachments must still come from the exact same ancestors.
                return visible.Length == path.Length && visible.AsSpan(0, visible.Length - 1).SequenceEqual(path.AsSpan(0, path.Length - 1));
            }
            if (document == "answer" && MarkdownMedia.IsVideo(link))
            {
                var video = await _runtime.MarkdownMedia.LoadVideoAsync(messageId, link, false, path, token);
                if (!StillVisible()) return false;
                if (video == null) { Notice(UiText.Get("Attachment unavailable")); return false; }
                var folder = video.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? root : Path.Combine(_runtime.Paths.Root, "media");
                await OpenAttachmentViewerAsync([new(video, Path.GetFileName(video), "video", false, VideoPath: video)], 0, folder, _pageDialog);
                return true;
            }
            var item = await Task.Run(() => FindMarkdownAttachment(_runtime.Paths.Root, link, path), token);
            if (!StillVisible()) return false;
            if (item == null) { Notice(UiText.Get("Attachment unavailable")); return false; }
            await OpenAttachmentViewerAsync([item], 0, Path.Combine(_runtime.Paths.Root, "media"), _pageDialog);
            return true;
        }

        binding = new MarkdownMediaBinding(root, conversation, messageId, document, start, ReducedMotion, Load,
            (items, index) => Current() ? OpenAttachmentViewerAsync(items, index, root, _pageDialog, pictureGallery: true)
                : Task.CompletedTask, OpenLocal,
            document == "answer" ? (link, token) => _runtime.MarkdownMedia.LoadVideoAsync(messageId, link, true, Branch(), token)
                : null, epoch, run, parent);
        view.SetMedia(binding);
    }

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
                    string file = StringValue(item, "originalUri");
                    if (!file.Replace('\\', '/').Equals(local, ExecutionPlatform.Current.PathComparison)) continue;
                    using var stream = MessageAttachments.OpenOwned(file, Path.Combine(root, "media"));
                    string name = Path.GetFileName(file);
                    if (StringValue(item, "type") == "video") return new(file, name, "video", false, VideoPath: file);
                    if (stream.Length > 2 * 1024 * 1024 || Path.GetExtension(file).ToLowerInvariant() is not
                        (".txt" or ".md" or ".markdown" or ".csv" or ".json" or ".log" or ".xml" or ".html")) return null;
                    using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
                    return new(file, name, "file", false, reader.ReadToEnd());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or FormatException or NotSupportedException) { }
        return null;
    }
}
