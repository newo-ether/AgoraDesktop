using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Storage;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, bool> _autoGroupStates = new();
    private readonly Dictionary<(string Row, int Segment), (WebTimelineSurface Surface, WebSegmentAppearance Appearance)> _infoCards = new();

    private static bool IsInfoSegment(JsonElement segment) => ToolCards.IsDetail(segment);

    private void RenderAssistantBlocks(StackPanel content, StoredMessage row, List<JsonElement> blocks)
    {
        var display = _runtime.Settings.Read().Element;
        string mode = StringValue(display, "toolCallDisplayMode");
        if (mode is not ("compact" or "timeline")) mode = "grouped_timeline";
        bool sheet = mode != "timeline" && StringValue(display, "thinkingSegmentDisplayMode") == "bottom_sheet";
        bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
        bool autoExpand = mode == "grouped_timeline" && !sheet &&
            (!display.TryGetProperty("autoExpandActiveGroup", out var auto) || auto.ValueKind == JsonValueKind.True);
        var visible = blocks.Where(segment => IsInfoSegment(segment) || ToolCards.IsVisibleAnswer(segment)).ToArray();
        if ((mode == "compact" || sheet) && !visible.Any(ToolCards.IsImage))
        {
            var details = visible.Where(IsInfoSegment).ToArray();
            var presentation = MessagePresentation.Content(row, live, mode,
                StringValue(display, "thinkingSegmentDisplayMode"), ToolStrings.Get(UiText.Language, "failed_to_generate"));
            if (details.Length > 0) content.Children.Add(ThinkingGroup(row, details, 0, !presentation.HasAnswerContent, live, false, false, false));
            string answer = string.Concat(visible.Where(ToolCards.IsVisibleAnswer)
                .Select(segment => StringValue(segment, "content")));
            if (answer.Length > 0) content.Children.Add(AnswerMarkdown(row, answer, 0, live && !IsInfoSegment(visible[^1])));
            return;
        }
        var timelineItems = mode == "timeline" ? blocks.Where(IsInfoSegment).ToArray() : [];
        int lastVisible = -1;
        for (int i = blocks.Count - 1; i >= 0; i--)
            if (ToolCards.IsVisibleAnswer(blocks[i]) || IsInfoSegment(blocks[i])) { lastVisible = i; break; }
        int detail = 0, answerIndex = 0, answerOffset = 0;
        bool previousVisibleWasAnswer = false;
        for (int index = 0; index < blocks.Count; index++)
        {
            var segment = blocks[index];
            if (StringValue(segment, "type") == "answer")
            {
                var answer = StringValue(segment, "content");
                if (!string.IsNullOrWhiteSpace(answer))
                {
                    content.Children.Add(AnswerMarkdown(row, answer, answerIndex++, live && index == lastVisible, answerOffset));
                    previousVisibleWasAnswer = true;
                }
                answerOffset += answer.Length;
                continue;
            }
            if (!IsInfoSegment(segment)) continue;
            if (mode == "timeline")
            {
                var position = ToolCards.TimelineSegmentGroupPosition(blocks, index);
                bool previous = position is SegmentGroupPosition.Middle or SegmentGroupPosition.Last;
                bool next = position is SegmentGroupPosition.First or SegmentGroupPosition.Middle;
                content.Children.Add(TimelineCard(row, timelineItems, detail++, previous, next, previousVisibleWasAnswer,
                    live && index == lastVisible));
                previousVisibleWasAnswer = false;
                continue;
            }
            int end = ToolCards.GroupedInfoBlockEndExclusive(blocks, index);
            var group = new List<JsonElement>();
            for (int cursor = index; cursor < end; cursor++)
                if (IsInfoSegment(blocks[cursor])) group.Add(blocks[cursor]);
            int startDetail = detail;
            detail += group.Count;
            content.Children.Add(ThinkingGroup(row, group.ToArray(), startDetail, live && end > lastVisible,
                live && end > lastVisible, live && end == blocks.Count, autoExpand, previousVisibleWasAnswer));
            previousVisibleWasAnswer = false;
            index = end - 1;
        }
    }

    private bool ApplyGroupExpansion(string key, bool active, bool enabled)
    {
        bool expanded = _expandedGroups.GetValueOrDefault(key, enabled && active && !_autoGroupStates.ContainsKey(key));
        if (!enabled)
        {
            if (active) _autoGroupStates.Remove(key); else _autoGroupStates[key] = false;
            return expanded;
        }
        if (!_autoGroupStates.TryGetValue(key, out bool wasActive) || !wasActive)
        {
            _autoGroupStates[key] = active;
            if (active) expanded = true;
        }
        else if (!active) { _autoGroupStates[key] = false; expanded = false; }
        _expandedGroups[key] = expanded;
        return expanded;
    }

    private Control TimelineCard(StoredMessage row, JsonElement[] details, int index, bool previous, bool next,
        bool afterAnswer, bool streaming)
    {
        var segment = details[index];
        var key = (row.Id, index);
        if (!_infoCards.TryGetValue(key, out var card))
        {
            var surface = new WebTimelineSurface { HorizontalAlignment = HorizontalAlignment.Stretch };
            surface.Bind(BackgroundProperty, this.GetResourceObservable("Tonal2"));
            bool entering = _auxiliaryAppearances.Add("card:" + row.Id + ":" + index) &&
                row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
            card = (surface, new WebSegmentAppearance(surface, entering,
                StringValue(segment, "type") is "tool" or "hosted_tool", ReducedMotion));
            _infoCards.Add(key, card);
        }
        var item = SegmentOption(row, segment, index, streaming, details, index);
        if (item.Parent is Panel itemParent) itemParent.Children.Remove(item);
        else if (item.Parent is Decorator owner) owner.Child = null;
        ((WebSegmentAppearance)item).Child = null;
        card.Surface.Child = _infoItems[key].Item;
        var corners = previous ? next ? new CornerRadius(5) : new CornerRadius(5, 5, 24, 24)
            : next ? new CornerRadius(24, 24, 5, 5) : new CornerRadius(24);
        _infoItems[key].Item.SetCompact(false, card.Surface.CornerRadius == default ? corners : card.Surface.CornerRadius);
        card.Surface.SetCorners(corners, ReducedMotion);
        card.Appearance.Margin = new Thickness(-4, afterAnswer ? 14 : previous ? 2 : 6, -4, next ? 0 : 4);
        if (card.Appearance.Parent is Panel parent) parent.Children.Remove(card.Appearance);
        return card.Appearance;
    }
}
