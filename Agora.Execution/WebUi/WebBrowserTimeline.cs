using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    // Android WebUiMessagePresentation.kt: every block, card and item is the phone's own
    // timelineBlocks/compactSegmentTitleState/segmentDetailTitle output in the phone language.
    private object Item(JsonElement segment, IReadOnlyList<JsonElement> titleSegments, int titleIndex, int detailIndex,
        bool streaming, bool parseInlineDollarMath, string language)
    {
        var tool = ToolCards.IsTool(segment) ? ToolLabels.Resolve(segment) : null;
        string type = MessagePresentation.Type(segment);
        return new
        {
            detailIndex,
            type = tool != null ? "tool" : type == "transcription" ? "transcription" : "thought",
            title = ToolCards.Title(segment, language, titleSegments, titleIndex),
            summary = tool != null ? ToolLabels.Summary(tool, language) : null,
            content = MessagePresentation.Content(segment).ToWebText(parseInlineDollarMath),
            streaming,
            toolState = Text(segment, "toolState"),
            toolDetail = tool != null
                ? ToolDetails.Project(segment, tool, language,
                    path => WebUiService.ValidMediaPath(runtime.Paths.Root, path, out _))
                : (JsonElement?)null
        };
    }

    private object Group(StoredMessage row, bool isStreaming, AssistantContentPresentation presentation, string key,
        JsonElement[] segments, IReadOnlyList<int> detailIndices, bool useLiveStatus, bool isCurrentCard,
        bool autoExpansionActive, bool precededByAnswer, int? imageDetailIndex, bool parseInlineDollarMath, string language)
    {
        var (title, liveBase, icon, _) = ToolCards.Group(row, segments, presentation.GenerationActive, isCurrentCard,
            useLiveStatus, language);
        return new
        {
            key, title, liveBaseMs = liveBase, icon, autoExpansionActive, precededByAnswer, imageDetailIndex,
            items = segments.Select((segment, index) => Item(segment, segments, index,
                index < detailIndices.Count ? detailIndices[index] : index,
                isStreaming && useLiveStatus && index == segments.Length - 1, parseInlineDollarMath, language)).ToArray()
        };
    }

    private object ThinkingCard(StoredMessage row, bool isStreaming, AssistantContentPresentation presentation,
        bool parseInlineDollarMath, string language) =>
        Group(row, isStreaming, presentation, "thinking", presentation.DetailSegments,
            Enumerable.Range(0, presentation.DetailSegments.Length).ToArray(), true, !presentation.HasAnswerContent,
            false, false, null, parseInlineDollarMath, language);

    private List<object> TimelineBlocks(StoredMessage row, bool isStreaming, AssistantContentPresentation presentation,
        IReadOnlyList<CitationRecord> sources, string language)
    {
        var segments = presentation.OrderedSegments;
        bool groupAdjacent = presentation.GroupOrderedInfoBlocks;
        bool parseInlineDollarMath = runtime.ReadAppearanceOptions().ParseInlineDollarMath;
        var blocks = new List<object>();
        int detailIndex = 0, answerOffset = 0, index = 0;
        bool previousVisibleWasAnswer = false;
        int lastVisible = -1;
        for (int cursor = segments.Length - 1; cursor >= 0; cursor--)
            if (ToolCards.IsVisibleAnswer(segments[cursor]) || ToolCards.IsDetail(segments[cursor]))
            {
                lastVisible = cursor;
                break;
            }
        while (index < segments.Length)
        {
            var segment = segments[index];
            string type = MessagePresentation.Type(segment);
            if (type == "answer")
            {
                string content = MessagePresentation.Content(segment);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    blocks.Add(new
                    {
                        type = "answer", index,
                        text = WebCitationText(content,
                            CitationMarkdownProjectionRules.CitationRecordsForAnswerSlice(sources, answerOffset, content),
                            isStreaming, parseInlineDollarMath, language),
                        streaming = isStreaming && index == lastVisible,
                        sourceStart = answerOffset, sourceLength = content.Length
                    });
                    previousVisibleWasAnswer = true;
                }
                answerOffset += content.Length;
                index++;
                continue;
            }
            if (type is not ("thought" or "tool" or "hosted_tool" or "transcription"))
            {
                index++;
                continue;
            }
            if (groupAdjacent)
            {
                var blockSegments = new List<JsonElement>();
                var blockDetailIndices = new List<int>();
                int blockEnd = ToolCards.GroupedInfoBlockEndExclusive(segments, index);
                for (int cursor = index; cursor < blockEnd; cursor++)
                {
                    if (!ToolCards.IsDetail(segments[cursor])) continue;
                    blockSegments.Add(segments[cursor]);
                    blockDetailIndices.Add(detailIndex);
                    detailIndex++;
                }
                var block = blockSegments.ToArray();
                bool imageBoundary = block.Length > 0 && ToolCards.IsImage(block[^1]);
                blocks.Add(new
                {
                    type = "group",
                    group = Group(row, isStreaming, presentation,
                        "group:" + (blockDetailIndices.Count > 0 ? blockDetailIndices[0] : index), block,
                        blockDetailIndices, isStreaming && blockEnd > lastVisible, blockEnd > lastVisible,
                        isStreaming && blockEnd == segments.Length, previousVisibleWasAnswer,
                        imageBoundary && blockDetailIndices.Count > 0 ? blockDetailIndices[^1] : (int?)null,
                        parseInlineDollarMath, language)
                });
                previousVisibleWasAnswer = false;
                index = blockEnd;
                continue;
            }
            blocks.Add(new
            {
                type = "card",
                item = Item(segment, presentation.DetailSegments, detailIndex, detailIndex,
                    isStreaming && index == lastVisible, parseInlineDollarMath, language),
                precededByAnswer = previousVisibleWasAnswer,
                groupPosition = ToolCards.TimelineSegmentGroupPosition(segments, index) switch
                {
                    SegmentGroupPosition.First => "FIRST",
                    SegmentGroupPosition.Middle => "MIDDLE",
                    SegmentGroupPosition.Last => "LAST",
                    _ => "SINGLE"
                }
            });
            detailIndex++;
            previousVisibleWasAnswer = false;
            index++;
        }
        return blocks;
    }
}
