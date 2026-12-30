using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Agora.Storage;
using Agora.Execution;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, bool> _expandedGroups = new();
    private readonly HashSet<string> _auxiliaryAppearances = new();
    private Control MessageRow(StoredMessage row, bool continuation = false, bool turnTail = true)
    {
        var content = new StackPanel { Margin = new Thickness(row.Role == StoredMessageRole.User ? 0 : 8,
            row.Role == StoredMessageRole.Model && continuation ? 0 : 8, row.Role == StoredMessageRole.User ? 0 : 8, 8) };
        content.Tag = row.Id;
        string text = StringValue(row.Payload.Element, "text");
        if (row.Id.StartsWith("compact_", StringComparison.Ordinal)) return CompactRow(row);
        if (row.Role == StoredMessageRole.User)
        {
            content.Children.Add(UserMessage(row, text));
            content.Children.Add(MessageActionHost(row));
            return content;
        }
        PresentAssistantRow(content, row, turnTail);
        return content;
    }

    // Project the current blocks first. A checkpoint may append a tool or change the
    // activity slot without invalidating any of the buttons above it.
    internal void PresentAssistantRow(StackPanel content, StoredMessage row, bool turnTail)
    {
        var blocks = AssistantBlocks(row);
        var desired = new List<Control>();
        RenderAssistantBlocks(desired, row, blocks);
        AddGenerationActivity(desired, row, blocks, content);
        if (turnTail) desired.Add(MessageActionHost(row));
        MessageLayout.ReconcileChildren(content, desired);
    }

    private List<JsonElement> AssistantBlocks(StoredMessage row)
    {
        var display = _graph == null ? row : DesktopRuntime.ResolveDisplayMessage(_graph, row);
        return ToolCards.Parts(display).ToList();
    }

    private Control UserMessage(StoredMessage row, string text)
    {
        var textBody = new SearchableTextBlock
        {
            Name = "SearchableUserBody", Text = text.Length > 8192 ? "" : text, Classes = { "body" }, UseMaxContentWidth = true
        };
        textBody.HorizontalAlignment = HorizontalAlignment.Left;
        var body = new StackPanel();
        var attachments = UserAttachments(row, text.Length != 0);
        if (attachments is not null) body.Children.Add(attachments);
        else textBody.HorizontalAlignment = HorizontalAlignment.Center;
        if (text.Length != 0)
        {
            if (text.Length < 24 && !text.Contains('\n')) body.Children.Add(textBody);
            else body.Children.Add(new UserDisclosure(textBody, text, _mounted.ExpandedUsers.Contains(row.Id),
                () => ReducedMotion, () => ShowSelectableText(text), expanded =>
                {
                    if (expanded) _mounted.ExpandedUsers.Add(row.Id);
                    else _mounted.ExpandedUsers.Remove(row.Id);
                }));
        }
        var bubble = new Border { Name = "UserBubble", Tag = row.Id, MaxWidth = 300, MinWidth = 54,
            CornerRadius = new CornerRadius(27, 27, 6, 27), Padding = new Thickness(15), Child = body };
        bubble.Bind(BackgroundProperty, this.GetResourceObservable("PrimaryContainer"));
        textBody.Bind(ForegroundProperty, this.GetResourceObservable("OnPrimaryContainer"));
        var hover = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        var edit = MessageButton("EditMessage", UiText.Get("Edit"), EditGeometry);
        edit.Tag = row.Id; edit.Classes.Add("userHover"); edit.IsEnabled = MessageCommandsEnabled(row);
        edit.Click += async (_, e) => { e.Handled = true; await EditRowAsync(row); };
        var more = MessageButton("UserMessageMore", UiText.Get("Options"), MoreGeometry);
        more.Tag = row.Id; more.Classes.Add("userHover");
        more.Click += (_, e) => { e.Handled = true; OpenMessageMenu(more, UserMenuEntries(row)); };
        bubble.ContextRequested += (_, e) => { e.Handled = true; OpenMessageMenu(more, UserMenuEntries(row)); };
        hover.Children.Add(edit); hover.Children.Add(more);
        return new UserMessagePanel(bubble, hover);
    }

    private Control ThinkingGroup(StoredMessage row, JsonElement[] segments, int index, bool current, bool streamItems,
        bool autoActive, bool autoExpand, bool afterAnswer)
    {
        string key = row.Id + ":" + index;
        bool expanded = ApplyGroupExpansion(key, autoActive, autoExpand);
        bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling or StoredMessageStatus.Sending;
        var (title, liveBase, icon, liveSampledAt) =
            ToolCards.Group(row, segments, live, current, true, UiText.Language);
        bool loading = icon == "LOADING";
        string geometry = icon switch { "TOOL" => BuildGeometry, "IMAGE" => MessageInfoItem.ImageGeometry, _ => ThoughtGeometry };
        int viewport = icon == "THINKING" ? 960 : 24;
        var display = _runtime.Settings.Read().Element;
        bool sheet = StringValue(display, "thinkingSegmentDisplayMode") == "bottom_sheet" &&
            StringValue(display, "toolCallDisplayMode") != "timeline";
        var items = segments.Select((segment, segmentIndex) => SegmentOption(row, segment, index + segmentIndex,
            streamItems && segmentIndex == segments.Length - 1, segments, segmentIndex)).ToArray();
        foreach (var item in items) ((MessageInfoItem)((SegmentAppearance)item).Child!).SetCompact(true, new CornerRadius(18));
        Action<string>? open = sheet ? text => ShowGroupList(text, row, segments, index) : null;
        var cacheKey = (row.Id, index);
        if (!_mounted.Groups.TryGetValue(cacheKey, out var view))
        {
            view = new MessageInfoGroup(title, geometry, viewport,
                items, expanded, ReducedMotion, value => _expandedGroups[key] = value, open,
                _auxiliaryAppearances.Add("group:" + key) && live, loading, liveBase, liveSampledAt);
            _mounted.Groups.Add(cacheKey, view);
        }
        else
        {
            view.Update(title, geometry, viewport, items, open, loading, liveBase, liveSampledAt, ReducedMotion);
            if (view.Expanded != expanded) view.SetExpanded(expanded);
        }
        view.Margin = new Thickness(-4, afterAnswer ? 14 : 6, -4, 4);
        return view;
    }

    private Control SegmentOption(StoredMessage row, JsonElement segment, int index, bool streaming,
        JsonElement[] members, int ordinal, Decorator? surface = null)
    {
        bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
        string label = ToolCards.Title(segment, UiText.Language, members, ordinal);
        string summary = tool ? ToolLabels.Summary(segment, UiText.Language) : StringValue(segment, "content");
        var key = (row.Id, index);
        if (!_mounted.Items.TryGetValue(key, out var option))
        {
            var item = new MessageInfoItem((message, selected) => ShowGroupDetails(message, selected, index));
            bool entering = _auxiliaryAppearances.Add("segment:" + row.Id + ":" + index) &&
                row.Status is StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling or StoredMessageStatus.Sending;
            option = (item, new SegmentAppearance(item, entering, tool, ReducedMotion));
            _mounted.Items.Add(key, option);
        }
        var owner = surface ?? option.Appearance;
        if (!ReferenceEquals(owner.Child, option.Item))
        {
            if (option.Item.Parent is Decorator previous) previous.Child = null;
            owner.Child = option.Item;
        }
        option.Item.Update(row, segment, label, summary, tool, streaming, ReducedMotion);
        return option.Appearance;
    }

    private static string StringValue(JsonElement value, string name, string fallback = "") =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() ?? fallback : fallback;
    private static SelectableTextBlock AnswerText(string text) => new() { Text = text, Classes = { "body", "answerBody" } };
    internal const string BuildGeometry = "M12.09 2.91 C10.08 0.9 7.07 0.49 4.65 1.67 L8.28 5.3 C8.67 5.69 8.67 6.32 8.28 6.71 L6.69 8.3 C6.3 8.7 5.67 8.7 5.28 8.3 L1.65 4.67 C0.48 7.1 0.89 10.09 2.9 12.1 C4.76 13.96 7.48 14.45 9.79 13.58 L17.75 21.54 C18.78 22.57 20.44 22.57 21.46 21.54 C22.49 20.51 22.49 18.85 21.46 17.83 L13.54 9.9 C14.46 7.56 13.98 4.8 12.09 2.91 z";
    internal const string ThoughtGeometry = "M390,840Q339,840 302,804.5Q265,769 260,719Q200,711 160,666Q120,621 120,560Q120,539 125.5,518.5Q131,498 142,480Q131,462 125.5,442Q120,422 120,400Q120,339 160,294.5Q200,250 259,242Q262,191 300,155.5Q338,120 390,120Q416,120 438.5,130Q461,140 480,157Q498,140 521,130Q544,120 570,120Q622,120 659.5,155Q697,190 700,241Q759,249 799.5,294Q840,339 840,400Q840,422 834.5,442Q829,462 818,480Q829,498 834.5,518.5Q840,539 840,560Q840,622 799.5,666.5Q759,711 699,719Q694,769 657.5,804.5Q621,840 570,840Q545,840 521.5,830.5Q498,821 480,804Q461,821 438,830.5Q415,840 390,840ZM520,250L520,710Q520,731 534.5,745.5Q549,760 570,760Q590,760 604.5,744Q619,728 620,708Q599,700 581.5,686.5Q564,673 550,654Q540,640 542.5,624Q545,608 559,598Q573,588 589,590.5Q605,593 615,607Q626,623 643,631.5Q660,640 680,640Q713,640 736.5,616.5Q760,593 760,560Q760,555 759.5,550Q759,545 757,540Q740,550 720.5,555Q701,560 680,560Q663,560 651.5,548.5Q640,537 640,520Q640,503 651.5,491.5Q663,480 680,480Q713,480 736.5,456.5Q760,433 760,400Q760,367 736.5,344Q713,321 680,320Q669,338 651.5,351.5Q634,365 613,373Q597,379 582,372Q567,365 562,349Q557,333 563.5,318Q570,303 586,298Q601,293 610.5,280Q620,267 620,250Q620,229 605.5,214.5Q591,200 570,200Q549,200 534.5,214.5Q520,229 520,250ZM440,710L440,250Q440,229 425.5,214.5Q411,200 390,200Q369,200 354.5,214.5Q340,229 340,250Q340,266 349,279.5Q358,293 373,298Q389,303 396,318Q403,333 398,349Q392,365 377,372Q362,379 346,373Q325,365 307.5,351.5Q290,338 279,320Q247,321 223.5,344.5Q200,368 200,400Q200,433 223.5,456.5Q247,480 280,480Q297,480 308.5,491.5Q320,503 320,520Q320,537 308.5,548.5Q297,560 280,560Q259,560 239.5,555Q220,550 203,540Q201,545 200.5,550Q200,555 200,560Q200,593 223.5,616.5Q247,640 280,640Q300,640 317,631.5Q334,623 345,607Q355,593 371,590.5Q387,588 401,598Q415,608 417.5,624Q420,640 410,654Q396,673 378,687Q360,701 339,709Q340,729 355,744.5Q370,760 390,760Q411,760 425.5,745.5Q440,731 440,710Z";
    private const string DownGeometry = "M8.12 9.29 L12 13.17 L15.88 9.29 C16.27 8.9 16.9 8.9 17.29 9.29 C17.68 9.68 17.68 10.31 17.29 10.7 L12.7 15.29 C12.31 15.68 11.68 15.68 11.29 15.29 L6.7 10.7 C6.31 10.31 6.31 9.68 6.7 9.29 C7.09 8.91 7.73 8.9 8.12 9.29 z";
    internal const string RightGeometry = "M9.29 15.88 L13.17 12 L9.29 8.12 C8.9 7.73 8.9 7.1 9.29 6.71 C9.68 6.32 10.31 6.32 10.7 6.71 L15.29 11.3 C15.68 11.69 15.68 12.32 15.29 12.71 L10.7 17.3 C10.31 17.69 9.68 17.69 9.29 17.3 C8.91 16.91 8.9 16.27 9.29 15.88 z";


    // Android AssistantMessageContent: the inline activity slot (retry or breathing dot, or the
    // inline terminal line when there is no answer), the answer error bar and the stopped bar.
    // All three read the shared MessagePresentation so the native surface and the WebUI agree.
    private void AddGenerationActivity(List<Control> content, StoredMessage row, List<JsonElement> blocks, StackPanel mounted)
    {
        string language = UiText.Language;
        var display = _runtime.Settings.Read().Element;
        string mode = MessagePresentation.NormalizeToolCallDisplayMode(StringValue(display, "toolCallDisplayMode"));
        bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
        var presented = _graph is null ? row : DesktopRuntime.ResolveDisplayMessage(_graph, row);
        var presentation = MessagePresentation.Content(presented, live, mode,
            StringValue(display, "thinkingSegmentDisplayMode"), ToolStrings.Get(language, "failed_to_generate"));
        string? retryText = MessagePresentation.RetryText(row, language);
        bool stopping = _composerSends.IsStopping(_conversationId);
        var inline = MessagePresentation.InlineActivityPresentation(presentation, stopping, retryText);
        string? terminal = presentation.InlineTerminalText(row, live, ToolStrings.Get(language, "generation_stopped"));
        bool precededByCard = presentation.TerminalImmediatelyFollowsCard(presentation.AnswerBodyText ?? "");
        if (row.Role == StoredMessageRole.Model &&
            (inline.Mode != AssistantInlineActivityMode.None || inline.RetainLayout || terminal != null))
        {
            double top = precededByCard ? 12 : 0;
            var retained = terminal == null && retryText == null
                ? mounted.Children.OfType<Grid>().FirstOrDefault(g => g.Name == "GenerationInlineSlot" &&
                    g.Children.Count == 1 && g.Children[0] is GenerationDot && g.Margin.Top == top)
                : null;
            var slot = retained ?? InlineActivitySlot(row, presentation, inline, stopping, retryText, terminal, language, top);
            // Compose draws the slot after the timeline block and before the compact answer body.
            bool sheet = mode != "timeline" && StringValue(display, "thinkingSegmentDisplayMode") == "bottom_sheet";
            bool compactBody = sheet && !blocks.Any(ToolCards.IsImage);
            if (compactBody && content.Count > 0 && content[^1] is MarkdownView)
                content.Insert(content.Count - 1, slot);
            else content.Add(slot);
        }
        if (presentation.ShowsErrorBar)
            content.Add(ErrorBar(presentation.ErrorContent!.ErrorText, language, precededByCard ? 12 : 8));
        else if (presentation.ShowsStoppedBar(row, live))
            content.Add(StoppedBar(ToolStrings.Get(language, "generation_stopped"), precededByCard ? 12 : 8));
    }

    private Control InlineActivitySlot(StoredMessage row, AssistantContentPresentation presentation,
        AssistantInlineActivityPresentation inline, bool stopping, string? retryText, string? terminal,
        string language, double top)
    {
        var slot = new Grid { Name = "GenerationInlineSlot", MinHeight = 24, Margin = new Thickness(0, top, 0, 0) };
        if (terminal != null)
        {
            if (presentation.ErrorContent != null)
                slot.Children.Add(ErrorBar(presentation.ErrorContent.ErrorText, language, 0));
            else slot.Children.Add(TerminalText(terminal, false, false));
            return slot;
        }
        // While stopping, Compose drops the owned mode but keeps the previously retained activity
        // in the layout, so the same dot or retry line stays visible until the stop settles.
        var owned = MessagePresentation.InlineActivityMode(presentation.GenerationActive,
            presentation.HasAnswerContent, presentation.MergedSegments.Any(MessagePresentation.IsInfoSegment), retryText);
        var visible = stopping ? owned : inline.Mode;
        if (visible == AssistantInlineActivityMode.Retry && retryText is not null)
        {
            string label = retryText + "...";
            if (!_mounted.Retries.TryGetValue(row.Id, out var cached) || cached.Label != label)
            {
                cached = (label, new RetryActivity(label, ReducedMotion));
                _mounted.Retries[row.Id] = cached;
            }
            if (cached.View.Parent is Panel previous) previous.Children.Remove(cached.View);
            slot.Children.Add(cached.View);
        }
        else slot.Children.Add(new GenerationDot(ReducedMotion));
        return slot;
    }

    // GenerationTerminalText: ChatType.body at onSurfaceVariant 55%, 24dp minimum height.
    private Control TerminalText(string text, bool selectable, bool fillWidth)
    {
        Control body = selectable
            ? new SelectableTextBlock { Text = text, FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap, Classes = { "body" } }
            : new TextBlock { Text = text, FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap };
        body.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("FaintInk"));
        return new Grid { MinHeight = 24, HorizontalAlignment = fillWidth ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            Children = { body } };
    }

    // GenerationErrorBar: fillMaxWidth, padding(top, bottom 4), normalized selectable text.
    // Compose adds a Local help action only for Local: models; the desktop has no local provider.
    private Control ErrorBar(string errorText, string language, double top)
    {
        var column = new StackPanel { Name = "GenerationErrorBar", HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, top, 0, 4) };
        column.Children.Add(TerminalText(GenerationErrorText.Normalize(language, errorText), true, true));
        return column;
    }

    private Control StoppedBar(string text, double top)
    {
        var bar = TerminalText(text, false, false);
        bar.Margin = new Thickness(0, top, 0, 0);
        return bar;
    }

    private readonly Dictionary<string, bool> _autoGroupStates = new();

    private static bool IsInfoSegment(JsonElement segment) => ToolCards.IsDetail(segment);

    private void RenderAssistantBlocks(List<Control> content, StoredMessage row, List<JsonElement> blocks)
    {
        var display = _runtime.Settings.Read().Element;
        string mode = MessagePresentation.NormalizeToolCallDisplayMode(StringValue(display, "toolCallDisplayMode"));
        bool sheet = mode != "timeline" && StringValue(display, "thinkingSegmentDisplayMode") == "bottom_sheet";
        bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
        bool autoExpand = mode == "grouped_timeline" && !sheet &&
            (!display.TryGetProperty("autoExpandActiveGroup", out var auto) || auto.ValueKind == JsonValueKind.True);
        var visible = blocks.Where(segment => IsInfoSegment(segment) || ToolCards.IsVisibleAnswer(segment)).ToArray();
        if (sheet && !visible.Any(ToolCards.IsImage))
        {
            var details = visible.Where(IsInfoSegment).ToArray();
            var presentation = MessagePresentation.Content(row, live, mode,
                StringValue(display, "thinkingSegmentDisplayMode"), ToolStrings.Get(UiText.Language, "failed_to_generate"));
            if (details.Length > 0) content.Add(ThinkingGroup(row, details, 0, !presentation.HasAnswerContent, live, false, false, false));
            string answer = string.Concat(visible.Where(ToolCards.IsVisibleAnswer)
                .Select(segment => StringValue(segment, "content")));
            if (answer.Length > 0) content.Add(AnswerMarkdown(row, answer, 0, live && !IsInfoSegment(visible[^1])));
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
                    content.Add(AnswerMarkdown(row, answer, answerIndex++, live && index == lastVisible, answerOffset));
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
                content.Add(TimelineCard(row, timelineItems, detail++, previous, next, previousVisibleWasAnswer,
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
            content.Add(ThinkingGroup(row, group.ToArray(), startDetail, live && end > lastVisible,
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
        if (!_mounted.Cards.TryGetValue(key, out var card))
        {
            var surface = new TimelineSurface { HorizontalAlignment = HorizontalAlignment.Stretch };
            surface.Bind(BackgroundProperty, this.GetResourceObservable("Tonal2"));
            bool entering = _auxiliaryAppearances.Add("card:" + row.Id + ":" + index) &&
                row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
            card = (surface, new SegmentAppearance(surface, entering,
                StringValue(segment, "type") is "tool" or "hosted_tool", ReducedMotion));
            _mounted.Cards.Add(key, card);
        }
        SegmentOption(row, segment, index, streaming, details, index, card.Surface);
        var corners = previous ? next ? new CornerRadius(5) : new CornerRadius(5, 5, 24, 24)
            : next ? new CornerRadius(24, 24, 5, 5) : new CornerRadius(24);
        _mounted.Items[key].Item.SetCompact(false, card.Surface.CornerRadius == default ? corners : card.Surface.CornerRadius);
        card.Surface.SetCorners(corners, ReducedMotion);
        card.Appearance.Margin = new Thickness(-4, afterAnswer ? 14 : previous ? 2 : 6, -4, next ? 0 : 4);
        return card.Appearance;
    }
}
