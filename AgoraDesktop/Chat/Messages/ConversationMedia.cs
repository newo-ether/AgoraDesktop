using System.IO;
using System.Threading;
using Agora.Execution;
using Avalonia.VisualTree;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Agora.Storage;

using static AgoraDesktop.MessageFields;

namespace AgoraDesktop;

internal sealed class ConversationMedia(
    Panel shell, string dataRoot, MarkdownMedia mediaSource, PageDialogs dialogs,
    Func<bool> reduced, Func<long> visit, Func<string, long, bool> CurrentPage,
    Func<ChatPath?> currentBranch, Func<StoredMessage, List<JsonElement>> AssistantBlocks,
    Action UpdateOverlayInput, Action UpdateDrawer, Action<string> Notice)
{
    internal AttachmentViewer? Viewer { get; private set; }
    private bool ReducedMotion => reduced();

    internal Control? UserAttachments(StoredMessage row, bool hasText)
        => AttachmentStrip(MessageAttachments.Read(row), hasText, row.Id);

    private Control? AttachmentStrip(IReadOnlyList<MessageAttachment> attachments, bool hasText, string message, MaterialPageDialog? parent = null)
    {
        if (attachments.Count == 0) return null;
        string root = System.IO.Path.Combine(dataRoot, "media");
        static bool StandaloneVideo(MessageAttachment item) => item.Type == "video" && item.Path.Length == 0 &&
            (item.VideoSlot >= 0 || item.VideoPath is { Length: > 0 });
        var media = attachments.Where(item => !item.Unavailable && item.Type != "file" && !StandaloneVideo(item)).ToArray();
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        int mediaIndex = 0;
        foreach (var item in attachments)
        {
            if (StandaloneVideo(item))
            {
                var folder = item.VideoSlot >= 0 ? System.IO.Path.Combine(dataRoot, "markdown-media") : root;
                var tile = new UserVideoTile(item.Name, folder, ReducedMotion,
                    (cachedOnly, token) => item.VideoSlot >= 0
                        ? mediaSource.UserVideoAsync(message, item.VideoSlot, cachedOnly, token)
                        : Task.FromResult(item.VideoPath),
                    path => OpenAttachmentViewerAsync([item with { VideoPath = path, Unavailable = false }], 0, folder, parent));
                tile.Failed += () => Notice(UiText.Get("Attachment unavailable"));
                strip.Children.Add(tile);
                continue;
            }
            int index = !item.Unavailable && item.Type != "file" ? mediaIndex++ : -1;
            bool captioned = item.Type is "file" or "pdf" || item.Unavailable;
            double width = captioned ? 64 : 120, height = captioned ? 64 : 90;
            var thumbnail = new MaterialButton { Name = "UserAttachment", Tag = item, Width = width, Height = height,
                MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(15),
                Classes = { "attachmentThumbnail" }, IsEnabled = !item.Unavailable && (index >= 0 || item.Type == "file" && item.Text is not null),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            thumbnail.Bind(MaterialButton.ForegroundProperty, shell.GetResourceObservable("OnPrimaryContainer"));
            AutomationProperties.SetName(thumbnail, item.Name.Length == 0 ? UiText.Get("Attachments") : item.Name);
            var frame = new Border { CornerRadius = new CornerRadius(15), ClipToBounds = true };
            frame.Bind(Border.BackgroundProperty, shell.GetResourceObservable("Selection"));
            if (!item.Unavailable && item.Type == "file")
            {
                string extension = System.IO.Path.GetExtension(item.Name).TrimStart('.').ToUpperInvariant();
                frame.Child = new TextBlock { Text = extension.Length == 0 ? "FILE" : extension[..Math.Min(extension.Length, 4)], FontSize = 12,
                    LineHeight = 16, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            else if (thumbnail.IsEnabled)
            {
                var image = new AttachmentPreviewImage(item.Path, root, false, ReducedMotion);
                if (item.Type == "video" && item.VideoPath is { Length: > 0 })
                    frame.Child = new Grid { Children = { image, UserVideoTile.Badge(false) } };
                else
                {
                    image.Completed += success => thumbnail.IsEnabled = success;
                    frame.Child = image;
                }
            }
            else frame.Child = new Grid { Children = { new MaterialIcon { Data = StreamGeometry.Parse(AttachmentPreviewImage.ImageGeometry),
                Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } } };
            thumbnail.Content = frame;
            thumbnail.Click += async (_, e) => { e.Handled = true; await OpenAttachmentViewerAsync(item.Type == "file" ? [item] : media, item.Type == "file" ? 0 : index, root, parent); };
            if (!captioned) { strip.Children.Add(thumbnail); continue; }
            var column = new StackPanel { Name = "UserAttachmentColumn", Width = 72, HorizontalAlignment = HorizontalAlignment.Center };
            thumbnail.HorizontalAlignment = HorizontalAlignment.Center;
            column.Children.Add(thumbnail);
            var caption = new TextBlock { Name = "UserAttachmentName", Text = item.Name, MaxWidth = 72, FontSize = 11,
                LineHeight = 16, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center };
            caption.Bind(TextBlock.ForegroundProperty, shell.GetResourceObservable("OnPrimaryContainer"));
            column.Children.Add(caption); strip.Children.Add(column);
        }
        var viewport = new ScrollViewer { Name = "UserAttachments", Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 0, hasText ? 8 : 0) };
        HorizontalEdgeFade.Attach(viewport, 32);
        return viewport;
    }

    internal async Task OpenAttachmentViewerAsync(MessageAttachment[] items, int index, string root,
        MaterialPageDialog? parentDialog = null, bool pictureGallery = false)
    {
        if (Viewer is not null || !ReferenceEquals(dialogs.Current, parentDialog) || index < 0 || index >= items.Length) return;
        var restore = TopLevel.GetTopLevel(shell)?.FocusManager?.GetFocusedElement();
        var viewer = new AttachmentViewer(items.Select(MessageAttachments.ForViewer).ToArray(), index, root, ReducedMotion, pictureGallery) { ZIndex = 30 };
        Viewer = viewer;
        bool parentDismiss = parentDialog?.CanDismiss ?? false;
        if (parentDialog is not null) parentDialog.CanDismiss = false;
        UpdateOverlayInput();
        Grid.SetRow(viewer, 1);
        shell.Children.Add(viewer); viewer.CloseButton.Focus();
        try { await viewer.Completion; }
        finally
        {
            shell.Children.Remove(viewer);
            try { await viewer.Release; }
            finally
            {
                Viewer = null;
                if (parentDialog is not null) parentDialog.CanDismiss = parentDismiss;
                UpdateDrawer();
                restore?.Focus();
            }
        }
    }

    internal void BindMarkdownMedia(MarkdownView view, StoredMessage row, string document, int start)
    {
        string messageId = row.Id, conversation = row.ConversationId, run = row.RunId;
        string? parent = row.ParentId;
        long epoch = visit();
        MarkdownMediaBinding? binding = null;
        bool Current() => CurrentPage(conversation, epoch) && ReferenceEquals(view.Media, binding) &&
            view.IsAttachedToVisualTree();
        string home = dataRoot;
        string root = Path.Combine(home, "markdown-media");

        StoredMessage[] Branch()
        {
            if (currentBranch() is not { } branch || !Current()) return [];
            var path = branch.Selected;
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
            return await mediaSource.LoadAsync(conversation, messageId, document, start,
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
                var video = await mediaSource.LoadVideoAsync(messageId, link, false, path, token);
                if (!StillVisible()) return false;
                if (video == null) { Notice(UiText.Get("Attachment unavailable")); return false; }
                var folder = video.StartsWith(root + Path.DirectorySeparatorChar, ExecutionPlatform.Current.PathComparison)
                    ? root : Path.Combine(home, "media");
                await OpenAttachmentViewerAsync([new(video, Path.GetFileName(video), "video", false, VideoPath: video)], 0, folder, dialogs.Current);
                return true;
            }
            var item = await Task.Run(() => MessageAttachments.FindMarkdownAttachment(home, link, path), token);
            if (!StillVisible()) return false;
            if (item == null) { Notice(UiText.Get("Attachment unavailable")); return false; }
            await OpenAttachmentViewerAsync([item], 0, Path.Combine(home, "media"), dialogs.Current);
            return true;
        }

        binding = new MarkdownMediaBinding(root, conversation, messageId, document, start, ReducedMotion, Load,
            (items, index) => Current() ? OpenAttachmentViewerAsync(items, index, root, dialogs.Current, pictureGallery: true)
                : Task.CompletedTask, OpenLocal,
            document == "answer" ? (link, token) => mediaSource.LoadVideoAsync(messageId, link, true, Branch(), token)
                : null) { Epoch = epoch, Run = run, Parent = parent };
        view.SetMedia(binding);
    }
}
