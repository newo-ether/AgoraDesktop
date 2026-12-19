using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

// Mirrors Android core/presentation CitationStreamingProjectionTest, the projection cases of
// app CitationMessageContentTest and app WebUiTextMappingTest.
public sealed class CitationProjectionTests
{
    private static CitationRecord Citation(string answer, string title, string url,
        params (int Start, int EndInclusive)[] ranges) =>
        CitationPolicy.Create("test", "web", title, url,
            anchors: ranges.Select(range => new CitationAnchor(range.Start, range.EndInclusive + 1,
                answer[range.Start..(range.EndInclusive + 1)])).ToArray(), answerText: answer)!;

    [Fact]
    public void RealOpenAiItemRelativeLinkIsRelocatedAndReplacedByOneNativeCapsule()
    {
        const string url = "https://openai.com/research/index/?utm_source=openai";
        const string cited = "([openai.com](" + url + "))";
        const string providerAnswer = "OpenAI research: " + cited;
        const string finalAnswer = "Earlier answer before tool. " + providerAnswer;
        int localStart = providerAnswer.IndexOf(cited, StringComparison.Ordinal);
        var source = CitationPolicy.Create("openai", "url", "OpenAI Research", url,
            anchors: [new CitationAnchor(localStart, localStart + cited.Length, cited)])!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(finalAnswer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal("Earlier answer before tool. OpenAI research: " + marker.Token, projection.Markdown);
        Assert.DoesNotContain("([openai.com]", projection.Markdown);
        Assert.DoesNotContain(url, projection.Markdown);
        Assert.Equal("openai.com", marker.Label);
    }

    [Fact]
    public void LabelOnlyAnchorReplacesTheContainingSameSourceWrapper()
    {
        const string url = "https://youtube.com/watch?v=source";
        const string label = "youtube.com";
        const string wrapper = "([" + label + "](" + url + "))";
        const string answer = "Grounded claim " + wrapper;
        int labelStart = answer.IndexOf(label, StringComparison.Ordinal);
        var source = CitationPolicy.Create("openai", "url", "YouTube", url,
            anchors: [new CitationAnchor(labelStart, labelStart + label.Length, label)], answerText: answer)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal("Grounded claim " + marker.Token, projection.Markdown);
    }

    [Fact]
    public void MarkdownLinkAnchorReplacesTheContainingSameSourceWrapper()
    {
        const string url = "https://youtube.com/watch?v=source";
        const string link = "[youtube.com](" + url + ")";
        const string wrapper = "(" + link + ")";
        const string answer = "Grounded claim " + wrapper;
        int linkStart = answer.IndexOf(link, StringComparison.Ordinal);
        var source = CitationPolicy.Create("openai", "url", "YouTube", url,
            anchors: [new CitationAnchor(linkStart, linkStart + link.Length, link)], answerText: answer)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal("Grounded claim " + marker.Token, projection.Markdown);
    }

    [Fact]
    public void UniqueSameSourceWrapperWithoutAnAnchorBecomesOneCapsule()
    {
        const string url = "https://youtube.com/watch?v=source";
        const string wrapper = "([youtube.com](" + url + "))";
        const string answer = "Grounded claim " + wrapper;
        var source = CitationPolicy.Create("openai", "url", "YouTube", url)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal("Grounded claim " + marker.Token, projection.Markdown);
    }

    [Fact]
    public void OrdinaryMarkdownLinkWithoutCitationWrapperRemainsMarkdown()
    {
        const string url = "https://youtube.com/watch?v=source";
        const string answer = "Open [youtube.com](" + url + ")";
        var source = CitationPolicy.Create("openai", "url", "YouTube", url)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        Assert.Equal(answer, projection.Markdown);
        Assert.Empty(projection.Markers);
    }

    [Fact]
    public void RepeatedSameSourceWrappersWithoutAnchorsRemainAmbiguous()
    {
        const string url = "https://youtube.com/watch?v=source";
        const string wrapper = "([youtube.com](" + url + "))";
        string answer = wrapper + " and " + wrapper;
        var source = CitationPolicy.Create("openai", "url", "YouTube", url)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        Assert.Equal(answer, projection.Markdown);
        Assert.Empty(projection.Markers);
    }

    [Fact]
    public void SeparatelyAnchoredSameSourceWrappersAreBothReplaced()
    {
        const string url = "https://youtube.com/watch?v=source";
        const string label = "youtube.com";
        const string wrapper = "([" + label + "](" + url + "))";
        string answer = wrapper + " and " + wrapper;
        int firstLabelStart = answer.IndexOf(label, StringComparison.Ordinal);
        int secondLabelStart = answer.LastIndexOf(label, StringComparison.Ordinal);
        var source = CitationPolicy.Create("openai", "url", "YouTube", url,
            anchors:
            [
                new CitationAnchor(firstLabelStart, firstLabelStart + label.Length, label),
                new CitationAnchor(secondLabelStart, secondLabelStart + label.Length, label)
            ], answerText: answer)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal(marker.Token + " and " + marker.Token, projection.Markdown);
    }

    [Fact]
    public void WrapperUrlContainingParenthesesUsesTheAstRange()
    {
        const string url = "https://en.wikipedia.org/wiki/Function_(mathematics)";
        const string wrapper = "([wikipedia.org](" + url + "))";
        const string answer = "Grounded claim " + wrapper;
        var source = CitationPolicy.Create("openai", "url", "Wikipedia", url)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal("Grounded claim " + marker.Token, projection.Markdown);
    }

    [Fact]
    public void UnsafeParenthesizedLinkIsNotReclassified()
    {
        const string wrapper = "([example](javascript:alert(1)))";
        var source = CitationPolicy.Create("openai", "url", "Example", "javascript:alert(1)")!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(wrapper, [source]);
        Assert.Equal(wrapper, projection.Markdown);
        Assert.Empty(projection.Markers);
    }

    [Fact]
    public void ParenthesizedLinkToAnotherTargetIsNotReplaced()
    {
        const string cited = "([example.com](https://example.com/not-the-source))";
        var source = CitationPolicy.Create("openai", "url", "OpenAI", "https://openai.com/research",
            anchors: [new CitationAnchor(0, cited.Length, cited)], answerText: cited)!;
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(cited, [source]);
        Assert.Equal(cited, projection.Markdown);
        Assert.Empty(projection.Markers);
    }

    [Fact]
    public void OrdinaryClaimCitationKeepsClaimAndAppendsCapsule()
    {
        const string answer = "Grounded claim";
        var source = Citation(answer, "OpenAI", "https://openai.com/research", (0, answer.Length - 1));
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal(answer + marker.Token, projection.Markdown);
    }

    [Fact]
    public void AdjacentCitationsCollapseIntoOneCapsuleWithAdditionalCount()
    {
        const string answer = "Grounded claim";
        var sources = new[]
        {
            Citation(answer, "Example one", "https://example.com/one", (0, answer.Length - 1)),
            Citation(answer, "Example two", "https://second.example/two", (0, answer.Length - 1)),
            Citation(answer, "Example three", "https://third.example/three", (0, answer.Length - 1))
        };
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, sources);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal(sources.Select(source => source.SourceId), marker.Sources.Select(source => source.SourceId));
        Assert.Equal(2, marker.AdditionalCount);
        Assert.Equal("example.com +2", marker.DisplayLabel);
        Assert.Equal(answer + marker.Token, projection.Markdown);
        Assert.Equal(1, projection.Markdown.Count(character => character == marker.Token));
    }

