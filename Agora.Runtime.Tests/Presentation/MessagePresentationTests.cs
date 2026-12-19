using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

// Mirrors Android core/presentation AssistantMessagePresentationTest and the pure
// predicates of app MessageListStreamingTailTest.
public sealed class MessagePresentationTests
{
    private static StoredMessage Message(string segments, string text = "",
        StoredMessageStatus status = StoredMessageStatus.Success, int retryAttempt = 0, int retryMaximum = 0)
    {
        var payload = new JsonObject { ["text"] = text, ["segments"] = JsonNode.Parse(segments) };
        if (retryAttempt > 0) payload["retryAttempt"] = retryAttempt;
        if (retryMaximum > 0) payload["retryMaximum"] = retryMaximum;
        return new StoredMessage("m", "chat", null, "run", 0, StoredMessageRole.Model, status, 1,
            payload: new JsonObjectPayload(payload.ToJsonString()));
    }

    private static AssistantContentPresentation Present(StoredMessage row, string toolMode = "grouped_timeline",
        string thinkingMode = "card", bool isStreaming = false) =>
        MessagePresentation.Content(row, isStreaming, toolMode, thinkingMode, "Failed");

    private const string ThoughtToolAnswer = """
        [{"type":"thought","content":"plan"},{"type":"tool","toolName":"file_read"},
         {"type":"answer","content":"Done."}]
        """;

    [Fact]
    public void GroupedTimelineGroupsAdjacentInfoSegmentsBeforeTheAnswer()
    {
        var presentation = Present(Message(ThoughtToolAnswer, text: "Done."));
        Assert.True(presentation.UseTimelineSegments);
        Assert.False(presentation.CompactVisible);
        Assert.True(presentation.GroupOrderedInfoBlocks);
        Assert.Equal(["thought", "tool", "answer"],
            presentation.OrderedSegments.Select(MessagePresentation.Type));
        Assert.False(presentation.TerminalImmediatelyFollowsCard("Done."));
    }

    [Fact]
    public void StreamingGroupAtTheEndIsLiveAndAutoExpands()
    {
        var row = Message("""[{"type":"answer","content":"Done."},{"type":"thought","content":"plan"}]""",
            text: "Done.", status: StoredMessageStatus.Thinking);
        var presentation = Present(row, isStreaming: true);
        Assert.True(presentation.UseTimelineSegments);
        Assert.True(presentation.GenerationActive);
        Assert.Equal(["answer", "thought"], presentation.OrderedSegments.Select(MessagePresentation.Type));
    }

    [Fact]
    public void UngroupedTimelineGivesOneCardPerInfoSegmentWithGroupPositions()
    {
        var presentation = Present(Message(ThoughtToolAnswer, text: "Done."), toolMode: "timeline");
        Assert.True(presentation.UseTimelineSegments);
        Assert.False(presentation.GroupOrderedInfoBlocks);
        Assert.Equal(["thought", "tool", "answer"],
            presentation.OrderedSegments.Select(MessagePresentation.Type));
    }

    [Fact]
    public void LegacyCompactUsesGroupedTimelineAndSheetKeepsTheSharedThinkingCard()
    {
        var grouped = Present(Message(ThoughtToolAnswer, text: "Done."));
        var legacy = Present(Message(ThoughtToolAnswer, text: "Done."), toolMode: "compact");
        Assert.Equal("grouped_timeline", legacy.NormalizedToolCallDisplayMode);
        Assert.Equal(grouped.NormalizedToolCallDisplayMode, legacy.NormalizedToolCallDisplayMode);
        Assert.Equal(grouped.UseTimelineSegments, legacy.UseTimelineSegments);
        Assert.Equal(grouped.CompactVisible, legacy.CompactVisible);
        Assert.Equal(grouped.UseThinkingSheet, legacy.UseThinkingSheet);
        Assert.Equal(grouped.OrderedSegments.Select(MessagePresentation.Type),
            legacy.OrderedSegments.Select(MessagePresentation.Type));
        Assert.True(legacy.UseTimelineSegments);
        Assert.False(legacy.CompactVisible);
        var sheet = Present(Message("""[{"type":"thought","content":"plan"},{"type":"answer","content":"Done."}]""",
            text: "Done."), thinkingMode: "bottom_sheet");
        Assert.True(sheet.UseThinkingSheet);
        Assert.True(sheet.CompactVisible);
        Assert.False(sheet.UseTimelineSegments);
    }

