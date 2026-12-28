using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests.ToolPresentation;

public sealed class ToolCardsTests
{
    private static StoredMessage Row(object payload, StoredMessageStatus status = StoredMessageStatus.Success) =>
        new("m", "c", null, "run", 0, StoredMessageRole.Model, status, 1,
            payload: new JsonObjectPayload(JsonSerializer.Serialize(payload)));

    [Fact]
    public void ToolMediaMatchesVisibleDetailOrdinalsAndKeepsImageOffsets()
    {
        var message = Row(new
        {
            thoughts = "prepare",
            segments = new object[]
            {
                new { type = "thought", content = "prepare" },
                new { type = "tool", toolName = "file_view_image", toolImages = new[] { new { path = "original" } } },
                new { type = "answer", content = "first" },
                new { type = "hosted_tool", toolName = "image_generate", toolImages = new object[]
                    { new { path = "blocked", unavailable = true }, new { path = "generated" } } },
                new { type = "tool", toolName = "web_search" }
            }
        });
        string? Media(string detail, int i = 0) =>
            WebBrowserSession.MediaReference(message, ["", "api", "tool-images", "c", "m", detail, i.ToString()], i);
        Assert.Null(Media("0"));
        Assert.Equal("original", Media("1"));
        Assert.Null(Media("2"));
        Assert.Equal("generated", Media("2", 1));
        Assert.Null(Media("2", 2));
        Assert.Null(Media("3"));
        Assert.Null(Media("4"));
        var parts = ToolCards.Parts(message).ToArray();
        Assert.Equal(2, ToolCards.SheetGroup(parts, 0).Length);
        Assert.True(ToolCards.IsImage(Assert.Single(ToolCards.SheetGroup(parts, 2))));
        Assert.Equal("web_search", ToolLabels.Name(Assert.Single(ToolCards.SheetGroup(parts, 3))));
    }

    [Fact]
    public void CompactDetailsSpanAnswersWithoutDuplicatingThoughtsOrFinalText()
    {
        var message = Row(new
        {
            text = "answer", thoughts = "thinking",
            segments = new object[]
            {
                new { type = "thought", content = "thinking", durationMs = 2460, durationSampledAtElapsedRealtimeMs = 9000L },
                new { type = "answer", content = "answer" },
                new { type = "tool", toolName = "web_search" },
                new { type = "thought", content = " " }
            }
        }, StoredMessageStatus.Thinking);
        var parts = ToolCards.Parts(message).ToArray();
        Assert.Equal(3, parts.Length);
        var group = ToolCards.SheetGroup(parts, 0);
        Assert.Equal(2, group.Length);
        Assert.Equal(2460, ToolCards.Group(message, group, true, true, true, "en").LiveBase);
        Assert.Equal(9000, ToolCards.Group(message, group, true, true, true, "en").LiveSampledAt);
        Assert.Equal("Thought for 2s, called 1 tools", ToolCards.Group(message, group, false, false, false, "en").Title);
    }

    [Fact]
    public void MergeAdjacentSegmentsMatchesAndroidComposeProjection()
    {
        var message = Row(new
        {
            segments = new object[]
            {
                new { type = "thought", content = "   ", durationMs = 200L, durationSampledAtElapsedRealtimeMs = 1000L, streamingTextDeltas = new[] { "   " } },
                new { type = "citation", content = "[1]" },
                new { type = "thought", content = "plan ", durationMs = 800L, streamingTextDeltas = new[] { "plan " } },
                new { type = "tool", toolName = "google_search", content = "hidden" },
                new { type = "thought", content = "step", durationMs = 500L, durationSampledAtElapsedRealtimeMs = 2500L, streamingTextDeltas = new[] { "step" } },
                new { type = "transcription", content = "img1" },
                new { type = "transcription", content = "img2" },
                new { type = "answer", content = "Hello " },
                new { type = "citation", content = "[2]" },
                new { type = "answer", content = "world" },
                new { type = "thought", content = "   " }
            }
        });

        var parts = ToolCards.Parts(message).ToArray();
        Assert.Equal(4, parts.Length);

        Assert.Equal("thought", parts[0].GetProperty("type").GetString());
        Assert.Equal("   plan step", parts[0].GetProperty("content").GetString());
        Assert.Equal(1500L, parts[0].GetProperty("durationMs").GetInt64());
        Assert.Equal(2500L, parts[0].GetProperty("durationSampledAtElapsedRealtimeMs").GetInt64());
        Assert.Equal(["   ", "plan ", "step"],
            parts[0].GetProperty("streamingTextDeltas").EnumerateArray().Select(e => e.GetString()!).ToArray());

        // Transcriptions stay separate (1:1 per image).
        Assert.Equal("transcription", parts[1].GetProperty("type").GetString());
        Assert.Equal("img1", parts[1].GetProperty("content").GetString());
        Assert.Equal("transcription", parts[2].GetProperty("type").GetString());
        Assert.Equal("img2", parts[2].GetProperty("content").GetString());

        Assert.Equal("answer", parts[3].GetProperty("type").GetString());
        Assert.Equal("Hello world", parts[3].GetProperty("content").GetString());
    }

