using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Storage;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using static AgoraDesktop.MessageFields;

namespace AgoraDesktop;

internal sealed class SegmentDetails(
    ChatDetailSheet DetailLayer, Control DetailBack, Control CloseDetails, ScrollViewer DetailScroll,
    TextBlock DetailTitle, StackPanel DetailContent, Func<bool> reduceMotion,
    Func<StoredMessage, List<JsonElement>> AssistantBlocks, Action<MarkdownView, StoredMessage, string, int> BindMarkdownMedia,
    Func<ToolDetailPanel> createToolPanel)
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

    internal void ShowGroupDetails(StoredMessage row, JsonElement selected, int index)
    {
        var sheet = new SegmentSheet(row, AssistantBlocks(row).Where(ToolCards.IsDetail).ToArray(), "") { Selected = index };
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
        var items = sheet.Grouped ? ToolCards.SheetGroup(blocks, sheet.Start) : blocks.Where(ToolCards.IsDetail).ToArray();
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

    internal void ShowGroupList(string title, StoredMessage row, JsonElement[] segments, int start)
    {
        var sheet = new SegmentSheet(row, segments, title, start, grouped: true);
        DetailLayer.Open(title, sheet);
        RenderDetailList(sheet, false);
    }

    internal bool BackDetails()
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
        bool reduced = reduceMotion();
        for (int index = 0; index < sheet.Items.Length; index++)
        {
            if (index == rows.Count)
            {
                int captured = index;
                var item = new MessageInfoItem((_, _) => OpenDetailItem(sheet, captured), sheet: true)
                {
                    Name = "DetailListItem", Margin = new Thickness(0, index == 0 ? 0 : 2, 0, 0)
                };
                item.Bind(MessageInfoItem.BackgroundProperty, DetailLayer.GetResourceObservable("DetailRowFill"));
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
            DetailContent.Children.Add(createToolPanel());
        var panel = (ToolDetailPanel)DetailContent.Children[0];
        panel.Update(segment, Agora.Execution.ToolDetails.Project(segment, UiText.Language));
    }
}
