using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    private sealed record TimelineLayout(bool Ordered, bool Sheet, List<object> Blocks, object? ThinkingCard, bool HasDetails);

    private object Detail(JsonElement item, int detailIndex, bool streaming, string language,
        string root, IReadOnlyList<JsonElement> group, int ordinal)
    {
        var tool = ToolCards.IsTool(item) ? ToolLabels.Resolve(item) : null;
        bool transcription = Text(item, "type") == "transcription";
        return new
        {
            detailIndex, type = tool != null ? "tool" : transcription ? "transcription" : "thought",
            title = ToolCards.Title(item, language, group, ordinal),
            summary = tool != null ? ToolLabels.Summary(tool, language) : null,
            content = WebText(Text(item, "content") ?? "", []), streaming, toolState = Text(item, "toolState"),
            toolDetail = tool != null ? ToolDetails.Project(item, tool, language,
                path => WebUiService.ValidMediaPath(root, path, out _)) : (JsonElement?)null
        };
    }

    private TimelineLayout Timeline(StoredMessage row, string raw, AnswerSource[] sources)
    {
        var appearance = runtime.ReadAppearanceOptions();
        bool sheet = appearance.ThinkingDisplay == "bottom_sheet" && appearance.ToolDisplay != "timeline";
        bool grouped = appearance.ToolDisplay != "timeline";
        var language = ToolStrings.Language(Text(runtime.Settings.Read().Element, "appLanguage"));
        var parts = ToolCards.Parts(row).ToList();
        if (!parts.Any(ToolCards.IsDetail)) return new(false, sheet, [], null, false);
        bool ordered = parts.Any(ToolCards.IsImage) || (!sheet && appearance.ToolDisplay != "compact");
        var details = grouped ? [] : parts.Where(ToolCards.IsDetail).ToArray();
        bool live = Live(row);
        var blocks = new List<object>();
        int detailIndex = 0, offset = 0, cursor = 0;
        bool afterAnswer = false;
        int lastVisible = parts.FindLastIndex(s => ToolCards.IsVisibleAnswer(s) || ToolCards.IsDetail(s));

        object Group(List<JsonElement> members, bool current, bool autoActive, bool collapsed)
        {
            int first = detailIndex;
            detailIndex += members.Count;
            bool active = live && current;
            var (title, liveBaseMs, icon, liveSampledAtMs) = ToolCards.Group(row, members, active, language);
            return new
            {
                key = collapsed ? "thinking" : "group:" + first, title, liveBaseMs, liveSampledAtMs,
                icon = active ? "LOADING" : icon,
                autoExpansionActive = live && autoActive && !collapsed, precededByAnswer = afterAnswer,
                imageDetailIndex = ToolCards.IsImage(members[^1]) ? detailIndex - 1 : (int?)null,
                items = members.Select((s, i) => Detail(s, first + i, active && i == members.Count - 1, language, runtime.Paths.Root, members, i)).ToArray()
            };
        }

        if (!ordered) return new(false, sheet, blocks, Group(parts.Where(ToolCards.IsDetail).ToList(), raw.Length == 0, false, true), true);
        while (cursor < parts.Count)
        {
            int index = cursor;
            if (Text(parts[index], "type") == "answer")
            {
                string answer = Text(parts[cursor++], "content") ?? "";
                if (!string.IsNullOrWhiteSpace(answer))
                {
                    blocks.Add(new { type = "answer", index, text = WebText(answer, sources, offset),
                        sourceStart = offset, sourceLength = answer.Length, streaming = live && index == lastVisible });
                    afterAnswer = true;
                }
                offset += answer.Length;
                continue;
            }
            if (!ToolCards.IsDetail(parts[index])) { cursor++; continue; }
            if (grouped)
            {
                int blockEnd = ToolCards.GroupedInfoBlockEndExclusive(parts, index);
                var run = new List<JsonElement>();
                for (int i = index; i < blockEnd; i++)
                    if (ToolCards.IsDetail(parts[i])) run.Add(parts[i]);
                cursor = blockEnd;
                blocks.Add(new { type = "group", group = Group(run, blockEnd > lastVisible, blockEnd == parts.Count, false) });
                afterAnswer = false;
            }
            else
            {
                int ordinal = detailIndex++;
                string groupPosition = ToolCards.TimelineSegmentGroupPosition(parts, index) switch
                {
                    SegmentGroupPosition.First => "FIRST",
                    SegmentGroupPosition.Middle => "MIDDLE",
                    SegmentGroupPosition.Last => "LAST",
                    _ => "SINGLE"
                };
                blocks.Add(new { type = "card", item = Detail(parts[index], ordinal, live && index == lastVisible,
                        language, runtime.Paths.Root, details, ordinal),
                    precededByAnswer = afterAnswer,
                    groupPosition });
                cursor++;
                afterAnswer = false;
            }
        }
        return new(true, sheet, blocks, null, true);
    }
}
