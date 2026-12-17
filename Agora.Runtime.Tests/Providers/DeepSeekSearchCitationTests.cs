using System.Text.Json;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class DeepSeekSearchCitationTests
{
    private static JsonElement Payload(string answer, params object[] sources) => JsonSerializer.SerializeToElement(new
    {
        text = answer,
        segments = sources.Select(source => new { type = "citation", content = JsonSerializer.Serialize(source) })
    });

    [Fact]
    public void ReloadDeduplicatesAndRecoversOnlyUnambiguousAnchors()
    {
        var data = Payload("one 😄abc one",
            new { version = 2, url = "https://unsupported.invalid" },
            new { url = "https://EXAMPLE.org:443/", title = "First", anchors = new[] {
                new { startIndex = 1, endIndex = 4, citedText = "abc" },
                new { startIndex = 1, endIndex = 4, citedText = "one" } } },
            new { url = "https://example.org", title = "Second", anchors = new[] {
                new { startIndex = 6, endIndex = 9, citedText = "abc" },
                new { startIndex = 10, endIndex = 13, citedText = "one" } } },
            new { url = "https://other.invalid", title = "Third", anchors = new[] {
                new { startIndex = 20, endIndex = 23, citedText = "one" } } });
        var result = AnswerCitations.Read(data);
        Assert.Equal(2, result.Length);
        Assert.Equal("First", result[0].Title);
        Assert.Equal([new CitationAnchor(6, 9, "abc"), new CitationAnchor(10, 13, "one")], result[0].Anchors);
        Assert.Empty(result[1].Anchors);
    }

    [Fact]
    public void CopyPreservesMarkdownAndEscapesSourceTitleAndTarget()
    {
        const string body = "😀 [ordinary](https://example.org) and **claim**";
        var data = Payload(body + "\uE200cite\uE202turn0search0\uE201",
            new { title = "Bad", url = "javascript:alert(1)" },
            new { title = "[Title]\n– text", url = "https://www.example.org/(item)" });
        Assert.Equal(body + "\n\n## Sources\n1. [\\[Title\\] – text](https://www.example.org/%28item%29)", AnswerCitations.Copy(data));
        Assert.Equal("example.org", Assert.Single(AnswerCitations.Read(data)).Label);
    }

    [Fact]
    public void MalformedOrOversizedMetadataDoesNotBreakTheAnswer()
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            text = "claim",
            segments = new[] { "{", "null", "5", "{\"url\":\"https://example.org\",\"anchors\":[null,1]}" }
                .Select(json => new { type = "citation", content = json })
        });
        Assert.Empty(Assert.Single(AnswerCitations.Read(data)).Anchors);
        var many = Payload(new string('a', 40), Enumerable.Range(0, 110).Select(i => (object)new
        {
            url = $"https://example.org/{i}", title = new string('a', 800),
            anchors = Enumerable.Range(0, 40).Select(j => new { startIndex = j, endIndex = j + 1, citedText = "a" })
        }).ToArray());
        var sources = AnswerCitations.Read(many);
        Assert.Equal(99, sources.Length);
        Assert.All(sources, source => { Assert.Equal(32, source.Anchors.Count); Assert.Equal(512, source.Title.Length); });
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/test")]
    [InlineData("https://user:pass@example.org")]
    [InlineData("https://example.org/ path")]
    [InlineData("http:\\example.org")]
    [InlineData("https://example.org/a\nb")]
    [InlineData("https://example.org/\"bad\"")]
    [InlineData("data:text/html,hello")]
    [InlineData("example.org")]
    public void RejectsUnsafeSource(string url)
    {
        Assert.Null(AnswerCitations.SafeUrl(url));
        Assert.Equal("body", AnswerCitations.Copy(Payload("body", new { url })));
    }
}