    [Fact]
    public void ErrorAfterAnAnswerIsABarAndWithoutOneIsInline()
    {
        var withAnswer = Present(Message(
            """[{"type":"answer","content":"Done."},{"type":"error","content":"Rate limited"}]""",
            text: "Done.", status: StoredMessageStatus.Error));
        Assert.True(withAnswer.ShowsErrorBar);
        Assert.Equal("Done.", withAnswer.AnswerBodyText);
        var row = Message("""[{"type":"error","content":"Rate limited"}]""", status: StoredMessageStatus.Error);
        var alone = Present(row);
        Assert.False(alone.ShowsErrorBar);
        Assert.Equal("Rate limited", alone.InlineTerminalText(row, isStreaming: false, stoppedText: "Stopped"));
    }

    [Fact]
    public void StoppedWithoutAnAnswerShowsInlineTextNotABar()
    {
        var row = Message("""[{"type":"thought","content":"plan"}]""", status: StoredMessageStatus.Stopped);
        var presentation = Present(row);
        Assert.Equal("Stopped", presentation.InlineTerminalText(row, isStreaming: false, stoppedText: "Stopped"));
        Assert.False(presentation.ShowsStoppedBar(row, isStreaming: false));
        Assert.Null(presentation.InlineTerminalText(row, isStreaming: true, stoppedText: "Stopped"));
        Assert.True(presentation.TerminalImmediatelyFollowsCard(""));
    }

    [Fact]
    public void RetryStopShowsTheLastPersistedErrorWithoutASecondStoppedLabel()
    {
        for (int index = 0; index < 2; index++)
        {
            bool hasAnswer = index == 1;
            string segments = hasAnswer
                ? """
                  [{"type":"answer","content":"Done."},{"type":"error","content":"First failure"},
                   {"type":"error","content":"Service unavailable"}]
                  """
                : """
                  [{"type":"thought","content":"plan"},{"type":"error","content":"First failure"},
                   {"type":"error","content":"Service unavailable"}]
                  """;
            var row = Message(segments, text: hasAnswer ? "Done." : "", status: StoredMessageStatus.Stopped);
            var presentation = Present(row);
            Assert.Equal("Service unavailable", presentation.ErrorContent?.ErrorText);
            Assert.Equal(hasAnswer, presentation.ShowsErrorBar);
            Assert.False(presentation.ShowsStoppedBar(row, isStreaming: false));
            Assert.Equal(hasAnswer ? null : "Service unavailable",
                presentation.InlineTerminalText(row, isStreaming: false, stoppedText: "Stopped"));
            Assert.Equal(StoredMessageStatus.Stopped, row.Status);
        }
    }

    [Fact]
    public void OrdinaryStopDoesNotPromoteAnswerOrBlankErrorIntoFailure()
    {
        var row = Message("""[{"type":"answer","content":"Done."},{"type":"error","content":" "}]""",
            text: "Done.", status: StoredMessageStatus.Stopped);
        var presentation = Present(row);
        Assert.Null(presentation.ErrorContent);
        Assert.False(presentation.ShowsErrorBar);
        Assert.True(presentation.ShowsStoppedBar(row, isStreaming: false));
        Assert.Equal("Done.", presentation.AnswerBodyText);
    }

    [Fact]
    public void PendingRetryErrorDoesNotRenderAsTerminalWhileGenerationIsActive()
    {
        var row = Message("""[{"type":"error","content":"Temporary failure"}]""",
            status: StoredMessageStatus.Sending);
        var presentation = Present(row, isStreaming: true);
        Assert.Null(presentation.ErrorContent);
        Assert.Null(presentation.InlineTerminalText(row, isStreaming: true, stoppedText: "Stopped"));
        Assert.False(presentation.ShowsErrorBar);
    }

    [Fact]
    public void ImageBoundaryAppendsTheTextAsTheFinalAnswer()
    {
        var presentation = Present(Message(
            """[{"type":"thought","content":"plan"},{"type":"tool","toolName":"generate_image"}]""",
            text: "Here it is."));
        Assert.True(presentation.UseTimelineSegments);
        Assert.Equal("answer", MessagePresentation.Type(presentation.OrderedSegments[^1]));
        Assert.Equal("Here it is.", MessagePresentation.Content(presentation.OrderedSegments[^1]));
    }

