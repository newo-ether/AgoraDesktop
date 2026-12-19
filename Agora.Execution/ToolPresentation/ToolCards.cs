using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public enum SegmentGroupPosition
{
    Single,
    First,
    Middle,
    Last
}

/// <summary>The same visible detail ordinals back inline cards, sheets and WebUI media URLs.</summary>
public static class ToolCards
{
    private static string Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static long? LongField(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;

    public static bool IsThought(JsonElement item) => Field(item, "type") is "thought" or "thinking" or "reasoning";
    public static bool IsHidden(JsonElement item) =>
        Field(item, "type") == "citation" ||
        (Field(item, "type") == "tool" && Field(item, "toolName") == "google_search");
    public static bool IsVisibleAnswer(JsonElement item) =>
        Field(item, "type") == "answer" && !string.IsNullOrWhiteSpace(Field(item, "content"));
    public static bool IsTool(JsonElement item) => Field(item, "type") is "tool" or "hosted_tool";
    public static bool IsImage(JsonElement item) => IsTool(item) && ToolLabels.Kind(item) == "IMAGE_GENERATE";
    public static bool IsDetail(JsonElement item) => !IsHidden(item) && Field(item, "type") switch
    {
        "thought" or "thinking" or "reasoning" => !string.IsNullOrWhiteSpace(Field(item, "content")),
        "tool" or "hosted_tool" or "transcription" => true,
        _ => false
    };

    private static JsonElement MergeSegments(JsonElement first, JsonElement second, bool isThought)
    {
        var merged = JsonNode.Parse(first.GetRawText()) as JsonObject ?? new JsonObject();
        merged["content"] = Field(first, "content") + Field(second, "content");
        if (isThought)
        {
            long totalDuration = (LongField(first, "durationMs") ?? 0L) + (LongField(second, "durationMs") ?? 0L);
            if (totalDuration > 0L) merged["durationMs"] = totalDuration;
            else merged.Remove("durationMs");

            var sampled = LongField(second, "durationSampledAtElapsedRealtimeMs")
                ?? LongField(first, "durationSampledAtElapsedRealtimeMs");
            if (sampled.HasValue) merged["durationSampledAtElapsedRealtimeMs"] = sampled.Value;
        }
        bool hasFirstDeltas = first.TryGetProperty("streamingTextDeltas", out var firstDeltas) && firstDeltas.ValueKind == JsonValueKind.Array;
        bool hasSecondDeltas = second.TryGetProperty("streamingTextDeltas", out var secondDeltas) && secondDeltas.ValueKind == JsonValueKind.Array;
        if (hasFirstDeltas || hasSecondDeltas)
        {
            var deltas = new JsonArray();
            if (hasFirstDeltas)
                foreach (var entry in firstDeltas.EnumerateArray()) deltas.Add(JsonNode.Parse(entry.GetRawText()));
            if (hasSecondDeltas)
                foreach (var entry in secondDeltas.EnumerateArray()) deltas.Add(JsonNode.Parse(entry.GetRawText()));
            merged["streamingTextDeltas"] = deltas;
        }
        return JsonSerializer.SerializeToElement(merged);
    }

    public static JsonElement[] MergeAdjacentSegments(IEnumerable<JsonElement> segments)
    {
        var merged = new List<JsonElement>();
        foreach (var seg in segments)
        {
            if (seg.ValueKind != JsonValueKind.Object || IsHidden(seg)) continue;
            if (merged.Count > 0)
            {
                var last = merged[^1];
                bool bothAnswers = Field(last, "type") == "answer" && Field(seg, "type") == "answer";
                bool bothThoughts = IsThought(last) && IsThought(seg);
                // Only continuous answer/reasoning text is merged into one flowing block.
                // Transcriptions stay separate so each image keeps a 1:1 block correspondence.
                if (bothAnswers || bothThoughts)
                {
                    merged[^1] = MergeSegments(last, seg, bothThoughts);
                    continue;
                }
            }
            merged.Add(seg);
        }
        // Drop content-less thought segments AFTER merging so blank streamed fragments can
        // concatenate into real content before filtering.
        return merged.Where(seg => !(IsThought(seg) && string.IsNullOrWhiteSpace(Field(seg, "content")))).ToArray();
    }

    public static IEnumerable<JsonElement> Parts(StoredMessage row)
    {
        var body = row.Payload.Element;
        JsonElement[] rawParts = body.TryGetProperty("segments", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object).ToArray() : [];
        var raw = new List<JsonElement>(rawParts.Length + 2);
        if (!rawParts.Any(IsThought) && Field(body, "thoughts") is { Length: > 0 } thoughts)
            raw.Add(JsonSerializer.SerializeToElement(new { type = "thought", content = thoughts }));
        raw.AddRange(rawParts);
        if (!rawParts.Any(IsVisibleAnswer) && Field(body, "text") is { Length: > 0 } answer)
            raw.Add(JsonSerializer.SerializeToElement(new { type = "answer", content = answer }));
        return MergeAdjacentSegments(raw);
    }

    public static int GroupedInfoBlockEndExclusive(IReadOnlyList<JsonElement> segments, int startIndex)
    {
        if (startIndex < 0 || startIndex >= segments.Count) return startIndex;
        int endIndex = startIndex;
        while (endIndex < segments.Count && !IsVisibleAnswer(segments[endIndex]))
        {
            var segment = segments[endIndex];
            endIndex++;
            if (IsImage(segment)) break;
        }
        return endIndex;
    }

    public static SegmentGroupPosition SegmentGroupPositionFor(bool hasPrevious, bool hasNext) =>
        (!hasPrevious, !hasNext) switch
        {
            (true, true) => SegmentGroupPosition.Single,
            (true, false) => SegmentGroupPosition.First,
            (false, false) => SegmentGroupPosition.Middle,
            (false, true) => SegmentGroupPosition.Last
        };

    private static bool HasTimelineInfoNeighbor(IReadOnlyList<JsonElement> segments, int index, int direction)
    {
        if (direction > 0 && IsImage(segments[index])) return false;
        for (int cursor = index + direction; cursor >= 0 && cursor < segments.Count; cursor += direction)
        {
            var candidate = segments[cursor];
            if (IsVisibleAnswer(candidate)) return false;
            if (IsDetail(candidate)) return direction > 0 || !IsImage(candidate);
        }
        return false;
    }

    public static SegmentGroupPosition TimelineSegmentGroupPosition(IReadOnlyList<JsonElement> segments, int index) =>
        index < 0 || index >= segments.Count || !IsDetail(segments[index])
            ? SegmentGroupPosition.Single
            : SegmentGroupPositionFor(
                HasTimelineInfoNeighbor(segments, index, -1),
                HasTimelineInfoNeighbor(segments, index, 1));

    // A compact sheet spans answers until an image call makes the timeline ordered.
    public static JsonElement[] SheetGroup(IReadOnlyList<JsonElement> parts, int start)
    {
        if (!parts.Any(IsImage))
        {
            var compact = new List<JsonElement>();
            foreach (var part in parts)
            {
                if (!IsDetail(part)) continue;
                if (start > 0) { start--; continue; }
                compact.Add(part);
            }
            return compact.ToArray();
        }
        int startIndex = -1;
        for (int i = 0; i < parts.Count; i++)
        {
            if (!IsDetail(parts[i])) continue;
            if (start == 0) { startIndex = i; break; }
            start--;
        }
        if (startIndex < 0) return [];
        int endExclusive = GroupedInfoBlockEndExclusive(parts, startIndex);
        var result = new List<JsonElement>();
        for (int i = startIndex; i < endExclusive; i++)
            if (IsDetail(parts[i])) result.Add(parts[i]);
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

    public static (string Title, long? LiveBase, string Icon, long? LiveSampledAt) Group(StoredMessage row,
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
                custom != ToolStrings.Get(language, "thinking_ellipsis")) return (custom, null, "THINKING", null);
            // The live timer resumes from the snapshot's monotonic anchor, like Compose's
            // CompactSegmentTitleState.liveSampledAtElapsedRealtimeMs.
            return (Duration(duration, true, language), duration, "THINKING",
                LongField(thoughts[^1], "durationSampledAtElapsedRealtimeMs"));
        }
        if (current && row.Status == StoredMessageStatus.Transcribing)
            return (custom.Length > 0 ? custom : ToolStrings.Get(language, "transcription_ellipsis"), null, "IMAGE", null);
        int last = items.Count - 1;
        if (last < 0) return ("", null, icon, null);
        if (current && (row.Status == StoredMessageStatus.ToolCalling ||
            IsTool(items[last]) && ToolLabels.State(items[last]) is "CALLING" or "RUNNING"))
        {
            int focus = last;
            for (int i = last; i >= 0; i--)
                if (Field(items[i], "type") == "transcription") { focus = i; break; }
            return (Title(items[focus], language, items, focus), null, icon, null);
        }
        if (thoughts.Length == 0)
            return (count > 0 ? ToolStrings.Get(language, "called_n_tools", count) : Title(items[last], language, items, last), null, icon, null);
        return (duration > 0 ? Duration(duration, false, language, count)
            : ToolStrings.Get(language, count > 0 ? "thought_for_a_while_called_tools" : "thought_for_a_while", count), null, icon, null);
    }
}
