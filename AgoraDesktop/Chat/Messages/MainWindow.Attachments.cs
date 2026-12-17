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

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebAttachmentViewer? _attachmentViewer;

    private Control? UserAttachments(StoredMessage row, bool hasText)
        => AttachmentStrip(MessageAttachments.Read(row), hasText);

    private Control? ToolAttachments(IEnumerable<JsonElement> blocks, WebPageDialog? parent = null)
    {
        var items = blocks.Where(b => b.TryGetProperty("toolImages", out var images) && images.ValueKind == JsonValueKind.Array)
            .SelectMany(b => b.GetProperty("toolImages").EnumerateArray())
            .Where(x => x.ValueKind == JsonValueKind.Object)
            .Select(x => StringValue(x, "path")).Where(path => path.Length > 0)
            .Select(path => new MessageAttachment(path, System.IO.Path.GetFileName(path), "image", false)).ToArray();
        return AttachmentStrip(items, true, parent);
    }

    private Control? AttachmentStrip(IReadOnlyList<MessageAttachment> attachments, bool hasText, WebPageDialog? parent = null)
    {
        if (attachments.Count == 0) return null;
        string root = System.IO.Path.Combine(_runtime.Paths.Root, "media");
        var media = attachments.Where(item => !item.Unavailable && item.Type != "file").ToArray();
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        int mediaIndex = 0;
        foreach (var item in attachments)
        {
            int index = !item.Unavailable && item.Type != "file" ? mediaIndex++ : -1;
            bool captioned = item.Type is "file" or "pdf" || item.Unavailable;
            double width = captioned ? 64 : 120, height = captioned ? 64 : 90;
            var thumbnail = new Button { Name = "UserAttachment", Tag = item, Width = width, Height = height,
                MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(15),
                Classes = { "preview", "attachmentThumbnail" }, IsEnabled = !item.Unavailable && (index >= 0 || item.Type == "file" && item.Text is not null),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            thumbnail.Bind(ForegroundProperty, this.GetResourceObservable("OnPrimaryContainer"));
            AutomationProperties.SetName(thumbnail, item.Name.Length == 0 ? "Attachments" : item.Name);
            var frame = new Border { CornerRadius = new CornerRadius(15), ClipToBounds = true };
            frame.Bind(BackgroundProperty, this.GetResourceObservable("Selection"));
            if (thumbnail.IsEnabled && item.Type == "file")
            {
                frame.Child = new TextBlock { Text = System.IO.Path.GetExtension(item.Name).TrimStart('.').ToUpperInvariant(), FontSize = 12,
                    LineHeight = 16, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            else if (thumbnail.IsEnabled)
            {
                var image = new WebAttachmentImage(item.Path, root, false, ReducedMotion);
                image.Completed += success => thumbnail.IsEnabled = success;
                frame.Child = image;
            }
            else frame.Child = new Grid { Children = { new WebIcon { Data = StreamGeometry.Parse(WebAttachmentImage.ImageGeometry),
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
            caption.Bind(ForegroundProperty, this.GetResourceObservable("OnPrimaryContainer"));
            column.Children.Add(caption); strip.Children.Add(column);
        }
        return new ScrollViewer { Name = "UserAttachments", Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 0, hasText ? 8 : 0) };
    }

    private async Task OpenAttachmentViewerAsync(MessageAttachment[] items, int index, string root, WebPageDialog? parentDialog = null)
    {
        if (_attachmentViewer is not null || !ReferenceEquals(_pageDialog, parentDialog) || index < 0 || index >= items.Length) return;
        var restore = FocusManager?.GetFocusedElement();
        var viewer = new WebAttachmentViewer(items.Select(MessageAttachments.ForViewer).ToArray(), index, root, ReducedMotion) { ZIndex = 30 };
        _attachmentViewer = viewer;
        bool parentDismiss = parentDialog?.CanDismiss ?? false;
        if (parentDialog is not null) parentDialog.CanDismiss = false;
        UpdateOverlayInput();
        Grid.SetRow(viewer, 1);
        Shell.Children.Add(viewer); viewer.CloseButton.Focus();
        try { await viewer.Completion; }
        finally
        {
            Shell.Children.Remove(viewer);
            try { await viewer.Release; }
            finally
            {
                _attachmentViewer = null;
                if (parentDialog is not null) parentDialog.CanDismiss = parentDismiss;
                UpdateDrawer();
                restore?.Focus();
            }
        }
    }
}
