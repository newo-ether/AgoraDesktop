using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

/// <summary>The same visible detail ordinals back inline cards, sheets and WebUI media URLs.</summary>
public static class ToolCards
{
    private static string Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    public static bool IsTool(JsonElement item) => Field(item, "type") is "tool" or "hosted_tool";
    public static bool IsImage(JsonElement item) => IsTool(item) && ToolLabels.Kind(item) == "IMAGE_GENERATE";
    public static bool IsDetail(JsonElement item) => Field(item, "type") switch
    {
        "thought" or "thinking" or "reasoning" => !string.IsNullOrWhiteSpace(Field(item, "content")),
        "tool" or "hosted_tool" or "transcription" => true,
        _ => false
    };

    public static IEnumerable<JsonElement> Parts(StoredMessage row)
    {
        var body = row.Payload.Element;
        JsonElement[] parts = body.TryGetProperty("segments", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object).ToArray() : [];
        if (!parts.Any(p => Field(p, "type") is "thought" or "thinking" or "reasoning") &&
            Field(body, "thoughts") is { Length: > 0 } thoughts)
            yield return JsonSerializer.SerializeToElement(new { type = "thought", content = thoughts });
        foreach (var part in parts) yield return part;
        if (!parts.Any(p => Field(p, "type") == "answer" && !string.IsNullOrWhiteSpace(Field(p, "content"))) &&
            Field(body, "text") is { Length: > 0 } answer)
            yield return JsonSerializer.SerializeToElement(new { type = "answer", content = answer });
    }

    // A compact sheet spans answers until an image call makes the timeline ordered.
    public static JsonElement[] SheetGroup(IReadOnlyList<JsonElement> parts, int start)
    {
        bool ordered = parts.Any(IsImage);
        var result = new List<JsonElement>();
        foreach (var part in parts)
        {
            if (IsDetail(part))
            {
                if (start > 0) { start--; continue; }
                result.Add(part);
                if (IsImage(part)) break;
            }
            else if (ordered && result.Count != 0 && Field(part, "type") == "answer" &&
                     !string.IsNullOrWhiteSpace(Field(part, "content"))) break;
        }
        return result.ToArray();
    }

    public static string Title(JsonElement item, string language, IReadOnlyList<JsonElement>? items = null, int index = 0)
    {
        if (IsTool(item)) return ToolLabels.Title(item, language);
        if (Field(item, "type") != "transcription") return ToolStrings.Get(language, "tool_thinking");
        bool Image(JsonElement s) => Field(s, "type") == "transcription";
        return items != null && items.Count(Image) > 1
            ? ToolStrings.Get(language, "transcription_label_numbered", items.Take(index + 1).Count(Image))
            : ToolStrings.Get(language, "transcription_label");
    }

    public static string Duration(long ms, bool live, string language, int tools = 0)
    {
        long seconds = ms / 1000;
        string unit = seconds >= 3600 ? "hours" : seconds >= 60 ? "minutes" : "seconds";
        string id = live ? $"thinking_for_{unit}_ellipsis" : $"thought_for_{unit}" + (tools > 0 ? "_called_tools" : "");
        return seconds >= 3600 ? ToolStrings.Get(language, id, seconds / 3600, seconds / 60 % 60, seconds % 60, tools)
            : seconds >= 60 ? ToolStrings.Get(language, id, seconds / 60, seconds % 60, tools)
            : ToolStrings.Get(language, id, seconds, tools);
    }

    public static (string Title, long? LiveBase, string Icon) Group(StoredMessage row,
        IReadOnlyList<JsonElement> items, bool current, string language)
    {
        static long Time(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out long ms) && ms is > 0 and <= 315537897599999 ? ms : 0;
        var payload = row.Payload.Element;
        var thoughts = items.Where(s => Field(s, "type") is "thought" or "thinking" or "reasoning").ToArray();
        long duration = thoughts.Sum(s => Time(s, "durationMs"));
        if (duration == 0 && thoughts.Length > 0) duration = Time(payload, "thoughtTimeMs");
        int count = items.Count(IsTool);
        string icon = count > 0 && duration == 0 ? "TOOL" : thoughts.Length == 0 ? "IMAGE" : "THINKING";
        string custom = Field(payload, "thoughtTitle");
        if (current && row.Status == StoredMessageStatus.Thinking && thoughts.Length > 0)
        {
            if (!string.IsNullOrWhiteSpace(custom) && custom != "Thinking..." &&
                custom != ToolStrings.Get(language, "thinking_ellipsis")) return (custom, null, "THINKING");
            return (Duration(duration, true, language), duration, "THINKING");
        }
        if (current && row.Status == StoredMessageStatus.Transcribing)
            return (custom.Length > 0 ? custom : ToolStrings.Get(language, "transcription_ellipsis"), null, "IMAGE");
        int last = items.Count - 1;
        if (last < 0) return ("", null, icon);
        if (current && (row.Status == StoredMessageStatus.ToolCalling ||
            IsTool(items[last]) && ToolLabels.State(items[last]) is "CALLING" or "RUNNING"))
        {
            int focus = last;
            for (int i = last; i >= 0; i--)
                if (Field(items[i], "type") == "transcription") { focus = i; break; }
            return (Title(items[focus], language, items, focus), null, icon);
        }
        if (thoughts.Length == 0)
            return (count > 0 ? ToolStrings.Get(language, "called_n_tools", count) : Title(items[last], language, items, last), null, icon);
        return (duration > 0 ? Duration(duration, false, language, count)
            : ToolStrings.Get(language, count > 0 ? "thought_for_a_while_called_tools" : "thought_for_a_while", count), null, icon);
    }
}
