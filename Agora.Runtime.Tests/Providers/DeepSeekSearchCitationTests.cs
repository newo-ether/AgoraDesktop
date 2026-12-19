using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

// Mirrors Android core/model CitationPolicyTest plus the segment persistence contract
// (version 1 citation segments decoded by ChatMessage.citationRecords).
public sealed class DeepSeekSearchCitationTests
{
    private static JsonElement Payload(string answer, params string[] segments) =>
        JsonSerializer.SerializeToElement(new
        {
            text = answer,
            segments = segments.Select(content => new { type = "citation", content })
        });

    [Fact]
    public void SafeUrlAndUtf16AnchorNormalizeIntoOneDurableRecord()
    {
        const string answer = "A \U0001F600 grounded claim";
        var citation = CitationPolicy.Create("OpenAI", "URL", "Example", "HTTPS://Example.COM:443/a/../source",
            anchors: [new CitationAnchor(5, answer.Length, "grounded claim")], answerText: answer);
        Assert.NotNull(citation);
        Assert.Equal("https://example.com/source", citation!.Url);
        Assert.Equal("grounded claim", Assert.Single(citation.AnchorsOrEmpty).CitedText);
        var encoded = CitationPolicy.Encode(citation);
        var roundTrip = CitationPolicy.Decode(encoded, answer);
        Assert.NotNull(roundTrip);
        Assert.Equal(citation with { Anchors = null }, roundTrip! with { Anchors = null });
        Assert.Equal(citation.AnchorsOrEmpty, roundTrip.AnchorsOrEmpty);
    }

    [Fact]
    public void ItemRelativeAnchorRelocatesToItsUniqueExactFinalAnswerOccurrence()
    {
        const string cited = "([openai.com](https://openai.com/research/index/?utm_source=openai))";
        string finalAnswer = "Earlier tool-facing answer.\n\nLater answer " + cited;
        int itemRelativeStart = "Later answer ".Length;
        var persisted = CitationPolicy.Create("openai", "url", "OpenAI Research",
            "https://openai.com/research/index/?utm_source=openai",
            anchors: [new CitationAnchor(itemRelativeStart, itemRelativeStart + cited.Length, cited)]);
        Assert.NotNull(persisted);
        var recovered = CitationPolicy.Normalize(persisted!, finalAnswer);
        Assert.NotNull(recovered);
        int expectedStart = finalAnswer.IndexOf(cited, StringComparison.Ordinal);
        Assert.Equal(new CitationAnchor(expectedStart, expectedStart + cited.Length, cited),
            Assert.Single(recovered!.AnchorsOrEmpty));
    }

    [Fact]
    public void AmbiguousExactCitedTextRemainsSourcesOnly()
    {
        const string cited = "([openai.com](https://openai.com/research))";
        string finalAnswer = cited + " and " + cited;
        var persisted = CitationPolicy.Create("openai", "url", "OpenAI Research", "https://openai.com/research",
            anchors: [new CitationAnchor(4, 4 + cited.Length, cited)]);
        Assert.NotNull(persisted);
        var normalized = CitationPolicy.Normalize(persisted!, finalAnswer);
        Assert.NotNull(normalized);
        Assert.Empty(normalized!.AnchorsOrEmpty);
    }

    [Fact]
    public void InvalidAnchorBecomesSourcesOnlyAndUnsafeUrlWithoutTitleIsDropped()
    {
        var citation = CitationPolicy.Create("gemini", "url", "Grounding", "https://example.com",
            anchors: [new CitationAnchor(0, 4, "wrong")], answerText: "text");
        Assert.NotNull(citation);
        Assert.Empty(citation!.AnchorsOrEmpty);
        Assert.Null(CitationPolicy.Create("openai", "url", url: "javascript:alert(1)"));
    }

    [Fact]
    public void DeduplicationPreservesSourceOrderAndMergesAnchors()
    {
        const string answer = "first second";
        var first = CitationPolicy.Create("openai", "url", "One", "https://example.com/source",
            anchors: [new CitationAnchor(0, 5, "first")], answerText: answer)!;
        var repeated = CitationPolicy.Create("gemini", "url", "Duplicate provider title",
            "https://EXAMPLE.com:443/source",
            anchors: [new CitationAnchor(6, 12, "second")], answerText: answer)!;
        var result = CitationPolicy.Deduplicate([first, repeated], answer);
        var source = Assert.Single(result);
        Assert.Equal("One", source.Title);
        Assert.Equal(new[] { "first", "second" }, source.AnchorsOrEmpty.Select(anchor => anchor.CitedText));
    }

    [Fact]
    public void PrivateMarkersAreRemovedWithoutChangingSurroundingText()
    {
        const string raw = "Before\uE200cite\uE202turn0search2\uE202turn0search4\uE201, after " +
            "\u3010turn0search8\u3011 and [ordinary](https://example.com).";
        Assert.Equal("Before, after  and [ordinary](https://example.com).",
            CitationPolicy.StripPrivateMarkers(raw));
    }

