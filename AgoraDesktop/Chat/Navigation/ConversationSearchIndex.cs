using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Agora.Execution;
using Agora.Storage;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

public static class ConversationSearchIndex
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePreciseSourceLocation().UsePipeTables().Build();

    public static IReadOnlyList<TextSearchMatch> Find(DurableGraphSnapshot graph, string query) =>
        string.IsNullOrWhiteSpace(query) ? [] :
        ThreadSearchResults.Build(DesktopRuntime.SelectedMessages(graph), query, null, CancellationToken.None).Matches;

    internal static IReadOnlyList<TextSearchMatch> FindInRow(StoredMessage row, string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query)) return [];
        if (row.Role is not (StoredMessageRole.User or StoredMessageRole.Model) ||
            row.Id.StartsWith("compact_", StringComparison.Ordinal) || row.Id.StartsWith("tool_", StringComparison.Ordinal) ||
            row.Id.StartsWith("result_", StringComparison.Ordinal) ||
            row.Payload.Element.TryGetProperty("segments", out var segments) && row.Role == StoredMessageRole.User &&
            segments.EnumerateArray().Any(segment => segment.TryGetProperty("toolResult", out _))) return [];
        string source;
        var hidden = new List<(int Start, int End)>();
        if (row.Role == StoredMessageRole.Model)
        {
            // Payload.text can contain a different projection (e.g. after
            // multiple tool rounds). Index exactly the rendered answers.
            source = AnswerSource(row);
            var document = Markdown.Parse(source, Pipeline);
            Visit(document, source, hidden, token);
            var citations = CitationSegments.Read(row.Payload.Element).ToArray();
            if (citations.Length > 0)
                foreach (var run in MarkdownView.CitationRuns(document, source, citations, 0))
                    if (run.Start < run.End) hidden.Add((run.Start, run.End));
        }
        else source = row.Payload.Element.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "";
        var result = new List<TextSearchMatch>();
        int from = 0;
        while (from <= source.Length - query.Length)
        {
            token.ThrowIfCancellationRequested();
            int index = source.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;
            if (!hidden.Any(range => index >= range.Start && index + query.Length <= range.End))
                result.Add(new TextSearchMatch(row.Id, index, index + query.Length));
            from = index + query.Length;
        }
        return result;
    }

    internal static string AnswerSource(StoredMessage row) => string.Concat(ToolCards.Parts(row)
        .Where(ToolCards.IsVisibleAnswer).Select(part => part.GetProperty("content").GetString()));

    private static void Visit(MarkdownObject node, string source, List<(int Start, int End)> hidden, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (node is LinkInline link)
        {
            if (link.IsImage) { hidden.Add((link.Span.Start, link.Span.End + 1)); return; }
            if (link.UrlSpan.Start >= 0) hidden.Add((link.UrlSpan.Start, link.UrlSpan.End + 1));
            if (link.TitleSpan.Start >= 0) hidden.Add((link.TitleSpan.Start, link.TitleSpan.End + 1));
        }
        if (node is LinkReferenceDefinitionGroup) { hidden.Add((node.Span.Start, node.Span.End + 1)); return; }
        if (node is FencedCodeBlock)
        {
            int end = source.IndexOf('\n', node.Span.Start);
            hidden.Add((node.Span.Start, end < 0 ? source.Length : end));
        }
        if (node is ContainerBlock block) foreach (var child in block) Visit(child, source, hidden, token);
        if (node is LeafBlock { Inline: { } content }) Visit(content, source, hidden, token);
        if (node is ContainerInline inline) foreach (var child in inline) Visit(child, source, hidden, token);
    }
}
