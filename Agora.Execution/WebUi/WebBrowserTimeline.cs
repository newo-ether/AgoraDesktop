using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private sealed record TimelineLayout(bool Ordered, bool Sheet, List<object> Blocks, object? ThinkingCard, bool HasDetails);

    private object Detail(JsonElement item, int detailIndex, bool streaming)
    {
        bool tool = Text(item, "type") is "tool" or "hosted_tool";
        bool transcription = Text(item, "type") == "transcription";
        var call = Value(item, "toolCall");
        string title = tool ? Text(item, "toolDisplayName") ?? Text(item, "toolName") ?? Text(call, "name") ?? "Tool"
            : transcription ? "Image transcription" : "Thinking";
        string content = Text(item, "toolResult") ?? Text(item, "content") ?? "";
        if (content.Length == 0) content = Text(item, "toolArgs") ?? Text(call, "arguments") ?? "";
        return new
        {
            detailIndex, type = tool ? "tool" : transcription ? "transcription" : "thought", title,
            summary = Text(item, "toolTarget") ?? Text(item, "toolState") ?? title,
            content = WebText(content, []), streaming, toolState = Text(item, "toolState"),
            toolDetail = tool ? ToolDetail(item, content) : null
        };
    }

    private TimelineLayout Timeline(StoredMessage row, string raw, AnswerSource[] sources)
    {
        var appearance = runtime.ReadAppearanceOptions();
        bool sheet = appearance.ThinkingDisplay == "bottom_sheet" && appearance.ToolDisplay != "timeline";
        bool grouped = appearance.ToolDisplay != "timeline";
        var parts = Segments(row).Where(s => IsDetail(s) || Text(s, "type") == "answer").ToList();
        if (!parts.Any(s => Text(s, "type") is "thought" or "thinking" or "reasoning") &&
            Text(row.Payload.Element, "thoughts") is { Length: > 0 } thought)
            parts.Insert(0, JsonSerializer.SerializeToElement(new { type = "thought", content = thought }));
        bool details = parts.Any(IsDetail);
        if (!details) return new(false, sheet, [], null, false);

        bool Image(JsonElement item) => Text(item, "toolName") is "image_generate" or "imageGeneration";
        bool ordered = parts.Any(Image) || (!sheet && appearance.ToolDisplay != "compact");
        bool live = Live(row);
        if (!parts.Any(s => !IsDetail(s)) && raw.Length > 0)
            parts.Add(JsonSerializer.SerializeToElement(new { type = "answer", content = raw }));
        var blocks = new List<object>();
        int detailIndex = 0, offset = 0, cursor = 0;
        bool afterAnswer = false;

        object Group(List<JsonElement> members, bool current, bool collapsed)
        {
            int first = detailIndex;
            detailIndex += members.Count;
            bool thinking = members.Any(s => Text(s, "type") is "thought" or "thinking" or "reasoning");
            bool active = live && current;
            return new
            {
                key = collapsed ? "thinking" : "group:" + first, title = thinking ? "Thinking" : Text(members[^1], "toolDisplayName")
                    ?? Text(members[^1], "toolName") ?? "Image transcription",
                liveBaseMs = active && thinking ? row.Timestamp : (long?)null, icon = thinking ? "THINKING" : "TOOL",
                autoExpansionActive = active && !collapsed, precededByAnswer = afterAnswer,
                imageDetailIndex = Image(members[^1]) ? detailIndex - 1 : (int?)null,
                items = members.Select((s, i) => Detail(s, first + i, active && i == members.Count - 1)).ToArray()
            };
        }

        if (!ordered) return new(false, sheet, blocks, Group(parts.Where(IsDetail).ToList(), raw.Length == 0, true), true);
        while (cursor < parts.Count)
        {
            int index = cursor;
            if (!IsDetail(parts[index]))
            {
                string answer = Text(parts[cursor++], "content") ?? "";
                if (!string.IsNullOrWhiteSpace(answer))
                {
                    blocks.Add(new { type = "answer", index, text = WebText(answer, sources, offset),
                        sourceStart = offset, sourceLength = answer.Length, streaming = live && cursor == parts.Count });
                    afterAnswer = true;
                }
                offset += answer.Length;
                continue;
            }
            var run = new List<JsonElement>();
            while (cursor < parts.Count && IsDetail(parts[cursor]))
            {
                run.Add(parts[cursor++]);
                if (Image(run[^1])) break;
            }
            if (grouped)
                blocks.Add(new { type = "group", group = Group(run, cursor == parts.Count, false) });
            else
                for (int i = 0; i < run.Count; i++)
                    blocks.Add(new { type = "card", item = Detail(run[i], detailIndex++, live && index + i == parts.Count - 1),
                        precededByAnswer = i == 0 && afterAnswer,
                        groupPosition = run.Count == 1 ? "SINGLE" : i == 0 ? "FIRST" : i == run.Count - 1 ? "LAST" : "MIDDLE" });
            afterAnswer = false;
        }
        return new(true, sheet, blocks, null, true);
    }
}
