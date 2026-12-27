using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public enum AssistantInlineActivityMode
{
    None,
    Empty,
    Retry
}

public sealed record AssistantInlineActivityPresentation(AssistantInlineActivityMode Mode, bool RetainLayout);

public sealed record AssistantErrorContent(string? AnswerText, string ErrorText, bool ShowLocalContextHelp);

public sealed record StreamingTailPresentation(bool Visible, bool RetainLayout);

// Android core/presentation AssistantMessagePresentation.kt plus the inline activity and
// streaming tail predicates that sit beside it. The single owner for both native rendering
// and the WebUI projection.
public sealed class AssistantContentPresentation
{
    public required JsonElement[] MergedSegments { get; init; }
    public required string ResolvedText { get; init; }
    public required bool GenerationActive { get; init; }
    public required bool HasAnswerContent { get; init; }
    public required bool IsError { get; init; }
    public required AssistantErrorContent? ErrorContent { get; init; }
    public required JsonElement[] OrderedSegments { get; init; }
    public required JsonElement[] DetailSegments { get; init; }
    public required string NormalizedToolCallDisplayMode { get; init; }
    public required bool UseThinkingSheet { get; init; }
    public required bool GroupAdjacentTimelineTools { get; init; }
    public required bool GroupOrderedInfoBlocks { get; init; }
    public required bool UseTimelineSegments { get; init; }
    public required bool CompactVisible { get; init; }
    public required string? AnswerBodyText { get; init; }

    public bool TerminalImmediatelyFollowsCard(string answerContent)
    {
        if (UseTimelineSegments)
        {
            var last = LastVisibleTerminalPredecessor();
            return last.ValueKind != JsonValueKind.Undefined && MessagePresentation.IsInfoSegment(last);
        }
        return CompactVisible && answerContent.Length == 0;
    }

    public string? InlineTerminalText(StoredMessage row, bool isStreaming, string stoppedText)
    {
        if (HasAnswerContent) return null;
        if (ErrorContent != null) return ErrorContent.ErrorText;
        return !isStreaming && row.Status == StoredMessageStatus.Stopped ? stoppedText : null;
    }

    public bool ShowsErrorBar => HasAnswerContent && ErrorContent != null;

    public bool ShowsStoppedBar(StoredMessage row, bool isStreaming) =>
        HasAnswerContent && !isStreaming && row.Status == StoredMessageStatus.Stopped && ErrorContent == null;

    internal JsonElement LastVisibleTerminalPredecessor()
    {
        for (int index = MergedSegments.Length - 1; index >= 0; index--)
        {
            var segment = MergedSegments[index];
            if (MessagePresentation.IsVisibleAnswerSegment(segment) || MessagePresentation.IsInfoSegment(segment))
                return segment;
        }
        return default;
    }
}

public static class MessagePresentation
{
    private static readonly string[] ImplicitThinkingCloseMarkers =
    [
        "</think>", "</thinking>", "</reasoning>", "</analysis>", "</thought>",
        "<|end|>", "<|channel|>final<|message|>", "<|start|>assistant<|channel|>final<|message|>",
        "<channel|>"
    ];

