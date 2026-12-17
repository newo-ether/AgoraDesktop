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

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, bool> _expandedGroups = new();
    private readonly Dictionary<(string Row, int Group), WebInfoGroup> _infoGroups = new();
    private readonly Dictionary<(string Row, int Segment), (WebInfoItem Item, WebSegmentAppearance Appearance)> _infoItems = new();
    private readonly HashSet<string> _auxiliaryAppearances = new();
    private Control MessageRow(StoredMessage row)
    {
        var content = new StackPanel { Margin = new Thickness(row.Role == StoredMessageRole.User ? 0 : 8, 8,
            row.Role == StoredMessageRole.User ? 0 : 8, 8) };
        content.Tag = row.Id;
        string text = StringValue(row.Payload.Element, "text");
        if (row.Id.StartsWith("compact_", StringComparison.Ordinal)) return CompactRow(row);
        if (row.Role == StoredMessageRole.User)
        {
            content.Children.Add(UserMessage(row, text));
            content.Children.Add(MessageActionHost(row));
            return content;
        }
        var blocks = AssistantBlocks(row);
        RenderAssistantBlocks(content, row, blocks);
        if (ToolAttachments(blocks) is { } media) content.Children.Add(media);
        AddGenerationActivity(content, row, blocks);
        content.Children.Add(MessageActionHost(row));
        return content;
    }

    private List<JsonElement> AssistantBlocks(StoredMessage row)
    {
        var payload = (_graph == null ? row : Agora.Execution.DesktopRuntime.ResolveDisplayMessage(_graph, row)).Payload.Element;
        var blocks = new List<JsonElement>();
        if (payload.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
            blocks.AddRange(segments.EnumerateArray());
        bool hasAnswer = blocks.Any(segment => StringValue(segment, "type") == "answer");
        bool hasThought = blocks.Any(segment => StringValue(segment, "type") == "thought");
        if (!hasThought && StringValue(payload, "thoughts") is { Length: > 0 } thought)
            blocks.Insert(0, JsonSerializer.SerializeToElement(new { type = "thought", content = thought }));
        string text = StringValue(payload, "text");
        if (!hasAnswer && text.Length != 0) blocks.Add(JsonSerializer.SerializeToElement(new { type = "answer", content = text }));
        return blocks;
    }

    private Control UserMessage(StoredMessage row, string text)
    {
        var textBody = new WebSearchText
        {
            Name = "SearchableUserBody", Text = text, Classes = { "body" }, UseMaxContentWidth = true
        };
        textBody.HorizontalAlignment = HorizontalAlignment.Left;
        var body = new StackPanel();
        var attachments = UserAttachments(row, text.Length != 0);
        if (attachments is not null) body.Children.Add(attachments);
        else textBody.HorizontalAlignment = HorizontalAlignment.Center;
        if (text.Length != 0) body.Children.Add(textBody);
        var bubble = new Border { Name = "UserBubble", Tag = row.Id, MaxWidth = 300, MinWidth = 54,
            CornerRadius = new CornerRadius(27, 27, 6, 27), Padding = new Thickness(15), Child = body };
        bubble.Bind(BackgroundProperty, this.GetResourceObservable("PrimaryContainer"));
        textBody.Bind(ForegroundProperty, this.GetResourceObservable("OnPrimaryContainer"));
        var hover = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        var edit = MessageButton("EditMessage", "Edit", EditGeometry);
        edit.Tag = row.Id; edit.Classes.Add("userHover"); edit.IsEnabled = MessageCommandsEnabled(row);
        edit.Click += async (_, e) => { e.Handled = true; await EditRowAsync(row); };
        var more = MessageButton("UserMessageMore", "Options", MoreGeometry);
        more.Tag = row.Id; more.Classes.Add("userHover");
        more.Click += (_, e) => { e.Handled = true; OpenMessageMenu(more, UserMenuEntries(row)); };
        bubble.ContextRequested += (_, e) => { e.Handled = true; OpenMessageMenu(more, UserMenuEntries(row)); };
        hover.Children.Add(edit); hover.Children.Add(more);
        return new WebUserMessage(bubble, hover);
    }

    private (string Title, long? LiveBase, bool ToolIcon) GroupTitle(StoredMessage row, JsonElement[] segments, bool current)
    {
        static long Duration(JsonElement value, string key) =>
            value.TryGetProperty(key, out var part) && part.ValueKind == JsonValueKind.Number &&
            part.TryGetInt64(out long ms) && ms > 0 && ms <= TimeSpan.MaxValue.TotalMilliseconds ? ms : 0;

        var payload = row.Payload.Element;
        int tools = segments.Count(segment => StringValue(segment, "type") is "tool" or "hosted_tool");
        var thoughts = segments.Where(segment => StringValue(segment, "type") == "thought").ToArray();
        long duration = thoughts.Sum(segment => Duration(segment, "durationMs"));
        if (duration == 0 && thoughts.Length > 0) duration = Duration(payload, "thoughtTimeMs");
        if (current && row.Status == StoredMessageStatus.Thinking && thoughts.Length > 0)
        {
            var custom = StringValue(payload, "thoughtTitle");
            if (!string.IsNullOrWhiteSpace(custom) && custom != "Thinking...") return (custom, null, false);
            return (WebInfoGroup.DurationTitle(duration, true), duration, false);
        }
        bool toolIcon = tools > 0 && duration == 0;
        if (current && (row.Status == StoredMessageStatus.ToolCalling ||
            StringValue(segments[^1], "toolState") is "calling" or "running" or "in_progress"))
            return (SegmentTitle(segments[^1]), null, toolIcon);
        if (thoughts.Length == 0)
            return (tools > 0 ? $"Called {tools} tools" : SegmentTitle(segments[^1]), null, toolIcon);
        var title = duration > 0 ? WebInfoGroup.DurationTitle(duration, false) : "Thought for a while";
        return (tools > 0 ? $"{title}, called {tools} tools" : title, null, toolIcon);
    }

    private Control ThinkingGroup(StoredMessage row, JsonElement[] segments, int index, bool current,
        bool autoActive, bool autoExpand, bool afterAnswer)
    {
        string key = row.Id + ":" + index;
        bool expanded = ApplyGroupExpansion(key, autoActive, autoExpand);
        var (title, liveBase, tool) = GroupTitle(row, segments, current);
        bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling or StoredMessageStatus.Sending;
        var display = _runtime.Settings.Read().Element;
        bool sheet = StringValue(display, "thinkingSegmentDisplayMode") == "bottom_sheet" &&
            StringValue(display, "toolCallDisplayMode") != "timeline";
        var items = segments.Select((segment, segmentIndex) => SegmentOption(row, segment, index + segmentIndex,
            live && current && segmentIndex == segments.Length - 1)).ToArray();
        foreach (var item in items) ((WebInfoItem)((WebSegmentAppearance)item).Child!).SetCompact(true, new CornerRadius(18));
        Action<string>? open = sheet ? text => ShowGroupList(text, row, segments) : null;
        var cacheKey = (row.Id, index);
        if (!_infoGroups.TryGetValue(cacheKey, out var view))
        {
            view = new WebInfoGroup(title, tool ? BuildGeometry : ThoughtGeometry, tool ? 24 : 960,
                items, expanded, ReducedMotion, value => _expandedGroups[key] = value, open,
                _auxiliaryAppearances.Add("group:" + key) && live, current, liveBase);
            _infoGroups.Add(cacheKey, view);
        }
        else
        {
            view.Update(title, tool ? BuildGeometry : ThoughtGeometry, tool ? 24 : 960, items, open, current, liveBase, ReducedMotion);
            if (view.Expanded != expanded) view.SetExpanded(expanded);
        }
        view.Margin = new Thickness(-4, afterAnswer ? 14 : 6, -4, 4);
        if (view.Parent is Panel parent) parent.Children.Remove(view);
        return view;
    }

    private Control SegmentOption(StoredMessage row, JsonElement segment, int index, bool streaming)
    {
        bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
        string label = SegmentTitle(segment);
        string summary = tool ? ToolSummary(segment) : StringValue(segment, "content");
        if (StringValue(segment, "type") == "transcription" && summary.Length == 0) summary = "Image transcription is empty.";
        var key = (row.Id, index);
        if (!_infoItems.TryGetValue(key, out var option))
        {
            var item = new WebInfoItem((message, selected) => ShowGroupDetails(message, selected, index));
            bool entering = _auxiliaryAppearances.Add("segment:" + row.Id + ":" + index) &&
                row.Status is StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling or StoredMessageStatus.Sending;
            option = (item, new WebSegmentAppearance(item, entering, tool, ReducedMotion));
            _infoItems.Add(key, option);
        }
        if (option.Item.Parent is Decorator previous && !ReferenceEquals(previous, option.Appearance)) previous.Child = null;
        option.Appearance.Child = option.Item;
        option.Item.Update(row, segment, label, summary, tool, streaming, ReducedMotion);
        return option.Appearance;
    }

    private string ToolDisplayName(string name)
    {
        foreach (var server in _runtime.Mcp.Snapshots)
            foreach (var remote in _runtime.Mcp.RemoteTools(server.Id))
                if (Agora.Execution.McpRegistry.PublicName(server.Id, remote.Name) == name) return server.Name + "/" + TitleWords(remote.Name);
        return name.StartsWith("mcp_", StringComparison.Ordinal) ? "MCP tool" : TitleWords(name);
    }
    private static string TitleWords(string value) => string.Join(" ", value.Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
    private static string ToolSummary(JsonElement segment) => StringValue(segment, "toolState") switch
    {
        "running" when segment.TryGetProperty("toolProgressPercent", out var percent) => $"{StringValue(segment, "content")} · {percent.GetInt32()}%",
        "running" when StringValue(segment, "content").TrimEnd() is { Length: > 0 } output => output[(output.LastIndexOf('\n') + 1)..],
        "calling" or "running" => "Running\u2026", "stopped" => "Stopped", "failed" => StringValue(segment, "toolResult", "Failed"),
        "empty" => "No result returned", "background_running" => "Running in background", _ => "Completed"
    };
    private static string StringValue(JsonElement value, string name, string fallback = "") =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() ?? fallback : fallback;
    private static SelectableTextBlock AnswerText(string text) => new() { Text = text, Classes = { "body", "answerBody" } };
    private static WebIcon ChatIcon(string geometry, int size, double viewport = 24) => new() { Data = StreamGeometry.Parse(geometry), Width = size, Height = size, Viewport = viewport };
    private const string BuildGeometry = "M12.09 2.91 C10.08 0.9 7.07 0.49 4.65 1.67 L8.28 5.3 C8.67 5.69 8.67 6.32 8.28 6.71 L6.69 8.3 C6.3 8.7 5.67 8.7 5.28 8.3 L1.65 4.67 C0.48 7.1 0.89 10.09 2.9 12.1 C4.76 13.96 7.48 14.45 9.79 13.58 L17.75 21.54 C18.78 22.57 20.44 22.57 21.46 21.54 C22.49 20.51 22.49 18.85 21.46 17.83 L13.54 9.9 C14.46 7.56 13.98 4.8 12.09 2.91 z";
    internal const string ThoughtGeometry = "M390,840Q339,840 302,804.5Q265,769 260,719Q200,711 160,666Q120,621 120,560Q120,539 125.5,518.5Q131,498 142,480Q131,462 125.5,442Q120,422 120,400Q120,339 160,294.5Q200,250 259,242Q262,191 300,155.5Q338,120 390,120Q416,120 438.5,130Q461,140 480,157Q498,140 521,130Q544,120 570,120Q622,120 659.5,155Q697,190 700,241Q759,249 799.5,294Q840,339 840,400Q840,422 834.5,442Q829,462 818,480Q829,498 834.5,518.5Q840,539 840,560Q840,622 799.5,666.5Q759,711 699,719Q694,769 657.5,804.5Q621,840 570,840Q545,840 521.5,830.5Q498,821 480,804Q461,821 438,830.5Q415,840 390,840ZM520,250L520,710Q520,731 534.5,745.5Q549,760 570,760Q590,760 604.5,744Q619,728 620,708Q599,700 581.5,686.5Q564,673 550,654Q540,640 542.5,624Q545,608 559,598Q573,588 589,590.5Q605,593 615,607Q626,623 643,631.5Q660,640 680,640Q713,640 736.5,616.5Q760,593 760,560Q760,555 759.5,550Q759,545 757,540Q740,550 720.5,555Q701,560 680,560Q663,560 651.5,548.5Q640,537 640,520Q640,503 651.5,491.5Q663,480 680,480Q713,480 736.5,456.5Q760,433 760,400Q760,367 736.5,344Q713,321 680,320Q669,338 651.5,351.5Q634,365 613,373Q597,379 582,372Q567,365 562,349Q557,333 563.5,318Q570,303 586,298Q601,293 610.5,280Q620,267 620,250Q620,229 605.5,214.5Q591,200 570,200Q549,200 534.5,214.5Q520,229 520,250ZM440,710L440,250Q440,229 425.5,214.5Q411,200 390,200Q369,200 354.5,214.5Q340,229 340,250Q340,266 349,279.5Q358,293 373,298Q389,303 396,318Q403,333 398,349Q392,365 377,372Q362,379 346,373Q325,365 307.5,351.5Q290,338 279,320Q247,321 223.5,344.5Q200,368 200,400Q200,433 223.5,456.5Q247,480 280,480Q297,480 308.5,491.5Q320,503 320,520Q320,537 308.5,548.5Q297,560 280,560Q259,560 239.5,555Q220,550 203,540Q201,545 200.5,550Q200,555 200,560Q200,593 223.5,616.5Q247,640 280,640Q300,640 317,631.5Q334,623 345,607Q355,593 371,590.5Q387,588 401,598Q415,608 417.5,624Q420,640 410,654Q396,673 378,687Q360,701 339,709Q340,729 355,744.5Q370,760 390,760Q411,760 425.5,745.5Q440,731 440,710Z";
    private const string DownGeometry = "M8.12 9.29 L12 13.17 L15.88 9.29 C16.27 8.9 16.9 8.9 17.29 9.29 C17.68 9.68 17.68 10.31 17.29 10.7 L12.7 15.29 C12.31 15.68 11.68 15.68 11.29 15.29 L6.7 10.7 C6.31 10.31 6.31 9.68 6.7 9.29 C7.09 8.91 7.73 8.9 8.12 9.29 z";
    internal const string RightGeometry = "M9.29 15.88 L13.17 12 L9.29 8.12 C8.9 7.73 8.9 7.1 9.29 6.71 C9.68 6.32 10.31 6.32 10.7 6.71 L15.29 11.3 C15.68 11.69 15.68 12.32 15.29 12.71 L10.7 17.3 C10.31 17.69 9.68 17.69 9.29 17.3 C8.91 16.91 8.9 16.27 9.29 15.88 z";
}