    [Fact]
    public void PlainProviderMarkersAreRemovedFromCopyableText()
    {
        const string raw = "Before citeturn3search1turn7search1, after citeturn9search";
        Assert.Equal("Before , after ", CitationPolicy.StripPrivateMarkers(raw));
    }

    [Fact]
    public void CopyEmitsPortableSourcesWithoutPrivateIdsOrUnsafeUrls()
    {
        var linked = CitationPolicy.Create("openai", "url", "Source [one]", "https://example.com/a)b",
            providerSourceId: "turn0search2")!;
        var file = CitationPolicy.Create("anthropic", "file", "Report", fileName: "report.pdf",
            providerSourceId: "file-secret", location: "Page 3")!;
        string copied = CitationPolicy.CopyText("Answer", [linked, file]);
        Assert.Contains("## Sources", copied);
        Assert.Contains("[Source \\[one\\]](https://example.com/a%29b)", copied);
        Assert.Contains("2. Report - Page 3", copied);
        Assert.DoesNotContain("turn0search2", copied);
        Assert.DoesNotContain("file-secret", copied);
    }

    [Fact]
    public void SourceAndAnchorCountsAreBoundedDeterministically()
    {
        var sources = Enumerable.Range(0, 120).Select(index =>
            CitationPolicy.Create("test", "url", $"Source {index}", $"https://example.com/{index}")!).ToArray();
        string answer = new('x', 40);
        var anchored = CitationPolicy.Create("test", "document", "Bounded anchors",
            providerSourceId: "bounded",
            anchors: answer.Select((_, index) => new CitationAnchor(index, index + 1, "x")).ToArray(),
            answerText: answer)!;
        Assert.Equal(CitationPolicy.MaxSources, CitationPolicy.Deduplicate(sources).Count);
        Assert.Equal(CitationPolicy.MaxAnchorsPerSource, anchored.AnchorsOrEmpty.Count);
        Assert.Equal(31, anchored.AnchorsOrEmpty[^1].StartIndex);
    }

    [Fact]
    public void EncodedSegmentOmitsDefaultVersionAndEmptyAnchorsButKeepsNullMetadata()
    {
        var record = CitationPolicy.Create("deepseek", "url", "Example", "https://example.org")!;
        var encoded = JsonNode.Parse(CitationPolicy.Encode(record))!.AsObject();
        Assert.False(encoded.ContainsKey("version"));
        Assert.False(encoded.ContainsKey("anchors"));
        Assert.True(encoded.ContainsKey("url"));
        Assert.Equal("https://example.org", encoded["url"]!.GetValue<string>());
        Assert.Null(encoded["fileName"]);
        Assert.Equal(CitationPolicy.Version, record.Version);
    }

    [Fact]
    public void SegmentsReloadThroughCitationRecordsAndIgnoreMalformedEntries()
    {
        var record = CitationPolicy.Create("deepseek", "url", "Example", "https://example.org",
            anchors: [new CitationAnchor(0, 5, "claim")], answerText: "claim text")!;
        var data = Payload("claim text", CitationPolicy.Encode(record), "{", "null", "5",
            "{\"url\":\"https://example.org\",\"anchors\":[null,1]}");
        var sources = CitationSegments.Read(data);
        var loaded = Assert.Single(sources);
        Assert.Equal(record.SourceId, loaded.SourceId);
        Assert.Equal(record.Title, loaded.Title);
        Assert.Equal(record.AnchorsOrEmpty, loaded.AnchorsOrEmpty);
        Assert.Equal("claim text", CitationPolicy.CopyText("claim text", sources).Split("\n\n## Sources")[0]);
    }

    [Fact]
    public void ReloadDeduplicatesRepeatedSegmentsAndKeepsUnambiguousAnchorsOnly()
    {
        const string answer = "one \U0001F600abc one";
        static string Stored(string title, string url, params CitationAnchor[] anchors)
        {
            var record = CitationPolicy.Create("deepseek", "url", title, url)!;
            return CitationPolicy.Encode(record with { Anchors = anchors });
        }
        var data = Payload(answer,
            CitationPolicy.Encode(new CitationRecord(2, "citation_old", "deepseek", "url", "Unsupported")),
            Stored("First", "https://example.org", new CitationAnchor(1, 4, "abc"), new CitationAnchor(1, 4, "one")),
            Stored("Second", "https://example.org", new CitationAnchor(6, 9, "abc"), new CitationAnchor(10, 13, "one")),
            Stored("Third", "https://other.invalid", new CitationAnchor(20, 23, "one")));
        var result = CitationSegments.Read(data);
        Assert.Equal(2, result.Count);
        Assert.Equal("First", result[0].Title);
        Assert.Equal(new[] { new CitationAnchor(6, 9, "abc"), new CitationAnchor(10, 13, "one") },
            result[0].AnchorsOrEmpty);
        Assert.Empty(result[1].AnchorsOrEmpty);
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
        Assert.Null(CitationPolicy.SafeHttpUrl(url));
        Assert.Null(CitationPolicy.Create("test", "url", url: url));
        Assert.Equal("body", CitationPolicy.CopyText("body", []));
    }
}