    private static string Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string? OptionalString(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? LongField(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;

    private static int IntField(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : 0;

    public static string Type(JsonElement segment) => Field(segment, "type");
    public static string Content(JsonElement segment) => Field(segment, "content");

    public static bool IsVisibleAnswerSegment(JsonElement segment) =>
        Type(segment) == "answer" && !string.IsNullOrWhiteSpace(Content(segment));

    public static bool IsToolSegment(JsonElement segment) => Type(segment) is "tool" or "hosted_tool";

    public static bool IsInfoSegment(JsonElement segment) =>
        (Type(segment) == "thought" && !string.IsNullOrWhiteSpace(Content(segment))) ||
        IsToolSegment(segment) || Type(segment) == "transcription";

    public static bool IsImageGenerationSegment(JsonElement segment)
    {
        if (!IsToolSegment(segment)) return false;
        string name = Field(segment, "toolName");
        string? remote = OptionalString(segment, "remoteToolSource");
        return remote switch
        {
            null => BuiltInToolNames.Canonical(name) == "image_generate",
            "filo" => name == "imageGeneration",
            _ => false
        };
    }

    private static bool IsHiddenFromMessagePresentation(JsonElement segment) =>
        Type(segment) == "citation" ||
        (Type(segment) == "tool" && Field(segment, "toolName") == "google_search");

    private static JsonElement Answer(string content) =>
        JsonSerializer.SerializeToElement(new { type = "answer", content });

    private static JsonElement Thought(string content) =>
        JsonSerializer.SerializeToElement(new { type = "thought", content });

    private static JsonElement WithContent(JsonElement segment, string content)
    {
        var obj = JsonNode.Parse(segment.GetRawText()) as JsonObject ?? new JsonObject();
        obj["content"] = content;
        return JsonSerializer.SerializeToElement(obj);
    }

    private static JsonElement MergeSegments(JsonElement first, JsonElement second, string type)
    {
        var merged = JsonNode.Parse(first.GetRawText()) as JsonObject ?? new JsonObject();
        merged["content"] = Content(first) + Content(second);
        long duration = (LongField(first, "durationMs") ?? 0L) + (LongField(second, "durationMs") ?? 0L);
        if (duration > 0) merged["durationMs"] = duration;
        else merged.Remove("durationMs");
        long? sampled = LongField(second, "durationSampledAtElapsedRealtimeMs") ??
            LongField(first, "durationSampledAtElapsedRealtimeMs");
        if (sampled.HasValue) merged["durationSampledAtElapsedRealtimeMs"] = sampled.Value;
        else merged.Remove("durationSampledAtElapsedRealtimeMs");

        bool hasFirst = first.TryGetProperty("streamingTextDeltas", out var firstDeltas) &&
            firstDeltas.ValueKind == JsonValueKind.Array;
        bool hasSecond = second.TryGetProperty("streamingTextDeltas", out var secondDeltas) &&
            secondDeltas.ValueKind == JsonValueKind.Array;
        if (hasFirst || hasSecond)
        {
            var deltas = new JsonArray();
            if (hasFirst) foreach (var entry in firstDeltas.EnumerateArray()) deltas.Add(JsonNode.Parse(entry.GetRawText()));
            if (hasSecond) foreach (var entry in secondDeltas.EnumerateArray()) deltas.Add(JsonNode.Parse(entry.GetRawText()));
            merged["streamingTextDeltas"] = deltas;
        }
        return JsonSerializer.SerializeToElement(merged);
    }

    public static JsonElement[] MergeAdjacentSegments(IEnumerable<JsonElement> segments)
    {
        var merged = new List<JsonElement>();
        foreach (var segment in segments)
        {
            if (segment.ValueKind != JsonValueKind.Object || IsHiddenFromMessagePresentation(segment)) continue;
            if (merged.Count > 0)
            {
                var last = merged[^1];
                string type = Type(segment);
                if (Type(last) == type && type is "answer" or "thought")
                {
                    merged[^1] = MergeSegments(last, segment, type);
                    continue;
                }
            }
            merged.Add(segment);
        }
        return merged.Where(segment => !(Type(segment) == "thought" && string.IsNullOrWhiteSpace(Content(segment)))).ToArray();
    }

    // UiMessageProjection.kt: fallbackSegments.withDurableModelAnswer(participant, durableText)
    // after recoverPersistedThinkingBoundary and mergeAdjacentSegments.
    public static JsonElement[] ProjectedSegments(StoredMessage row, out string resolvedText)
    {
        var payload = row.Payload.Element;
        string text = Field(payload, "text");
        bool hasSegments = payload.TryGetProperty("segments", out var list) && list.ValueKind == JsonValueKind.Array;
        List<JsonElement>? segments = hasSegments
            ? list.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object).ToList()
            : null;

        if (row.Role == StoredMessageRole.Model && string.IsNullOrWhiteSpace(text) && segments != null &&
            !segments.Any(IsVisibleAnswerSegment))
        {
            bool recovered = false;
            var normalized = new List<JsonElement>();
            foreach (var segment in segments)
            {
                if (recovered || Type(segment) != "thought")
                {
                    normalized.Add(segment);
                    continue;
                }
                string content = Content(segment);
                var boundary = FindImplicitThinkingClose(content);
                if (boundary is not { } close)
                {
                    normalized.Add(segment);
                    continue;
                }
                string answer = content[close.End..];
                if (string.IsNullOrWhiteSpace(answer))
                {
                    normalized.Add(segment);
                    continue;
                }
                recovered = true;
                normalized.Add(WithContent(segment, content[..close.Start]));
                normalized.Add(Answer(answer));
            }
            if (recovered)
            {
                segments = normalized;
                text = string.Concat(normalized.Where(segment => Type(segment) == "answer").Select(Content));
            }
        }

        if (segments == null)
        {
            string thoughts = Field(payload, "thoughts");
            if (!string.IsNullOrWhiteSpace(thoughts)) segments = [Thought(thoughts)];
        }

        if (row.Role == StoredMessageRole.Model && !string.IsNullOrWhiteSpace(text) && segments != null &&
            !segments.Any(IsVisibleAnswerSegment))
        {
            int insert = segments.FindIndex(segment => Type(segment) is "citation" or "error");
            if (insert < 0) insert = segments.Count;
            segments.Insert(insert, Answer(text));
        }

        resolvedText = text;
        return MergeAdjacentSegments(segments ?? []);
    }

    private static (int Start, int End)? FindImplicitThinkingClose(string content)
    {
        int inlineTicks = 0;
        char? fenceCharacter = null;
        int fenceLength = 0;
        bool linePrefix = true;
        int lineIndent = 0;
        bool indentedCodeLine = false;
        int index = 0;

        int CountRun(char character)
        {
            int end = index;
            while (end < content.Length && content[end] == character) end++;
            return end - index;
        }
        void UpdateLineState(char character)
        {
            if (character == '\n')
            {
                linePrefix = true;
                lineIndent = 0;
                indentedCodeLine = false;
            }
            else if (linePrefix && character == ' ' && lineIndent < 4)
            {
                lineIndent++;
                if (lineIndent == 4) indentedCodeLine = true;
            }
            else if (linePrefix && character == '\t')
            {
                indentedCodeLine = true;
                linePrefix = false;
            }
            else linePrefix = false;
        }
        void Consume(int length)
        {
            for (int offset = 0; offset < length; offset++) UpdateLineState(content[index + offset]);
            index += length;
        }

        while (index < content.Length)
        {
            if (inlineTicks == 0 && fenceCharacter == null && !indentedCodeLine)
            {
                foreach (string marker in ImplicitThinkingCloseMarkers)
                    if (index + marker.Length <= content.Length &&
                        string.Compare(content, index, marker, 0, marker.Length, StringComparison.OrdinalIgnoreCase) == 0)
                        return (index, index + marker.Length);
            }
            char character = content[index];
            if (fenceCharacter is { } activeFence)
            {
                if (linePrefix && lineIndent <= 3 && character == activeFence)
                {
                    int run = CountRun(character);
                    if (run >= fenceLength)
                    {
                        fenceCharacter = null;
                        fenceLength = 0;
                    }
                    Consume(run);
                }
                else Consume(1);
            }
            else if (inlineTicks > 0)
            {
                if (character == '`')
                {
                    int run = CountRun(character);
                    if (run == inlineTicks) inlineTicks = 0;
                    Consume(run);
                }
                else Consume(1);
            }
            else if (!indentedCodeLine && character is '`' or '~')
            {
                int run = CountRun(character);
                if (linePrefix && lineIndent <= 3 && run >= 3)
                {
                    fenceCharacter = character;
                    fenceLength = run;
                }
                else if (character == '`') inlineTicks = run;
                Consume(run);
            }
            else Consume(1);
        }
        return null;
    }

    public static string NormalizeToolCallDisplayMode(string? mode) => mode switch
    {
        "timeline" => "timeline",
        _ => "grouped_timeline"
    };

    public static string EffectiveThinkingMode(string? thinking, string normalizedToolMode) =>
        normalizedToolMode != "timeline" && thinking == "bottom_sheet" ? "bottom_sheet" : "card";

    public static AssistantErrorContent? ErrorContent(StoredMessage row, JsonElement[] merged, string text,
        string fallbackErrorText)
    {
        JsonElement persisted = default;
        bool hasPersistedError = false;
        for (int index = merged.Length - 1; index >= 0; index--)
        {
            if (Type(merged[index]) == "error" && !string.IsNullOrWhiteSpace(Content(merged[index])))
            {
                persisted = merged[index];
                hasPersistedError = true;
                break;
            }
        }
        bool stoppedWithRetryError = row.Status == StoredMessageStatus.Stopped && hasPersistedError;
        bool isError = row.Status == StoredMessageStatus.Error || row.Role == StoredMessageRole.Error;
        if (!isError && !stoppedWithRetryError) return null;
        string? persistedError = hasPersistedError ? Content(persisted) : null;
        bool hasPersistedAnswer = merged.Any(IsVisibleAnswerSegment);
        string? answerText = !string.IsNullOrWhiteSpace(text) && (persistedError != null || hasPersistedAnswer)
            ? text : null;
        string errorText = persistedError
            ?? (!string.IsNullOrWhiteSpace(text) && !hasPersistedAnswer ? text : null)
            ?? fallbackErrorText;
        string? errorCode = hasPersistedError ? OptionalString(persisted, "errorCode") : null;
        bool showHelp = errorCode == GenerationErrorText.LocalContextCapacityErrorCode &&
            (row.ModelName?.StartsWith("Local:", StringComparison.Ordinal) ?? false);
        return new AssistantErrorContent(answerText, errorText, showHelp);
    }

    public static AssistantContentPresentation Content(StoredMessage row, bool isStreaming,
        string toolCallDisplayMode, string thinkingSegmentDisplayMode, string failedToGenerateText)
    {
        var merged = ProjectedSegments(row, out string text);
        bool isModel = row.Role == StoredMessageRole.Model;
        bool activeStatus = row.Status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or
            StoredMessageStatus.ToolCalling or StoredMessageStatus.Transcribing;
        bool generationActive = isModel && (isStreaming || activeStatus);
        bool hasAnswerContent = !string.IsNullOrWhiteSpace(text) || merged.Any(IsVisibleAnswerSegment);
        bool isError = row.Status == StoredMessageStatus.Error || row.Role == StoredMessageRole.Error;
        var errorContent = ErrorContent(row, merged, text, failedToGenerateText);
        bool hasImageGenerationBoundary = merged.Any(IsImageGenerationSegment);
        string? orderedFallback = null;
        if (hasImageGenerationBoundary && !merged.Any(IsVisibleAnswerSegment))
            orderedFallback = errorContent?.AnswerText ?? (isError ? null : text);
        var ordered = orderedFallback is { } fallback && !string.IsNullOrWhiteSpace(fallback)
            ? merged.Append(Answer(fallback)).ToArray()
            : merged;
        string normalizedTool = NormalizeToolCallDisplayMode(toolCallDisplayMode);
        bool useThinkingSheet = EffectiveThinkingMode(thinkingSegmentDisplayMode, normalizedTool) == "bottom_sheet";
        bool groupAdjacent = normalizedTool == "grouped_timeline";
        bool useTimeline = hasImageGenerationBoundary ||
            (!useThinkingSheet && (merged.Any(segment => Type(segment) == "answer") ||
                (groupAdjacent && merged.Any(IsInfoSegment))));
        var detailSegments = merged.Where(segment => Type(segment) is not ("answer" or "error")).ToArray();
        return new AssistantContentPresentation
        {
            MergedSegments = merged,
            ResolvedText = text,
            GenerationActive = generationActive,
            HasAnswerContent = hasAnswerContent,
            IsError = isError,
            ErrorContent = errorContent,
            OrderedSegments = ordered,
            DetailSegments = detailSegments,
            NormalizedToolCallDisplayMode = normalizedTool,
            UseThinkingSheet = useThinkingSheet,
            GroupAdjacentTimelineTools = groupAdjacent,
            GroupOrderedInfoBlocks = groupAdjacent,
            UseTimelineSegments = useTimeline,
            CompactVisible = !useTimeline && detailSegments.Length > 0,
            AnswerBodyText = errorContent?.AnswerText ?? (isError ? null : text)
        };
    }

    internal sealed record RetryProgress(int Attempt, int Maximum);

    internal static RetryProgress? Retry(JsonElement payload)
    {
        int attempt = IntField(payload, "retryAttempt");
        if (attempt <= 0) return null;
        int maximum = IntField(payload, "retryMaximum");
        return new(attempt, maximum > 0 ? maximum : ProviderRetryPolicy.MaximumRetries);
    }

    public static string? RetryText(StoredMessage row, string language) =>
        Retry(row.Payload.Element) is { } retry
            ? ToolStrings.Get(language, "generation_retry_attempt", retry.Attempt, retry.Maximum) : null;

    public static AssistantInlineActivityMode InlineActivityMode(bool generationActive, bool hasAnswer,
        bool hasVisibleInfoSegment, string? retryText)
    {
        if (!generationActive) return AssistantInlineActivityMode.None;
        if (!string.IsNullOrWhiteSpace(retryText)) return AssistantInlineActivityMode.Retry;
        if (!hasAnswer && !hasVisibleInfoSegment) return AssistantInlineActivityMode.Empty;
        return AssistantInlineActivityMode.None;
    }

    public static AssistantInlineActivityPresentation InlineActivityPresentation(AssistantContentPresentation content,
        bool isStopping, string? retryText)
    {
        var owned = InlineActivityMode(content.GenerationActive, content.HasAnswerContent,
            content.MergedSegments.Any(IsInfoSegment), retryText);
        return new AssistantInlineActivityPresentation(isStopping ? AssistantInlineActivityMode.None : owned,
            isStopping && owned != AssistantInlineActivityMode.None);
    }

    public static bool IsOrdinaryAssistant(StoredMessage row) =>
        row.Role == StoredMessageRole.Model &&
        !row.Id.StartsWith("tool_", StringComparison.Ordinal) &&
        !row.Id.StartsWith("result_", StringComparison.Ordinal) &&
        !row.Id.StartsWith("compact_", StringComparison.Ordinal);

    public static StreamingTailPresentation StreamingTail(StoredMessage? row, bool isLoading, bool isStopping,
        string language)
    {
        bool ownsTail = false;
        if (row != null)
        {
            bool generationActive = row.Status is StoredMessageStatus.Sending or StoredMessageStatus.Thinking or
                StoredMessageStatus.ToolCalling or StoredMessageStatus.Transcribing;
            if ((isLoading || isStopping) && generationActive && IsOrdinaryAssistant(row))
            {
                var merged = ProjectedSegments(row, out string text);
                JsonElement last = default;
                for (int index = merged.Length - 1; index >= 0; index--)
                {
                    var segment = merged[index];
                    if (IsVisibleAnswerSegment(segment) || IsInfoSegment(segment))
                    {
                        last = segment;
                        break;
                    }
                }
                bool tailOwned = last.ValueKind != JsonValueKind.Undefined
                    ? IsVisibleAnswerSegment(last)
                    : !string.IsNullOrWhiteSpace(text);
                if (tailOwned)
                {
                    var content = Content(row, isLoading, "grouped_timeline", "card",
                        ToolStrings.Get(language, "failed_to_generate"));
                    ownsTail = InlineActivityMode(content.GenerationActive, content.HasAnswerContent,
                        content.MergedSegments.Any(IsInfoSegment), RetryText(row, language)) ==
                        AssistantInlineActivityMode.None;
                }
            }
        }
        return new StreamingTailPresentation(ownsTail && !isStopping, ownsTail && isStopping);
    }

    public static bool ShouldShowStreamingTailIndicator(StoredMessage? row, bool isLoading, bool isStopping,
        string language) => StreamingTail(row, isLoading, isStopping, language).Visible;

    // Compose's showActions tail dot: the loading flags cover the active row, so the tool
    // display mode does not matter for the inline activity gate.
}
