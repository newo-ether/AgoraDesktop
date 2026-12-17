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
        var parts = ToolCards.Parts(row).Where(s => ToolCards.IsDetail(s) ||
            Text(s, "type") == "answer" && !string.IsNullOrWhiteSpace(Text(s, "content"))).ToList();
        if (!parts.Any(ToolCards.IsDetail)) return new(false, sheet, [], null, false);
        bool ordered = parts.Any(ToolCards.IsImage) || (!sheet && appearance.ToolDisplay != "compact");
        var details = grouped ? [] : parts.Where(ToolCards.IsDetail).ToArray();
        bool live = Live(row);
        var blocks = new List<object>();
        int detailIndex = 0, offset = 0, cursor = 0;
        bool afterAnswer = false;

        object Group(List<JsonElement> members, bool current, bool collapsed)
        {
            int first = detailIndex;
            detailIndex += members.Count;
            bool active = live && current;
            var (title, liveBaseMs, icon) = ToolCards.Group(row, members, active, language);
            return new
            {
                key = collapsed ? "thinking" : "group:" + first, title, liveBaseMs, icon = active ? "LOADING" : icon,
                autoExpansionActive = active && !collapsed, precededByAnswer = afterAnswer,
                imageDetailIndex = ToolCards.IsImage(members[^1]) ? detailIndex - 1 : (int?)null,
                items = members.Select((s, i) => Detail(s, first + i, active && i == members.Count - 1, language, runtime.Paths.Root, members, i)).ToArray()
            };
        }

        if (!ordered) return new(false, sheet, blocks, Group(parts.Where(ToolCards.IsDetail).ToList(), raw.Length == 0, true), true);
        while (cursor < parts.Count)
        {
            int index = cursor;
            if (!ToolCards.IsDetail(parts[index]))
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
            while (cursor < parts.Count && ToolCards.IsDetail(parts[cursor]))
            {
                run.Add(parts[cursor++]);
                if (ToolCards.IsImage(run[^1])) break;
            }
            if (grouped)
                blocks.Add(new { type = "group", group = Group(run, cursor == parts.Count, false) });
            else
                for (int i = 0; i < run.Count; i++)
                {
                    int ordinal = detailIndex++;
                    blocks.Add(new { type = "card", item = Detail(run[i], ordinal, live && index + i == parts.Count - 1,
                            language, runtime.Paths.Root, details, ordinal),
                        precededByAnswer = i == 0 && afterAnswer,
                        groupPosition = run.Count == 1 ? "SINGLE" : i == 0 ? "FIRST" : i == run.Count - 1 ? "LAST" : "MIDDLE" });
                }
            afterAnswer = false;
        }
        return new(true, sheet, blocks, null, true);
    }
}
