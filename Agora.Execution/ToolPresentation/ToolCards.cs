using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public enum SegmentGroupPosition
{
    Single,
    First,
    Middle,
    Last
}

public sealed record CompactSegmentTitleState(string Title, long? LiveBase, long? LiveSampledAt);

/// <summary>The same visible detail ordinals back inline cards, sheets and WebUI media URLs.</summary>
public static class ToolCards
{
    private static string Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string? OptionalField(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? LongField(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;

    private static string Type(JsonElement item) => Field(item, "type");

    public static bool IsThought(JsonElement item) => Type(item) == "thought";
    public static bool IsHidden(JsonElement item) =>
        Type(item) == "citation" ||
        (Type(item) == "tool" && Field(item, "toolName") == "google_search");
    public static bool IsVisibleAnswer(JsonElement item) => MessagePresentation.IsVisibleAnswerSegment(item);
    public static bool IsTool(JsonElement item) => MessagePresentation.IsToolSegment(item);
    public static bool IsImage(JsonElement item) => MessagePresentation.IsImageGenerationSegment(item);
    public static bool IsDetail(JsonElement item) => !IsHidden(item) && MessagePresentation.IsInfoSegment(item);

    public static JsonElement[] MergeAdjacentSegments(IEnumerable<JsonElement> segments) =>
        MessagePresentation.MergeAdjacentSegments(segments);

    public static IEnumerable<JsonElement> Parts(StoredMessage row)
    {
        var projected = MessagePresentation.ProjectedSegments(row, out _);
        return projected.Where(segment => !IsHidden(segment));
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
        if (Type(item) != "transcription") return ToolStrings.Get(language, "tool_thinking");
        return TranscriptionLabel(items ?? [item], index, language);
    }

    private static string TranscriptionLabel(IReadOnlyList<JsonElement> segments, int index, string language)
    {
        int total = segments.Count(segment => Type(segment) == "transcription");
        if (total <= 1) return ToolStrings.Get(language, "transcription_label");
        int ordinal = 0;
        for (int i = 0; i <= index && i < segments.Count; i++)
            if (Type(segments[i]) == "transcription") ordinal++;
        return ToolStrings.Get(language, "transcription_label_numbered", ordinal);
    }

    /// <summary>Compose thinkingDurationBreakdownTitle: live or finished duration title.</summary>
    public static string Duration(long ms, bool live, string language, int tools = 0)
    {
        long seconds = ms / 1000;
        string unit = seconds >= 3600 ? "hours" : seconds >= 60 ? "minutes" : "seconds";
        string id = live ? $"thinking_for_{unit}_ellipsis" : $"thought_for_{unit}" + (tools > 0 ? "_called_tools" : "");
        return seconds >= 3600 ? ToolStrings.Get(language, id, seconds / 3600, seconds / 60 % 60, seconds % 60, tools)
            : seconds >= 60 ? ToolStrings.Get(language, id, seconds / 60, seconds % 60, tools)
            : ToolStrings.Get(language, id, seconds, tools);
    }

    private static long? ThoughtDurationMs(IReadOnlyList<JsonElement> segments, long? fallbackMs)
    {
        var thoughts = segments.Where(IsThought).ToArray();
        if (thoughts.Length == 0) return null;
        long total = thoughts.Sum(segment => LongField(segment, "durationMs") ?? 0L);
        return total > 0L ? total : fallbackMs is > 0L ? fallbackMs : null;
    }

    private static bool UsesDefaultThinkingTitle(StoredMessage row, string language)
    {
        string? title = OptionalField(row.Payload.Element, "thoughtTitle");
        return string.IsNullOrWhiteSpace(title) ||
            title == ToolStrings.Get(language, "thinking_ellipsis");
    }

    private static string ThoughtDurationTitle(long? thoughtMs, int toolCount, string language)
    {
        if (thoughtMs == null)
            return toolCount > 0
                ? ToolStrings.Get(language, "thought_for_a_while_called_tools", toolCount)
                : ToolStrings.Get(language, "thought_for_a_while");
        return Duration(thoughtMs.Value, false, language, toolCount > 0 ? toolCount : 0);
    }

    private static string CompactSegmentTitle(StoredMessage row, IReadOnlyList<JsonElement> segments,
        bool useLiveStatus, string language)
    {
        if (segments.Count == 0) return "";
        var last = segments[^1];
        bool isLastTool = IsTool(last);
        bool isToolInProgress = useLiveStatus && isLastTool &&
            ToolLabels.State(last) is "CALLING" or "RUNNING";
        bool isThinking = useLiveStatus && row.Status == StoredMessageStatus.Thinking;
        bool isToolCalling = useLiveStatus && row.Status == StoredMessageStatus.ToolCalling;
        bool isTranscribing = useLiveStatus && row.Status == StoredMessageStatus.Transcribing;
        int toolCount = segments.Count(IsTool);
        long? thoughtMs = ThoughtDurationMs(segments, LongField(row.Payload.Element, "thoughtTimeMs"));
        bool hasThought = segments.Any(IsThought);
        string? thoughtTitle = OptionalField(row.Payload.Element, "thoughtTitle");
        if (isThinking) return thoughtTitle ?? ToolStrings.Get(language, "thinking_ellipsis");
        if (isTranscribing) return thoughtTitle ?? ToolStrings.Get(language, "transcription_ellipsis");
        if (isToolCalling || isToolInProgress)
        {
            int lastTranscription = -1;
            for (int i = 0; i < segments.Count; i++)
                if (Type(segments[i]) == "transcription") lastTranscription = i;
            return lastTranscription >= 0
                ? TranscriptionLabel(segments, lastTranscription, language)
                : ToolLabels.Title(last, language);
        }
        if (hasThought) return ThoughtDurationTitle(thoughtMs, toolCount, language);
        if (toolCount > 0) return ToolStrings.Get(language, "called_n_tools", toolCount);
        for (int i = segments.Count - 1; i >= 0; i--)
            if (Type(segments[i]) == "transcription")
                return TranscriptionLabel(segments, i, language);
        return "";
    }

    /// <summary>Compose compactSegmentTitleState: collapsed header title and live timer anchor.</summary>
    public static CompactSegmentTitleState TitleState(StoredMessage row, IReadOnlyList<JsonElement> segments,
        bool useLiveStatus, string language)
    {
        long? thoughtMs = ThoughtDurationMs(segments, LongField(row.Payload.Element, "thoughtTimeMs"));
        bool liveGroup = useLiveStatus && row.Status == StoredMessageStatus.Thinking &&
            segments.Any(IsThought) && UsesDefaultThinkingTitle(row, language);
        if (liveGroup)
        {
            long liveBase = thoughtMs ?? 0L;
            var lastThought = segments.LastOrDefault(IsThought);
            long? sampled = lastThought.ValueKind == JsonValueKind.Object
                ? LongField(lastThought, "durationSampledAtElapsedRealtimeMs") : null;
            return new CompactSegmentTitleState(Duration(liveBase, true, language), liveBase, sampled);
        }
        return new CompactSegmentTitleState(CompactSegmentTitle(row, segments, useLiveStatus, language), null, null);
    }

    /// <summary>Compose compactSegmentUsesLiveStatus: only the current card of an active generation is live.</summary>
    public static bool UsesLiveStatus(bool generationActive, bool isCurrentCard, bool useLiveStatus) =>
        generationActive && isCurrentCard && useLiveStatus;

    /// <summary>Compose compactSegmentIcon: LOADING, TOOL, IMAGE or THINKING.</summary>
    public static string Icon(StoredMessage row, IReadOnlyList<JsonElement> segments, bool generationActive,
        bool isCurrentCard, bool cardUsesLiveStatus, string collapsedTitle)
    {
        bool isThinking = cardUsesLiveStatus && row.Status == StoredMessageStatus.Thinking &&
            segments.Any(IsThought);
        bool isTranscribing = cardUsesLiveStatus && row.Status == StoredMessageStatus.Transcribing;
        int toolCount = segments.Count(IsTool);
        long? thoughtMs = ThoughtDurationMs(segments, LongField(row.Payload.Element, "thoughtTimeMs"));
        bool hasThought = thoughtMs != null && thoughtMs > 0L;
        if (generationActive && isCurrentCard) return "LOADING";
        if (!isThinking && !hasThought && toolCount > 0) return "TOOL";
        if (isTranscribing || collapsedTitle == "Image Transcription") return "IMAGE";
        return "THINKING";
    }

    public static (string Title, long? LiveBase, string Icon, long? LiveSampledAt) Group(StoredMessage row,
        IReadOnlyList<JsonElement> segments, bool generationActive, bool isCurrentCard, bool useLiveStatus,
        string language)
    {
        bool cardUsesLiveStatus = UsesLiveStatus(generationActive, isCurrentCard, useLiveStatus);
        var state = TitleState(row, segments, cardUsesLiveStatus, language);
        string icon = Icon(row, segments, generationActive, isCurrentCard, cardUsesLiveStatus, state.Title);
        return (state.Title, state.LiveBase, icon, state.LiveSampledAt);
    }
}