    [Fact]
    public void RetryTextReadsAttemptAndMaximumFromThePayload()
    {
        var row = Message("[]", retryAttempt: 2, retryMaximum: 5);
        Assert.Equal("Retrying 2/5", MessagePresentation.RetryText(row, "en"));
        Assert.Equal(ToolStrings.Get("en", "generation_retry_attempt", 2, 5),
            MessagePresentation.RetryText(row, "en"));
        Assert.Equal("Retrying 1/5",
            MessagePresentation.RetryText(Message("[]", retryAttempt: 1), "en"));
        Assert.Null(MessagePresentation.RetryText(Message("[]"), "en"));
        Assert.Equal(ToolStrings.Get("zh", "generation_retry_attempt", 2, 5),
            MessagePresentation.RetryText(row, "zh"));
        Assert.NotEqual(MessagePresentation.RetryText(row, "en"), MessagePresentation.RetryText(row, "zh"));
    }

    [Fact]
    public void InlineAndAnswerStatesHaveExactlyOneWhiteDotOwner()
    {
        const string answerJson = """[{"type":"answer","content":"Answer"}]""";
        var empty = Message("[]", status: StoredMessageStatus.Sending);
        var retryBeforeOutput = Message("[]", status: StoredMessageStatus.Sending,
            retryAttempt: 1, retryMaximum: 5);
        var retryAfterPartialAnswer = Message("""[{"type":"answer","content":"Partial answer"}]""",
            text: "Partial answer", status: StoredMessageStatus.Sending, retryAttempt: 1, retryMaximum: 5);
        var answer = Message(answerJson, text: "Answer", status: StoredMessageStatus.Sending);
        var answerWithCitation = Message(
            """[{"type":"answer","content":"Answer"},{"type":"citation","content":"metadata"}]""",
            text: "Answer", status: StoredMessageStatus.Sending);
        var cardThenAnswer = Message(
            """[{"type":"thought","content":"Reasoning"},{"type":"answer","content":"Answer"}]""",
            text: "Answer", status: StoredMessageStatus.Sending);

        (string Label, bool Inline, bool Tail)[] owners =
        [
            ("empty", MessagePresentation.InlineActivityMode(true, false, false, null) !=
                AssistantInlineActivityMode.None,
                MessagePresentation.StreamingTail(empty, true, false, "en").Visible),
            ("retry before output", MessagePresentation.InlineActivityMode(true, false, false, "Retrying 1/5") !=
                AssistantInlineActivityMode.None,
                MessagePresentation.StreamingTail(retryBeforeOutput, true, false, "en").Visible),
            ("retry after partial answer", MessagePresentation.InlineActivityMode(true, true, false, "Retrying 1/5") !=
                AssistantInlineActivityMode.None,
                MessagePresentation.StreamingTail(retryAfterPartialAnswer, true, false, "en").Visible),
            ("answer", MessagePresentation.InlineActivityMode(true, true, false, null) !=
                AssistantInlineActivityMode.None,
                MessagePresentation.StreamingTail(answer, true, false, "en").Visible),
            ("answer with citation", MessagePresentation.InlineActivityMode(true, true, false, null) !=
                AssistantInlineActivityMode.None,
                MessagePresentation.StreamingTail(answerWithCitation, true, false, "en").Visible),
            ("card followed by answer", MessagePresentation.InlineActivityMode(true, true, true, null) !=
                AssistantInlineActivityMode.None,
                MessagePresentation.StreamingTail(cardThenAnswer, true, false, "en").Visible)
        ];

        foreach (var (label, inlineVisible, tailVisible) in owners)
            Assert.True((inlineVisible ? 1 : 0) + (tailVisible ? 1 : 0) == 1, label);
    }

