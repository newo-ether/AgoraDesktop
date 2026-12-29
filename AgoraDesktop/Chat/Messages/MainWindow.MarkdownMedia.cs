using System;
using System.IO;
using System.Linq;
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
        string home = _runtime.Paths.Root;
        string root = Path.Combine(home, "markdown-media");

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
                var folder = video.StartsWith(root + Path.DirectorySeparatorChar, ExecutionPlatform.Current.PathComparison)
                    ? root : Path.Combine(home, "media");
                await OpenAttachmentViewerAsync([new(video, Path.GetFileName(video), "video", false, VideoPath: video)], 0, folder, _pageDialog);
                return true;
            }
            var item = await Task.Run(() => MessageAttachments.FindMarkdownAttachment(home, link, path), token);
            if (!StillVisible()) return false;
            if (item == null) { Notice(UiText.Get("Attachment unavailable")); return false; }
            await OpenAttachmentViewerAsync([item], 0, Path.Combine(home, "media"), _pageDialog);
            return true;
        }

        binding = new MarkdownMediaBinding(root, conversation, messageId, document, start, ReducedMotion, Load,
            (items, index) => Current() ? OpenAttachmentViewerAsync(items, index, root, _pageDialog, pictureGallery: true)
                : Task.CompletedTask, OpenLocal,
            document == "answer" ? (link, token) => _runtime.MarkdownMedia.LoadVideoAsync(messageId, link, true, Branch(), token)
                : null, epoch, run, parent);
        view.SetMedia(binding);
    }
}
