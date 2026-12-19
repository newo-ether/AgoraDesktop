using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Agora.Execution;

public sealed record CitationInlineMarker(
    char Token,
    string InlineId,
    int Number,
    string Label,
    IReadOnlyList<CitationRecord> Sources)
{
    public CitationRecord Source => Sources[0];
    public int AdditionalCount => Math.Max(Sources.Count - 1, 0);
    public string DisplayLabel => AdditionalCount > 0 ? $"{Label} +{AdditionalCount}" : Label;
}

public sealed record CitationMarkdownProjection(
    string Markdown,
    IReadOnlyList<CitationInlineMarker> Markers,
    IReadOnlyList<int> SourcePositions);

internal sealed record CitationMarkdownLinkWrapper(int StartIndex, int EndIndex, string SafeUrl);

// Android core/presentation CitationMarkdownProjection.kt and CitationMarkdownLinkWrappers.kt.
public static class CitationMarkdownProjectionRules
{
    private const char CitationTokenStart = '\uE300';
    private const char CitationTokenEnd = '\uF8FF';
    private const int StreamingCitationWrapperMaxLength = 4_096;
    private const int StreamingCitationLabelMaxLength = 256;

    private static readonly Regex PlainCitationArtifact = new("cite(?:turn\\d+[a-z]+\\d+)+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PlainCitationSourceId = new("turn\\d+[a-z]+\\d+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrailingPlainCitationArtifact = new(
        "cite(?:turn\\d+[a-z]+\\d+)*(?:turn(?:\\d+(?:[a-z]+\\d*)?)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAutoLinks().UsePipeTables().UseEmphasisExtras().UseTaskLists().Build();

    private sealed record SourceRange(int Start, int EndExclusive);
    private sealed record CitationProjectionCandidate(
        int SourceIndex,
        CitationRecord Source,
        int StartIndex,
        int EndIndex,
        bool ReplacesPresentation);
    private sealed record CitationProjectionEdit(int StartIndex, int EndIndex, string Replacement);

    public static string CitationInlineLabel(CitationRecord source)
    {
        string? safeUrl = CitationPolicy.SafeHttpUrl(source.Url);
        if (safeUrl != null && Uri.TryCreate(safeUrl, UriKind.Absolute, out var uri))
        {
            string host = uri.Host.StartsWith("www.", StringComparison.Ordinal) ? uri.Host[4..] : uri.Host;
            if (host.Length > 0) return host;
        }
        if (!string.IsNullOrWhiteSpace(source.FileName)) return source.FileName;
        return source.Title;
    }

    public static CitationMarkdownProjection ProjectCitationMarkdown(
        string answerText,
        IReadOnlyList<CitationRecord> citations,
        bool includeSourcePositions = false)
    {
        var normalized = CitationPolicy.Deduplicate(citations, answerText);
        var originalPositions = includeSourcePositions ? Enumerable.Range(0, answerText.Length).ToList() : new List<int>();
        if (answerText.Length == 0) return new CitationMarkdownProjection(answerText, [], originalPositions);
        var unsupported = new Lazy<List<SourceRange>>(() => UnsupportedMarkdownRanges(answerText));
        var citationWrappers = ParenthesizedCitationLinkWrappers(answerText);
        var candidates = new List<CitationProjectionCandidate>();
        for (int sourceIndex = 0; sourceIndex < normalized.Count; sourceIndex++)
        {
            var source = normalized[sourceIndex];
            string? safeSourceUrl = CitationPolicy.SafeHttpUrl(source.Url);
            var matchingWrappers = safeSourceUrl == null
                ? new List<CitationMarkdownLinkWrapper>()
                : citationWrappers.Where(wrapper => wrapper.SafeUrl == safeSourceUrl).ToList();
            var anchoredWrappers = matchingWrappers.Where(wrapper => source.AnchorsOrEmpty.Any(anchor =>
                anchor.StartIndex < wrapper.EndIndex && anchor.EndIndex > wrapper.StartIndex)).ToList();
            var wrapperSelection = anchoredWrappers.Count > 0
                ? anchoredWrappers
                : matchingWrappers.Count == 1 ? matchingWrappers : [];
            var wrapperCandidates = wrapperSelection.Select(wrapper => new CitationProjectionCandidate(
                sourceIndex, source, wrapper.StartIndex, wrapper.EndIndex, true)).ToList();
            var anchored = new List<CitationProjectionCandidate>();
            foreach (var anchor in source.AnchorsOrEmpty)
            {
                bool exact = anchor.StartIndex >= 0 && anchor.EndIndex <= answerText.Length &&
                    anchor.EndIndex > anchor.StartIndex &&
                    answerText[anchor.StartIndex..anchor.EndIndex] == anchor.CitedText;
                if (!exact) continue;
                if (matchingWrappers.Any(wrapper =>
                    anchor.StartIndex < wrapper.EndIndex && anchor.EndIndex > wrapper.StartIndex)) continue;
                if (unsupported.Value.Any(range =>
                    anchor.StartIndex < range.EndExclusive && anchor.EndIndex > range.Start)) continue;
                anchored.Add(new CitationProjectionCandidate(sourceIndex, source, anchor.StartIndex, anchor.EndIndex, false));
            }
            var structuredCandidates = wrapperCandidates.Concat(anchored).ToList();
            string? providerSourceId = source.ProviderSourceId;
            if (providerSourceId != null)
            {
                foreach (Match artifact in PlainCitationArtifact.Matches(answerText))
                {
                    if (!PlainCitationSourceId.Matches(artifact.Value).Any(match =>
                        string.Equals(match.Value, providerSourceId, StringComparison.OrdinalIgnoreCase))) continue;
                    structuredCandidates.Add(new CitationProjectionCandidate(sourceIndex, source,
                        artifact.Index, artifact.Index + artifact.Length, true));
                }
            }
            candidates.AddRange(structuredCandidates);
        }
        candidates = candidates
            .GroupBy(candidate => (candidate.Source.SourceId, candidate.StartIndex, candidate.EndIndex,
                candidate.ReplacesPresentation))
            .Select(group => group.First())
            .ToList();
        var replacementCandidates = candidates.Where(candidate => candidate.ReplacesPresentation).ToList();
        var acceptedReplacements = replacementCandidates.Where(candidate => replacementCandidates.All(other =>
            ReferenceEquals(other, candidate) ||
            (other.StartIndex == candidate.StartIndex && other.EndIndex == candidate.EndIndex) ||
            !(candidate.StartIndex < other.EndIndex && candidate.EndIndex > other.StartIndex))).ToList();
        var acceptedInsertions = candidates.Where(candidate => !candidate.ReplacesPresentation)
            .Where(candidate => !acceptedReplacements.Any(replacement =>
                candidate.EndIndex >= replacement.StartIndex && candidate.EndIndex < replacement.EndIndex))
            .ToList();
        var placements = acceptedReplacements.Concat(acceptedInsertions)
            .OrderBy(candidate => candidate.SourceIndex)
            .ThenBy(candidate => candidate.StartIndex)
            .ToList();
        if (placements.Count == 0)
            return new CitationMarkdownProjection(answerText, [], originalPositions);

        var usedTokens = new HashSet<char>(answerText);
        int nextToken = CitationTokenStart;
        char? AllocateToken()
        {
            while (nextToken <= CitationTokenEnd)
            {
                char candidate = (char)nextToken;
                nextToken++;
                if (usedTokens.Add(candidate)) return candidate;
            }
            return null;
        }

        var markerBySource = new Dictionary<string, CitationInlineMarker>(StringComparer.Ordinal);
        var markerOrder = new List<string>();
        foreach (var placement in placements)
        {
            if (markerBySource.ContainsKey(placement.Source.SourceId)) continue;
            if (AllocateToken() is not { } token) continue;
            markerBySource[placement.Source.SourceId] = new CitationInlineMarker(
                token,
                "citation-inline:" + placement.Source.SourceId,
                placement.SourceIndex + 1,
                CitationInlineLabel(placement.Source),
                [placement.Source]);
            markerOrder.Add(placement.Source.SourceId);
        }
        var usablePlacements = placements.Where(placement => markerBySource.ContainsKey(placement.Source.SourceId)).ToList();
        if (usablePlacements.Count == 0)
            return new CitationMarkdownProjection(answerText, [], originalPositions);

        var edits = usablePlacements
            .GroupBy(placement => placement.ReplacesPresentation
                ? (placement.StartIndex, placement.EndIndex)
                : (placement.EndIndex, placement.EndIndex))
            .Select(group => new CitationProjectionEdit(group.Key.Item1, group.Key.Item2,
                string.Concat(group.Select(placement => markerBySource[placement.Source.SourceId].Token))))
            .OrderByDescending(edit => edit.StartIndex)
            .ThenByDescending(edit => edit.EndIndex)
            .ToList();
        var projected = new StringBuilder(answerText);
        var projectedPositions = includeSourcePositions ? originalPositions.ToList() : null;
        foreach (var edit in edits)
        {
            if (edit.StartIndex == edit.EndIndex) projected.Insert(edit.StartIndex, edit.Replacement);
            else projected.Remove(edit.StartIndex, edit.EndIndex - edit.StartIndex).Insert(edit.StartIndex, edit.Replacement);
            if (projectedPositions != null)
            {
                projectedPositions.RemoveRange(edit.StartIndex, edit.EndIndex - edit.StartIndex);
                projectedPositions.InsertRange(edit.StartIndex, Enumerable.Repeat(edit.StartIndex, edit.Replacement.Length));
            }
        }

        var markerByToken = markerOrder.ToDictionary(id => markerBySource[id].Token, id => markerBySource[id]);
        var visibleMarkers = new Dictionary<string, CitationInlineMarker>(StringComparer.Ordinal);
        var visibleOrder = new List<string>();
        var collapsed = new StringBuilder(projected.Length);
        var collapsedPositions = includeSourcePositions ? new List<int>() : null;
        int projectedIndex = 0;
        while (projectedIndex < projected.Length)
        {
            int markerPosition = projectedPositions != null ? projectedPositions[projectedIndex] : 0;
            if (!markerByToken.TryGetValue(projected[projectedIndex], out var firstMarker))
            {
                collapsed.Append(projected[projectedIndex]);
                collapsedPositions?.Add(markerPosition);
                projectedIndex++;
                continue;
            }
            var adjacentMarkers = new List<CitationInlineMarker>();
            while (projectedIndex < projected.Length &&
                markerByToken.TryGetValue(projected[projectedIndex], out var marker))
            {
                adjacentMarkers.Add(marker);
                projectedIndex++;
            }
            var groupedSources = adjacentMarkers
                .SelectMany(marker => marker.Sources)
                .GroupBy(record => record.SourceId, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            string key = string.Join("|", groupedSources.Select(record => record.SourceId));
            if (!visibleMarkers.TryGetValue(key, out var visible))
            {
                if (groupedSources.Count == 1)
                    visible = markerBySource[groupedSources[0].SourceId];
                else
                {
                    var primary = adjacentMarkers[0];
                    visible = new CitationInlineMarker(
                        AllocateToken() ?? primary.Token,
                        "citation-inline-group:" + key,
                        primary.Number,
                        primary.Label,
                        groupedSources);
                }
                visibleMarkers[key] = visible;
                visibleOrder.Add(key);
            }
            collapsed.Append(visible.Token);
            collapsedPositions?.Add(markerPosition);
        }
        return new CitationMarkdownProjection(
            collapsed.ToString(),
            visibleOrder.Select(key => visibleMarkers[key]).ToList(),
            collapsedPositions ?? []);
    }

    private static int BoundedTrailingCitationWrapperStart(string answerText)
    {
        int lowerBound = Math.Max(answerText.Length - StreamingCitationWrapperMaxLength, 0);
        int index = answerText.Length - 2;
        while (index >= lowerBound)
        {
            if (answerText[index] == '(' && answerText[index + 1] == '[') return index;
            index--;
        }
        return -1;
    }

    public static string WithholdTrailingCitationWrapper(string answerText)
    {
        if (answerText.EndsWith('(')) return answerText[..^1];
        int start = BoundedTrailingCitationWrapperStart(answerText);
        if (start < 0 || answerText.Length - start > StreamingCitationWrapperMaxLength) return answerText;
        string suffix = answerText[start..];
        if (suffix.Contains('\n') || suffix.Contains('\r')) return answerText;

        int targetStart = suffix.IndexOf("](", 2, StringComparison.Ordinal);
        if (targetStart < 0)
        {
            string partialLabel = suffix[2..];
            return partialLabel.Length <= StreamingCitationLabelMaxLength &&
                partialLabel.All(character => character != ']' && character != ')')
                ? answerText[..start]
                : answerText;
        }
        string label = suffix[2..targetStart];
        if (string.IsNullOrWhiteSpace(label) || label.Length > StreamingCitationLabelMaxLength) return answerText;

        string targetAndClose = suffix[(targetStart + 2)..];
        int closeStart = targetAndClose.IndexOf("))", StringComparison.Ordinal);
        if (closeStart >= 0)
        {
            if (closeStart != targetAndClose.Length - 2) return answerText;
            string target = targetAndClose[..closeStart];
            return !string.IsNullOrWhiteSpace(target) && !target.Any(char.IsWhiteSpace) &&
                CitationPolicy.SafeHttpUrl(target) != null
                ? answerText[..start]
                : answerText;
        }

        if (targetAndClose.Length > StreamingCitationWrapperMaxLength || targetAndClose.Any(char.IsWhiteSpace))
            return answerText;
        string lowerTarget = targetAndClose.ToLowerInvariant();
        bool possibleHttpTarget =
            "https://".StartsWith(lowerTarget, StringComparison.Ordinal) ||
            "http://".StartsWith(lowerTarget, StringComparison.Ordinal) ||
            lowerTarget.StartsWith("https://", StringComparison.Ordinal) ||
            lowerTarget.StartsWith("http://", StringComparison.Ordinal);
        return possibleHttpTarget ? answerText[..start] : answerText;
    }

    public static CitationMarkdownProjection? Project(
        string answerText,
        IReadOnlyList<CitationRecord> citations,
        bool isStreaming,
        bool includeSourcePositions = false)
    {
        if (answerText.Length == 0) return null;
        CitationMarkdownProjection projection;
        if (isStreaming)
        {
            string markdown = WithholdTrailingCitationWrapper(answerText);
            var partial = TrailingPlainCitationArtifact.Match(markdown);
            string visible = partial.Success ? markdown[..partial.Index] : markdown;
            projection = new CitationMarkdownProjection(visible, [],
                includeSourcePositions ? Enumerable.Range(0, visible.Length).ToList() : []);
        }
        else projection = ProjectCitationMarkdown(answerText, citations, includeSourcePositions);
        var positions = includeSourcePositions ? projection.SourcePositions.ToList() : null;
        return projection with
        {
            Markdown = CitationPolicy.StripPrivateMarkers(projection.Markdown, positions),
            SourcePositions = positions ?? []
        };
    }

    public static List<CitationRecord> CitationRecordsForAnswerSlice(
        IReadOnlyList<CitationRecord> citations,
        int sliceStart,
        string sliceText)
    {
        int sliceEnd = sliceStart + sliceText.Length;
        return citations.Select(source =>
        {
            var anchors = source.AnchorsOrEmpty
                .Where(anchor => anchor.StartIndex >= sliceStart && anchor.EndIndex <= sliceEnd)
                .Select(anchor => anchor with
                {
                    StartIndex = anchor.StartIndex - sliceStart,
                    EndIndex = anchor.EndIndex - sliceStart
                })
                .ToArray();
            return source with { Anchors = anchors };
        }).ToList();
    }

    private static List<SourceRange> UnsupportedMarkdownRanges(string content)
    {
        try
        {
            var document = Markdown.Parse(content, Pipeline);
            var ranges = new List<SourceRange>();
            foreach (var node in document.Descendants())
            {
                if (node is not (CodeInline or CodeBlock or HtmlBlock or HtmlInline or LinkInline or AutolinkInline
                    or LinkReferenceDefinition or LinkReferenceDefinitionGroup)) continue;
                int start = node.Span.Start, endExclusive = node.Span.End + 1;
                if (endExclusive > start) ranges.Add(new SourceRange(start, endExclusive));
            }
            return ranges;
        }
        catch (Exception)
        {
            return [new SourceRange(0, content.Length)];
        }
    }

    private static List<CitationMarkdownLinkWrapper> ParenthesizedCitationLinkWrappers(string markdown)
    {
        try
        {
            var document = Markdown.Parse(markdown, Pipeline);
            var wrappers = new List<CitationMarkdownLinkWrapper>();
            foreach (var node in document.Descendants())
            {
                if (node is not LinkInline link || link.IsImage || link.IsAutoLink || link.Reference != null) continue;
                int wrapperStart = link.Span.Start - 1;
                int wrapperEnd = link.Span.End + 2;
                if (wrapperStart < 0 || wrapperEnd > markdown.Length) continue;
                if (markdown[wrapperStart] != '(' || markdown[wrapperEnd - 1] != ')') continue;
                var span = link.UrlSpan;
                if (span.Start < 0 || span.End < span.Start || span.End >= markdown.Length) continue;
                string destination = markdown.Substring(span.Start, span.End - span.Start + 1);
                if (CitationPolicy.SafeHttpUrl(destination) is { } safeUrl)
                    wrappers.Add(new CitationMarkdownLinkWrapper(wrapperStart, wrapperEnd, safeUrl));
            }
            return wrappers;
        }
        catch (Exception)
        {
            return [];
        }
    }
}
