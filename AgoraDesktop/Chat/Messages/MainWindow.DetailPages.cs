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

    private SegmentSheet? _segmentSheet;
    private MaterialPageFade? _detailPageFade;

    private void ShowGroupDetails(StoredMessage row, JsonElement selected, int index)
    {
        var sheet = new SegmentSheet(row, AssistantBlocks(row).Where(IsInfoSegment).ToArray(), "") { Selected = index };
        BeginDetails(ToolCards.Title(selected, UiText.Language, sheet.Items, index));
        _segmentSheet = sheet;
        RenderSegmentDetails(selected, sheet.Live);
    }

    private void RefreshSegmentDetails(StoredMessage[] path)
    {
        if (_segmentSheet is not { } sheet || !DetailLayer.IsVisible || _detailClosing) return;
        var current = path.FirstOrDefault(item => item.Id == sheet.Row.Id);
        if (current == sheet.Row) return;
        if (current == null || current.RunId != sheet.Row.RunId) { HideDetails(); return; }

        var blocks = AssistantBlocks(current);
        var items = sheet.Grouped ? ToolCards.SheetGroup(blocks, sheet.Start) : blocks.Where(IsInfoSegment).ToArray();
        if (items.Length == 0) { HideDetails(); return; }
        var previous = sheet.Items;
        bool wasLive = sheet.Live;
        sheet.Row = current;
        sheet.Items = items;
        bool lastIsDetail = IsInfoSegment(blocks.Last(block => IsInfoSegment(block) ||
            StringValue(block, "type") == "answer" && !string.IsNullOrWhiteSpace(StringValue(block, "content"))));
        sheet.Title = ToolCards.Group(current, items, sheet.Live && lastIsDetail &&
            sheet.Start + items.Length == blocks.Count(IsInfoSegment), UiText.Language).Title;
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
            if (!BackDetails()) HideDetails();
            return;
        }
        if (wasLive == sheet.Live && JsonElement.DeepEquals(items[index], previous[index])) return;
        DetailTitle.Text = ToolCards.Title(items[index], UiText.Language, items, index);
        RenderSegmentDetails(items[index], sheet.Live);
    }

    private void DetailBackClick(object? sender, RoutedEventArgs e) { e.Handled = true; BackDetails(); }

    private void ShowGroupList(string title, StoredMessage row, JsonElement[] segments, int start)
    {
        BeginDetails(title);
        var sheet = new SegmentSheet(row, segments, title, start, grouped: true);
        _segmentSheet = sheet;
        RenderDetailList(sheet, false);
    }

    private bool BackDetails()
    {
        if (_segmentSheet is not { } sheet || !DetailBack.IsVisible || _detailClosing) return false;
        RenderDetailList(sheet, true);
        return true;
    }

    private void RenderDetailList(SegmentSheet sheet, bool animate)
    {
        sheet.Selected = null;
        DetailBack.IsVisible = false;
        BeginDetailPageChange(animate);
        DetailScroll.Margin = new Thickness(20, 8, 20, 24);
        UpdateDetailList(sheet);
        DetailScroll.Offset = default;
        if (sheet.ListOffset != default)
        {
            // The previous page can have a smaller extent. Restore only after the list is measured.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_segmentSheet == sheet && !_detailClosing && sheet.Selected == null)
                    DetailScroll.Offset = sheet.ListOffset;
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        CloseDetails.Focus();
    }

    private void OpenDetailItem(SegmentSheet sheet, int index)
    {
        if (_segmentSheet != sheet || sheet.Selected != null || _detailClosing || index >= sheet.Items.Length) return;
        sheet.Selected = index;
        sheet.ListOffset = DetailScroll.Offset;
        DetailBack.IsVisible = true;
        DetailTitle.Text = ToolCards.Title(sheet.Items[index], UiText.Language, sheet.Items, index);
        BeginDetailPageChange(true);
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
                var item = new WebInfoItem((_, _) => OpenDetailItem(sheet, captured), sheet: true)
                {
                    Name = "DetailListItem", Margin = new Thickness(0, index == 0 ? 0 : 2, 0, 0)
                };
                item.Bind(BackgroundProperty, this.GetResourceObservable("DetailRowFill"));
                rows.Add(item);
            }
            var button = (WebInfoItem)rows[index];
            var segment = sheet.Items[index];
            bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
            button.SetCompact(false, DesktopSettingsPage.GroupCorners(index, sheet.Items.Length));
            button.Update(sheet.Row, segment, ToolCards.Title(segment, UiText.Language, sheet.Items, index),
                tool ? ToolLabels.Summary(segment, UiText.Language) : StringValue(segment, "content"), tool, sheet.Live && index == sheet.Items.Length - 1, reduced);
        }
    }

    private void BeginDetailPageChange(bool animate)
    {
        _detailPageFade?.Finish();
        if (!animate || ReducedMotion || DetailContent.Children.Count == 0)
        {
            DetailContent.Children.Clear();
            return;
        }

        // Keep the outgoing viewport at its own scroll position while the next page starts at the top.
        var previous = new StackPanel { Spacing = DetailContent.Spacing, Width = DetailContent.Bounds.Width };
        var rows = DetailContent.Children.ToArray();
        DetailContent.Children.Clear();
        previous.Children.AddRange(rows);
        var layer = new Canvas { ClipToBounds = true, Margin = DetailScroll.Margin, Children = { previous } };
        Canvas.SetTop(previous, -DetailScroll.Offset.Y);
        var host = (Grid)DetailScroll.Parent!;
        Grid.SetRow(layer, Grid.GetRow(DetailScroll));
        host.Children.Insert(host.Children.IndexOf(DetailScroll), layer);
        _detailPageFade ??= new MaterialPageFade(this);
        _detailPageFade.Start(layer, DetailContent, () => host.Children.Remove(layer));
    }
}