    [Fact]
    public void VisibleCardTailsHaveNoWhiteDotOwner()
    {
        const string earlierAnswer = """{"type":"answer","content":"Earlier answer"}""";
        const string thought = """{"type":"thought","content":"Reasoning"}""";
        const string tool = """{"type":"tool","toolState":"running"}""";
        const string transcription = """{"type":"transcription","content":"Image text"}""";

        StoredMessage Row(string segment, StoredMessageStatus status, string text = "") =>
            Message("[" + segment + "]", text: text, status: status);
        StoredMessage AnswerThen(string segment) =>
            Message("[" + earlierAnswer + "," + segment + "]", text: "Earlier answer",
                status: StoredMessageStatus.Sending);

        (string Label, StoredMessage Message)[] rows =
        [
            ("thinking", Row(thought, StoredMessageStatus.Thinking)),
            ("tool", Row(tool, StoredMessageStatus.ToolCalling)),
            ("transcription", Row(transcription, StoredMessageStatus.Transcribing)),
            ("sending thinking", Row(thought, StoredMessageStatus.Sending)),
            ("sending tool", Row(tool, StoredMessageStatus.Sending)),
            ("sending transcription", Row(transcription, StoredMessageStatus.Sending)),
            ("answer then thinking", AnswerThen(thought)),
            ("answer then tool", AnswerThen(tool)),
            ("answer then transcription", AnswerThen(transcription))
        ];

        foreach (var (label, row) in rows)
        {
            string text = row.Payload.Element.TryGetProperty("text", out var value) ? value.GetString() ?? "" : "";
            Assert.True(MessagePresentation.InlineActivityMode(true, !string.IsNullOrWhiteSpace(text), true, null) ==
                AssistantInlineActivityMode.None, label);
            Assert.False(MessagePresentation.StreamingTail(row, true, false, "en").Visible, label);
        }
    }

    [Fact]
    public void StoppingAndTerminalGenerationStatesHaveNoWhiteDotOwner()
    {
        const string answerJson = """[{"type":"answer","content":"Answer"}]""";
        var activeAnswer = Message(answerJson, text: "Answer", status: StoredMessageStatus.Sending);

        Assert.Equal(AssistantInlineActivityMode.None,
            MessagePresentation.InlineActivityMode(true, true, false, null));
        Assert.False(MessagePresentation.StreamingTail(activeAnswer, true, true, "en").Visible);
        foreach (var status in new[]
                 {
                     StoredMessageStatus.Success, StoredMessageStatus.Stopped, StoredMessageStatus.Error
                 })
        {
            var row = Message(answerJson, text: "Answer", status: status);
            Assert.Equal(AssistantInlineActivityMode.None,
                MessagePresentation.InlineActivityMode(false, true, false, null));
            Assert.False(MessagePresentation.StreamingTail(row, true, false, "en").Visible);
        }
    }

    [Fact]
    public void StoppingHidesTheAnswerTailWhileRetainingOnlyItsStatusSlot()
    {
        const string answerJson = """[{"type":"answer","content":"Answer"}]""";
        var answer = Message(answerJson, text: "Answer", status: StoredMessageStatus.Sending);
        var active = MessagePresentation.StreamingTail(answer, true, false, "en");
        var stopping = MessagePresentation.StreamingTail(answer, false, true, "en");
        var stopped = MessagePresentation.StreamingTail(
            Message(answerJson, text: "Answer", status: StoredMessageStatus.Stopped), false, false, "en");

        Assert.True(active.Visible);
        Assert.False(active.RetainLayout);
        Assert.False(stopping.Visible);
        Assert.True(stopping.RetainLayout);
        Assert.False(stopped.Visible);
        Assert.False(stopped.RetainLayout);
    }

    [Fact]
    public void StoppingInlineActivityRetainsLayoutWithoutOwningTheDot()
    {
        var row = Message("""[{"type":"answer","content":"Answer"}]""", text: "Answer",
            status: StoredMessageStatus.Sending);
        var presentation = Present(row, isStreaming: true);
        var active = MessagePresentation.InlineActivityPresentation(presentation, false, null);
        var stopping = MessagePresentation.InlineActivityPresentation(presentation, true, null);
        Assert.Equal(AssistantInlineActivityMode.None, active.Mode);
        Assert.False(active.RetainLayout);
        Assert.Equal(AssistantInlineActivityMode.None, stopping.Mode);
        Assert.False(stopping.RetainLayout);

        var emptyRow = Message("[]", status: StoredMessageStatus.Sending);
        var empty = MessagePresentation.InlineActivityPresentation(
            Present(emptyRow, isStreaming: true), false, null);
        var emptyStopping = MessagePresentation.InlineActivityPresentation(
            Present(emptyRow, isStreaming: true), true, null);
        Assert.Equal(AssistantInlineActivityMode.Empty, empty.Mode);
        Assert.False(empty.RetainLayout);
        Assert.Equal(AssistantInlineActivityMode.None, emptyStopping.Mode);
        Assert.True(emptyStopping.RetainLayout);
    }
}
