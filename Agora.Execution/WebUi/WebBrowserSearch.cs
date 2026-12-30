using Agora.Storage;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Agora.Execution;

internal static class WebBrowserSearch
{
    // Android WebUiSync.kt search: one bounded message scan, newest conversations first.
    private const int SearchMessageLimit = 20;
    private const int SearchSnippetRadius = 20;

    private static readonly MarkdownPipeline SearchPipeline = new MarkdownPipelineBuilder()
        .UseAutoLinks().UsePipeTables().UseEmphasisExtras().UseTaskLists().Build();

    internal static List<object> Search(IEnumerable<SelectedTextRow> rows, string query, string? chat, CancellationToken token)
    {
        List<object> results = [];
        if (query.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(query)) return results;
        string? id = null;
        string title = "";
        List<object> snippets = [];
        int matched = 0;
        void FinishChat()
        {
            if (chat == null && id != null && (snippets.Count > 0 || title.Contains(query, StringComparison.OrdinalIgnoreCase)))
                results.Add(new { id, title, score = 0, snippets });
        }
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.MessageId == null)
            {
                FinishChat();
                if (results.Count >= 100) return results;
                id = row.ChatId;
                title = row.Title;
                snippets = [];
                continue;
            }
            if (chat == null)
            {
                if (snippets.Count >= 2) continue;
                int index = row.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (index < 0) continue;
                int start = Math.Max(0, index - SearchSnippetRadius);
                int end = Math.Min(row.Text.Length, index + query.Length + SearchSnippetRadius);
                snippets.Add(new
                {
                    role = row.Role == 0 ? "USER" : "MODEL",
                    text = (start > 0 ? "…" : "") + row.Text[start..end] + (end < row.Text.Length ? "…" : "")
                });
                if (++matched >= SearchMessageLimit) { FinishChat(); return results; }
                continue;
            }
            int occurrence = 0;
            foreach (var (start, endExclusive) in ConversationSearchRanges(row.Text, query, row.Role == 0))
                results.Add(new { row.MessageId, start, endExclusive, occurrence = occurrence++,
                    key = row.MessageId + ":" + start + ":" + endExclusive });
        }
        FinishChat();
        return results;
    }

    // Android ui/chat/ConversationSearch.kt conversationSearchMatchRanges: markdown rendering
    // inserts a few protective characters without changing occurrence order, so the visible
    // prepared-source occurrences pair back to persisted-source ranges by position. Matches
    // inside a hidden link destination, reference definition, image or fence language drop out.
    private static List<(int Start, int EndExclusive)> ConversationSearchRanges(string text, string query, bool user)
    {
        var source = CaseInsensitiveRanges(text, query);
        if (user || source.Count == 0) return source;
        string prepared = LatexText.EscapeDollarForMarkdown(text);
        var preparedMatches = CaseInsensitiveRanges(prepared, query);
        if (preparedMatches.Count == 0) return [];
        var hidden = HiddenMarkdownRanges(prepared);
        var ranges = new List<(int, int)>();
        for (int index = 0; index < preparedMatches.Count; index++)
        {
            var match = preparedMatches[index];
            bool visible = !hidden.Any(range => match.Start >= range.Start && match.EndExclusive <= range.EndExclusive);
            if (visible && index < source.Count) ranges.Add(source[index]);
        }
        return ranges;
    }

    // Android ConversationSearch.caseInsensitiveMatchRanges: non-overlapping, advancing past
    // each match by the query length.
    private static List<(int Start, int EndExclusive)> CaseInsensitiveRanges(string text, string query)
    {
        var ranges = new List<(int, int)>();
        int from = 0;
        while (from <= text.Length - query.Length)
        {
            int index = text.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;
            ranges.Add((index, index + query.Length));
            from = index + query.Length;
        }
        return ranges;
    }

    // Android ConversationSearch.visibleMarkdownMatchRanges: the IntelliJ parser marks a link
    // destination, a link definition, an image and a fence language as hidden markdown.
    private static List<(int Start, int EndExclusive)> HiddenMarkdownRanges(string content)
    {
        try
        {
            var ranges = new List<(int, int)>();
            void Add(int start, int endExclusive)
            {
                if (endExclusive > start && start >= 0 && endExclusive <= content.Length) ranges.Add((start, endExclusive));
            }
            foreach (var node in Markdown.Parse(content, SearchPipeline).Descendants())
            {
                switch (node)
                {
                    case LinkInline { IsImage: true } image:
                        Add(image.Span.Start, image.Span.End + 1);
                        break;
                    case LinkInline link when !link.IsAutoLink && link.Reference is null:
                        Add(link.UrlSpan.Start, link.UrlSpan.End + 1);
                        break;
                    case LinkReferenceDefinition definition:
                        Add(definition.Span.Start, definition.Span.End + 1);
                        break;
                    case FencedCodeBlock fence:
                        AddFenceLanguage(content, fence, Add);
                        break;
                }
            }
            return ranges;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static void AddFenceLanguage(string content, FencedCodeBlock fence, Action<int, int> add)
    {
        int lineStart = fence.Span.Start;
        int lineEnd = content.IndexOf('\n', lineStart);
        if (lineEnd < 0) lineEnd = content.Length;
        int index = lineStart;
        while (index < lineEnd && content[index] is ' ' or '\t' or '>') index++;
        while (index < lineEnd && content[index] is '`' or '~') index++;
        int start = index;
        while (start < lineEnd && char.IsWhiteSpace(content[start])) start++;
        int end = lineEnd;
        while (end > start && char.IsWhiteSpace(content[end - 1])) end--;
        add(start, end);
    }
}