    [Fact]
    public void GroupedInfoBlockEndExclusiveAndTimelinePositionsSplitOnImageAndVisibleAnswer()
    {
        var segments = ToolCards.MergeAdjacentSegments(new[]
        {
            JsonSerializer.SerializeToElement(new { type = "thought", content = "think" }),
            JsonSerializer.SerializeToElement(new { type = "answer", content = "   " }),
            JsonSerializer.SerializeToElement(new { type = "tool", toolName = "web_search" }),
            JsonSerializer.SerializeToElement(new { type = "hosted_tool", toolName = "image_generate" }),
            JsonSerializer.SerializeToElement(new { type = "tool", toolName = "shell_exec" }),
            JsonSerializer.SerializeToElement(new { type = "answer", content = "Done." }),
            JsonSerializer.SerializeToElement(new { type = "tool", toolName = "file_read" })
        });

        // Blank answer does not split the first group; image_generate is included and closes the group.
        Assert.Equal(4, ToolCards.GroupedInfoBlockEndExclusive(segments, 0));
        Assert.Equal(5, ToolCards.GroupedInfoBlockEndExclusive(segments, 4));
        Assert.Equal(7, ToolCards.GroupedInfoBlockEndExclusive(segments, 6));

        Assert.Equal(SegmentGroupPosition.First, ToolCards.TimelineSegmentGroupPosition(segments, 0));
        Assert.Equal(SegmentGroupPosition.Single, ToolCards.TimelineSegmentGroupPosition(segments, 1)); // blank answer
        Assert.Equal(SegmentGroupPosition.Middle, ToolCards.TimelineSegmentGroupPosition(segments, 2));
        Assert.Equal(SegmentGroupPosition.Last, ToolCards.TimelineSegmentGroupPosition(segments, 3));   // image_generate ends group
        Assert.Equal(SegmentGroupPosition.Single, ToolCards.TimelineSegmentGroupPosition(segments, 4)); // after image_generate, before answer
        Assert.Equal(SegmentGroupPosition.Single, ToolCards.TimelineSegmentGroupPosition(segments, 6)); // after visible answer
    }

    [Fact]
    public void LocalizedFormatsResolveWithoutReinterpretingUserInput()
    {
        Assert.Equal("Created %2$s", ToolStrings.Get("en", "tool_created_skill", "%2$s"));
        Assert.Equal("Answered 1 question", ToolStrings.Get("en", "tool_questions_answered", 1));
        Assert.Equal("Answered 1 of 3 questions", ToolStrings.Get("en", "tool_questions_mixed", 1, 3));
        foreach (var lang in new[] { "ar", "zh", "zh-Hant", "en", "ja", "de", "es", "fr", "ko", "pl", "pt-BR", "ru", "vi" })
        {
            Assert.NotEqual("tool_thinking", ToolStrings.Get(lang, "tool_thinking"));
            Assert.DoesNotContain("%", ToolCards.Duration(3712000, false, lang, 3));
        }
    }

    [Theory]
    [InlineData(0, "plików")]
    [InlineData(1, "plik")]
    [InlineData(2, "pliki")]
    [InlineData(4, "pliki")]
    [InlineData(5, "plików")]
    [InlineData(11, "plików")]
    [InlineData(12, "plików")]
    [InlineData(14, "plików")]
    [InlineData(21, "plików")]
    [InlineData(22, "pliki")]
    [InlineData(112, "plików")]
    [InlineData(124, "pliki")]
    public void PolishToolCountsHandleTeensAndEndings(int count, string noun)
    {
        Assert.Equal("pl", ToolStrings.Language("pl-PL"));
        Assert.Equal($"Odczytano {count} {noun}", ToolStrings.Get("pl-PL", "tool_read_files_count", count));
    }

    [Fact]
    public void PolishToolSummariesKeepUserTextAndUseTheTotalQuestionCount()
    {
        Assert.Equal("Utworzono: %2$s", ToolStrings.Get("pl", "tool_created_skill", "%2$s"));
        Assert.Equal("Odpowiedziano na 1 z 3 pytań", ToolStrings.Get("pl", "tool_questions_mixed", 1, 3));
    }

    [Fact]
    public void IncompleteArgumentsRemainStructuredAndMalformedPayloadsRemainReadable()
    {
        var root = ToolDocuments.Project("{\"query\":\"sea\\u002", "en").GetProperty("roots")[0];
        Assert.False(root.GetProperty("complete").GetBoolean());
        var entry = root.GetProperty("entries")[0];
        Assert.Equal("query", entry.GetProperty("key").GetString());
        Assert.Equal("sea", entry.GetProperty("value").GetProperty("content").GetString());
        foreach (var invalid in new[] { "{\"a\":wrong}", "[1,]", "not JSON", new string('[', 1000) })
        {
            var raw = ToolDocuments.Project(invalid, "en");
            Assert.Equal(invalid, raw.GetProperty("text").GetString());
            Assert.Equal(0, raw.GetProperty("roots").GetArrayLength());
        }
    }

    [Theory]
    [InlineData("…[truncated for persistence]")]
    [InlineData("[Filo preview truncated; full output remains in Codex.]")]
    public void PreviewMarkerAndPartialLastValueSurviveDeduplication(string marker)
    {
        var document = ToolDocuments.Project("{}\n{}\ntrue\n1e-\n" + marker, "en");
        Assert.Equal(marker, document.GetProperty("marker").GetString());
        var roots = document.GetProperty("roots");
        Assert.Equal(3, roots.GetArrayLength());
        Assert.Equal("No content", roots[0].GetProperty("emptyText").GetString());
        Assert.Equal("BOOLEAN", roots[1].GetProperty("kind").GetString());
        Assert.False(roots[2].GetProperty("complete").GetBoolean());
    }
}