    [Fact]
    public void CitationsSeparatedByVisibleAnswerTextRemainSeparateCapsules()
    {
        const string answer = "Alpha and beta";
        var first = Citation(answer, "First", "https://first.example/a", (0, 4));
        var second = Citation(answer, "Second", "https://second.example/b", (10, 13));
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [first, second]);
        Assert.Equal(2, projection.Markers.Count);
        Assert.All(projection.Markers, marker => Assert.Single(marker.Sources));
        Assert.Contains(projection.Markers[0].Token + " and ", projection.Markdown);
    }

    [Fact]
    public void CodeAndLinkAnchorsFallBackToSourcesOnly()
    {
        const string answer = "`code` and [link](https://example.com) plus plain";
        int codeStart = answer.IndexOf("code", StringComparison.Ordinal);
        int linkStart = answer.IndexOf("link", StringComparison.Ordinal);
        int plainStart = answer.IndexOf("plain", StringComparison.Ordinal);
        var source = Citation(answer, "Example", "https://example.com/b",
            (codeStart, codeStart + 3), (linkStart, linkStart + 3), (plainStart, plainStart + 4));
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, [source]);
        var marker = Assert.Single(projection.Markers);
        Assert.Equal(1, projection.Markdown.Count(character => character == marker.Token));
        Assert.Equal(plainStart + 5, projection.Markdown.IndexOf(marker.Token));
    }

    [Fact]
    public void InlineLabelsPreferNormalizedHostThenFileName()
    {
        var urlSource = CitationPolicy.Create("openai", "url", "OpenAI", "https://www.OpenAI.com/research")!;
        var fileSource = CitationPolicy.Create("anthropic", "file", "Quarterly report",
            fileName: "report.pdf", providerSourceId: "file-1")!;
        Assert.Equal("openai.com", CitationMarkdownProjectionRules.CitationInlineLabel(urlSource));
        Assert.Equal("report.pdf", CitationMarkdownProjectionRules.CitationInlineLabel(fileSource));
    }

    [Fact]
    public void TimelineSliceShiftsAnchorsWithoutRenumberingSources()
    {
        const string answer = "First. Second.";
        var first = Citation(answer, "First source", "https://example.com/first", (0, 5));
        var second = Citation(answer, "Second source", "https://example.com/second", (7, 13));
        var sliced = CitationMarkdownProjectionRules.CitationRecordsForAnswerSlice([first, second], 7, "Second.");
        Assert.Empty(sliced[0].AnchorsOrEmpty);
        Assert.Equal(new CitationAnchor(0, 7, "Second."), Assert.Single(sliced[1].AnchorsOrEmpty));
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown("Second.", sliced);
        Assert.Equal(2, Assert.Single(projection.Markers).Number);
    }

    [Fact]
    public void OriginalPositionsSurviveGroupedInsertionsWrappersAndPrivateMarkerCleanup()
    {
        foreach (string answer in new[]
        {
            "Alpha beta",
            "Alpha ([link](https://example.com/a)) beta",
            "Alpha \uE200cite\uE202turn9search9\uE201 beta"
        })
        {
            var source = Citation(answer, "Example", "https://example.com/a", (0, 4));
            var projection = CitationMarkdownProjectionRules.Project(answer, [source], isStreaming: false,
                includeSourcePositions: true)!;
            Assert.Equal(projection.Markdown.Length, projection.SourcePositions.Count);
            int index = projection.Markdown.IndexOf("beta", StringComparison.Ordinal);
            Assert.Equal(answer.IndexOf("beta", StringComparison.Ordinal), projection.SourcePositions[index]);
            for (int position = 0; position < projection.Markdown.Length; position++)
            {
                if (projection.Markers.Any(marker => marker.Token == projection.Markdown[position])) continue;
                Assert.Equal(answer[projection.SourcePositions[position]], projection.Markdown[position]);
            }
        }
    }

    [Fact]
    public void ValidClaimsStayUnprojectedWhileStreamingThenReuseOneTerminalCapsule()
    {
        const string answer = "Alpha and beta.";
        var source = Citation(answer, "Example", "https://example.com/a", (0, 4), (10, 13));
        var projection = CitationMarkdownProjectionRules.Project(answer, [source], isStreaming: false)!;
        var marker = Assert.Single(projection.Markers);
        Assert.Equal(1, marker.Number);
        Assert.Equal("example.com", marker.Label);
        Assert.DoesNotContain('(', marker.Label);
        Assert.DoesNotContain(')', marker.Label);
        Assert.Equal(2, projection.Markdown.Count(character => character == marker.Token));
        var streamingBeforeCitation = CitationMarkdownProjectionRules.Project(answer, [], isStreaming: true)!;
        var streamingAfterCitation = CitationMarkdownProjectionRules.Project(answer, [source], isStreaming: true)!;
        Assert.Equal(answer, streamingBeforeCitation.Markdown);
        Assert.Equal(answer, streamingAfterCitation.Markdown);
        Assert.Empty(streamingBeforeCitation.Markers);
        Assert.Empty(streamingAfterCitation.Markers);
        Assert.NotEqual(answer, projection.Markdown);
    }

    [Fact]
    public void StreamingWithholdsUnresolvedCitationWrapperAndTerminalRestoresOrdinaryMarkdown()
    {
        const string complete = "Research ([openai.com](https://openai.com/news))";
        const string partial = "Research ([openai.com](https://openai.com/news";
        const string opening = "Research (";
        var streamingOpening = CitationMarkdownProjectionRules.Project(opening, [], isStreaming: true);
        var streamingComplete = CitationMarkdownProjectionRules.Project(complete, [], isStreaming: true);
        var streamingPartial = CitationMarkdownProjectionRules.Project(partial, [], isStreaming: true);
        var terminal = CitationMarkdownProjectionRules.Project(complete, [], isStreaming: false);
        Assert.NotNull(streamingOpening);
        Assert.NotNull(streamingComplete);
        Assert.NotNull(streamingPartial);
        Assert.Equal("Research ", streamingOpening!.Markdown);
        Assert.Equal("Research ", streamingComplete!.Markdown);
        Assert.Equal("Research ", streamingPartial!.Markdown);
        Assert.Empty(streamingComplete.Markers);
        Assert.Equal(complete, terminal!.Markdown);
    }

    [Fact]
    public void PlainProviderArtifactsBecomeOneGroupedNativeCapsule()
    {
        const string answer = "Claim citeturn3search1turn7search1";
        var sources = new[]
        {
            CitationPolicy.Create("openai", "url", "First", "https://first.example/source",
                providerSourceId: "turn3search1")!,
            CitationPolicy.Create("openai", "url", "Second", "https://second.example/source",
                providerSourceId: "turn7search1")!
        };
        var projection = CitationMarkdownProjectionRules.ProjectCitationMarkdown(answer, sources);
        var marker = Assert.Single(projection.Markers);
        var streaming = CitationMarkdownProjectionRules.Project(answer, sources, isStreaming: true)!;
        Assert.Equal("Claim " + marker.Token, projection.Markdown);
        Assert.Equal(sources.Select(source => source.SourceId), marker.Sources.Select(source => source.SourceId));
        Assert.Equal(1, marker.AdditionalCount);
        Assert.Equal("Claim ", streaming.Markdown);
        Assert.Empty(streaming.Markers);
    }

    [Fact]
    public void PlainProviderArtifactsAreWithheldWhilePartialAndStrippedWhenUnmatchedAtTerminal()
    {
        var streaming = CitationMarkdownProjectionRules.Project("Claim citeturn3sear", [], isStreaming: true)!;
        var terminalPartial = CitationMarkdownProjectionRules.Project("Claim citeturn3sear", [], isStreaming: false)!;
        var terminalComplete = CitationMarkdownProjectionRules.Project("Claim citeturn9search9", [], isStreaming: false)!;
        Assert.Equal("Claim ", streaming.Markdown);
        Assert.Equal("Claim ", terminalPartial.Markdown);
        Assert.Equal("Claim ", terminalComplete.Markdown);
    }

    private static string Map(WebTextData data) =>
        string.Join(",", data.SourceMap.Select(pair => "[" + string.Join(" ", pair) + "]"));

    [Fact]
    public void EscapedDollarKeepsTheIdentityMap()
    {
        var text = "pay \\$5 now".ToWebText(true);
        Assert.Equal("pay \\$5 now", text.Markdown);
        Assert.Equal("", Map(text));
        Assert.Empty(text.Math);
    }

    [Fact]
    public void BareDollarEscapeMapsBothInsertedGlyphsOntoTheOriginalDollar()
    {
        var text = "cost $5 total".ToWebText(true);
        Assert.Equal("cost \\$5 total", text.Markdown);
        Assert.Equal("[6 5]", Map(text));
        Assert.Empty(text.Math);
    }

    [Fact]
    public void ProtectedCodeKeepsDollarTextAndSplitsOnlyRealMath()
    {
        var text = "use `$x$` and $y^2$ ok".ToWebText(true);
        Assert.Equal("use `$x$` and" + WebTextMapping.MathOpen + "0" + WebTextMapping.MathClose + "ok", text.Markdown);
        var math = Assert.Single(text.Math);
        Assert.Equal("y^2", math.Tex);
        Assert.False(math.Display);
        Assert.Equal("[14 13],[15 13],[16 20]", Map(text));
    }

    [Fact]
    public void InlineWhitespaceAbsorptionIsPartOfTheFormulaSource()
    {
        var text = "x \\(a^2\\) y".ToWebText(true);
        Assert.Equal("x" + WebTextMapping.MathOpen + "0" + WebTextMapping.MathClose + "y", text.Markdown);
        Assert.Equal("a^2", Assert.Single(text.Math).Tex);
        Assert.Equal("[2 1],[3 1],[4 10]", Map(text));
    }

    [Fact]
    public void ForeignPrivateUseCharactersBecomeReplacementGlyphs()
    {
        var text = ("a" + WebTextMapping.MathOpen + "b" + WebTextMapping.MathClose + "c").ToWebText(false);
        Assert.Equal("a\uFFFDb\uFFFDc", text.Markdown);
        Assert.Equal("", Map(text));
        Assert.Empty(text.Math);
    }
}
