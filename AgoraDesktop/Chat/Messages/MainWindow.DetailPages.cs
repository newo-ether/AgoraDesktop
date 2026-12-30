using System;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.IO;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using System.Linq;
using System.Text.Json;
using Agora.Storage;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AgoraDesktop;

public partial class MainWindow
{
    // The ordinal is the same one used by the inline presenters. Content is mutable and
    // two adjacent thoughts can have identical text, so it cannot serve as an identifier.
    private sealed class SegmentSheet(StoredMessage row, JsonElement[] items, string title, int start = 0, bool grouped = false)
    {
        public int Start { get; } = start;
        public bool Grouped { get; } = grouped;
        public StoredMessage Row = row;
        public JsonElement[] Items = items;
        public string Title = title;
        public int? Selected;
        public Vector ListOffset;
        public bool Live => Row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Thinking
            or StoredMessageStatus.ToolCalling or StoredMessageStatus.Sending;
    }

    private void ShowGroupDetails(StoredMessage row, JsonElement selected, int index)
    {
        var sheet = new SegmentSheet(row, AssistantBlocks(row).Where(IsInfoSegment).ToArray(), "") { Selected = index };
        DetailLayer.Open(ToolCards.Title(selected, UiText.Language, sheet.Items, index), sheet);
        RenderSegmentDetails(selected, sheet.Live);
    }

    internal void RefreshSegmentDetails(StoredMessage[] path)
    {
        if (DetailLayer.ActiveContent is not SegmentSheet sheet) return;
        var current = path.FirstOrDefault(item => item.Id == sheet.Row.Id);
        if (current == sheet.Row) return;
        if (current == null || current.RunId != sheet.Row.RunId) { DetailLayer.HideDetails(); return; }

        var blocks = AssistantBlocks(current);
        var items = sheet.Grouped ? ToolCards.SheetGroup(blocks, sheet.Start) : blocks.Where(IsInfoSegment).ToArray();
        if (items.Length == 0) { DetailLayer.HideDetails(); return; }
        var previous = sheet.Items;
        bool wasLive = sheet.Live;
        sheet.Row = current;
        sheet.Items = items;
        sheet.Title = ToolCards.TitleState(current, items, true, UiText.Language).Title;
        if (sheet.Selected is not { } index)
        {
            UpdateDetailList(sheet);
            return;
        }

        if (index >= items.Length || index >= previous.Length ||
            StringValue(items[index], "type") != StringValue(previous[index], "type") ||
            StringValue(previous[index], "streamKey") is { Length: > 0 } key && StringValue(items[index], "streamKey") != key ||
            StringValue(previous[index], "toolCallId") is { Length: > 0 } id && StringValue(items[index], "toolCallId") != id)
        {
            if (!BackDetails()) DetailLayer.HideDetails();
            return;
        }
        if (wasLive == sheet.Live && JsonElement.DeepEquals(items[index], previous[index])) return;
        DetailTitle.Text = ToolCards.Title(items[index], UiText.Language, items, index);
        RenderSegmentDetails(items[index], sheet.Live);
    }

    private void DetailBackClick(object? sender, RoutedEventArgs e) { e.Handled = true; BackDetails(); }

    private void ShowGroupList(string title, StoredMessage row, JsonElement[] segments, int start)
    {
        var sheet = new SegmentSheet(row, segments, title, start, grouped: true);
        DetailLayer.Open(title, sheet);
        RenderDetailList(sheet, false);
    }

    private bool BackDetails()
    {
        if (DetailLayer.ActiveContent is not SegmentSheet sheet || !DetailBack.IsVisible) return false;
        RenderDetailList(sheet, true);
        return true;
    }

