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
                new { type = "thought", content = "thinking", durationMs = 2460 },
                new { type = "answer", content = "answer" },
                new { type = "tool", toolName = "web_search" },
                new { type = "thought", content = " " }
            }
        }, StoredMessageStatus.Thinking);
        var parts = ToolCards.Parts(message).ToArray();
        Assert.Equal(4, parts.Length);
        var group = ToolCards.SheetGroup(parts, 0);
        Assert.Equal(2, group.Length);
        Assert.Equal(2460, ToolCards.Group(message, group, true, "en").LiveBase);
        Assert.Equal("Thought for 2s, called 1 tools", ToolCards.Group(message, group, false, "en").Title);
    }

    [Fact]
    public void LocalizedFormatsResolveWithoutReinterpretingUserInput()
    {
        Assert.Equal("Created %2$s", ToolStrings.Get("en", "tool_created_skill", "%2$s"));
        Assert.Equal("Answered 1 question", ToolStrings.Get("en", "tool_questions_answered", 1));
        Assert.Equal("Answered 1 of 3 questions", ToolStrings.Get("en", "tool_questions_mixed", 1, 3));
        foreach (var lang in new[] { "ar", "zh", "zh-Hant", "en", "ja", "de", "es", "fr", "ko", "pt-BR", "ru", "vi" })
        {
            Assert.NotEqual("tool_thinking", ToolStrings.Get(lang, "tool_thinking"));
            Assert.DoesNotContain("%", ToolCards.Duration(3712000, false, lang, 3));
        }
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