    private void RenderDetailList(SegmentSheet sheet, bool animate)
    {
        sheet.Selected = null;
        DetailBack.IsVisible = false;
        DetailLayer.ChangePage(animate);
        DetailScroll.Margin = new Thickness(20, 8, 20, 24);
        UpdateDetailList(sheet);
        DetailScroll.Offset = default;
        if (sheet.ListOffset != default)
        {
            // The previous page can have a smaller extent. Restore only after the list is measured.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (DetailLayer.ActiveContent == sheet && sheet.Selected == null)
                    DetailScroll.Offset = sheet.ListOffset;
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        CloseDetails.Focus();
    }

    private void OpenDetailItem(SegmentSheet sheet, int index)
    {
        if (DetailLayer.ActiveContent != sheet || sheet.Selected != null || index >= sheet.Items.Length) return;
        sheet.Selected = index;
        sheet.ListOffset = DetailScroll.Offset;
        DetailBack.IsVisible = true;
        DetailTitle.Text = ToolCards.Title(sheet.Items[index], UiText.Language, sheet.Items, index);
        DetailLayer.ChangePage(true);
        DetailScroll.Margin = new Thickness(24, 4, 24, 32);
        DetailScroll.Offset = default;
        RenderSegmentDetails(sheet.Items[index], sheet.Live);
        CloseDetails.Focus();
    }

    private void UpdateDetailList(SegmentSheet sheet)
    {
        DetailTitle.Text = sheet.Title;
        var rows = DetailContent.Children;
        while (rows.Count > sheet.Items.Length) rows.RemoveAt(rows.Count - 1);
        bool reduced = ReducedMotion;
        for (int index = 0; index < sheet.Items.Length; index++)
        {
            if (index == rows.Count)
            {
                int captured = index;
                var item = new MessageInfoItem((_, _) => OpenDetailItem(sheet, captured), sheet: true)
                {
                    Name = "DetailListItem", Margin = new Thickness(0, index == 0 ? 0 : 2, 0, 0)
                };
                item.Bind(BackgroundProperty, this.GetResourceObservable("DetailRowFill"));
                rows.Add(item);
            }
            var button = (MessageInfoItem)rows[index];
            var segment = sheet.Items[index];
            bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
            button.SetCompact(false, DesktopSettingsPage.GroupCorners(index, sheet.Items.Length));
            button.Update(sheet.Row, segment, ToolCards.Title(segment, UiText.Language, sheet.Items, index),
                tool ? ToolLabels.Summary(segment, UiText.Language) : StringValue(segment, "content"), tool, sheet.Live && index == sheet.Items.Length - 1, reduced);
        }
    }

    private void RenderSegmentDetails(JsonElement segment, bool streaming)
    {
        bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
        if (!tool)
        {
            if (DetailContent.Children.Count == 0)
            {
                var markdown = new MarkdownView(true);
                if (DetailLayer.ActiveContent is SegmentSheet { Selected: int selected } sheet)
                    BindMarkdownMedia(markdown, sheet.Row, "segment:" + (sheet.Start + selected), 0);
                DetailContent.Children.Add(markdown);
            }
            ((MarkdownView)DetailContent.Children[0]).Update(StringValue(segment, "content"), streaming);
            return;
        }
        if (DetailContent.Children.Count == 0)
            DetailContent.Children.Add(new ToolDetailPanel(
                System.IO.Path.Combine(_runtime.Paths.Root, "media"), () => ReducedMotion,
                (items, index, root) => OpenAttachmentViewerAsync(items, index, root, _pageDialog),
                role => ((Avalonia.Media.ISolidColorBrush)this.FindResource(role)!).Color,
                uri => Launcher.LaunchUriAsync(uri), message => Notice(message)) { Name = "ToolDetailPanel" });
        var panel = (ToolDetailPanel)DetailContent.Children[0];
        panel.Update(segment, Agora.Execution.ToolDetails.Project(segment, UiText.Language));
    }

    internal Rect HtmlChatBounds()
    {
        double top = TopBar.TranslatePoint(new Point(0, TopBar.Bounds.Height), this)?.Y ?? 60;
        double bottom = ComposerHost.TranslatePoint(default, this)?.Y ?? ClientSize.Height;
        foreach (var item in new Control[] { InteractionHost, ScrollBottomSlot, Snackbar })
            if (item.IsEffectivelyVisible && item.Opacity > 0 && item.TranslatePoint(default, this) is { } point)
                bottom = Math.Min(bottom, point.Y);
        return new Rect(0, top, ClientSize.Width, Math.Max(0, bottom - top));
    }

    internal bool HtmlOccluded => (ActiveOverlay != null && ActiveOverlay != _moreMenu) || ConversationSwitching;
    internal bool HtmlMenuVisible => _moreMenu != null || _viewport?.ReadingOverlayVisible == true;
    internal void HtmlExportFailed() => Notice(UiText.Get("Could not export HTML"));

    internal void OpenHtmlMenu(Control anchor, Action? reload, string value)
    {
        var share = new MaterialMenuItem("HtmlShare", UiText.Get("Share HTML"), ShareGeometry, async () =>
        {
            var dialog = new MaterialPageDialog(UiText.Get("Share HTML"), ReducedMotion);
            var source = new MaterialPlainTextField { IsReadOnly = true, AcceptsReturn = true, Text = value, MaxHeight = 320 };
            var close = MaterialControls.DialogAction("Close", "CloseHtmlShare");
            var copy = MaterialControls.DialogAction("Copy", "CopyHtmlShare");
            copy.Click += async (_, _) =>
            {
                try
                {
                    if (Clipboard == null) throw new InvalidOperationException();
                    await CopyHtmlFileAsync(value);
                    Notice(UiText.Get("Copied"));
                }
                catch (Exception) { Notice(UiText.Get("Copy failed")); }
            };
            dialog.Section.Children.Add(source);
            dialog.Footer.Children.Add(close);
            dialog.Footer.Children.Add(copy);
            dialog.Section.Children.Add(dialog.Footer);
            close.Click += (_, _) => dialog.Dismiss();
            await OpenPageDialogAsync(dialog, close);
        });
        if (reload == null) OpenMessageMenu(anchor, [share]);
        else OpenMessageMenu(anchor, [new("HtmlReload", UiText.Get("Reload"), RoundedIcons.Refresh, reload), share]);
    }

    internal async Task CopyHtmlFileAsync(string value)
    {
        if (Clipboard is not { } clipboard) throw new InvalidOperationException();
        var folder = Directory.CreateTempSubdirectory("Agora-HTML-");
        string path = Path.Combine(folder.FullName, "preview.html");
        try
        {
            await File.WriteAllTextAsync(path, value);
            var file = await StorageProvider.TryGetFileFromPathAsync(new Uri(path)) ?? throw new IOException();
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(file));
            await clipboard.SetDataAsync(transfer);
            _ = ReleaseHtmlFileAsync(path, folder, clipboard, transfer);
        }
        catch { RemoveHtmlFile(path, folder); throw; }
    }

    private async Task ReleaseHtmlFileAsync(string path, DirectoryInfo folder, IClipboard clipboard, IAsyncDataTransfer transfer)
    {
        void Cleanup(object? sender, EventArgs e) => RemoveHtmlFile(path, folder);
        Closed += Cleanup;
        try
        {
            // Compare only the object we own. Never fetch another application's clipboard.
            while (IsVisible)
            {
                await Task.Delay(1000);
                if (!ReferenceEquals(transfer, await clipboard.TryGetInProcessDataAsync())) break;
            }
        }
        catch (Exception) { /* Clipboard may become unavailable at log-out. */ }
        finally
        {
            Closed -= Cleanup;
            RemoveHtmlFile(path, folder);
        }
    }

    private static void RemoveHtmlFile(string path, DirectoryInfo folder)
    {
        try { File.Delete(path); folder.Delete(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
