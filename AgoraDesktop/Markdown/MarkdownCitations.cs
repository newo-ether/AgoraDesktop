using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

internal sealed class MarkdownCitations(MarkdownView owner)
{
    internal sealed record CitationTag(string Text);
    private readonly Dictionary<int, CitationRecord[]> _afterClaim = new();
    private readonly Dictionary<int, CitationRecord[]> _wrappers = new();
    private readonly HashSet<int> _parentheses = new();
    private CitationRecord[] _sources = [];
    private int _sourceOffset;
    internal int Revision { get; private set; }
    internal bool WithholdWrapper { get; private set; }
    private string _citationKey = "";
    private Action<CitationRecord[]>? _openSources;

    internal bool SetCitations(CitationRecord[] sources, int offset, Action<CitationRecord[]> click, bool withholdWrapper = false)
    {
        _openSources = click;
        var key = sources.Length == 0 ? "" : offset + JsonSerializer.Serialize(sources, JsonSerializerOptions.Web);
        if (key == _citationKey && WithholdWrapper == withholdWrapper) return false;
        _sources = sources;
        WithholdWrapper = withholdWrapper;
        _sourceOffset = offset;
        _citationKey = key;
        Revision++;
        return true;
    }

    // Withhold only a possible final ([label](url)) during an active DeepSeek answer.
    // Source and search offsets always refer to the original message.
    internal static string StreamingPrefix(string text)
    {
        if (text.EndsWith('(')) return text[..^1];
        int start = text.LastIndexOf("([", StringComparison.Ordinal);
        if (start < 0 || text.Length - start > 4608) return text;
        var tail = text.AsSpan(start + 2);
        if (tail.IndexOfAny('\n', '\r') >= 0) return text;
        int label = tail.IndexOf(']');
        if (label < 0 || label == tail.Length - 1) return text[..start];
        tail = tail[(label + 1)..];
        if (!tail.StartsWith("(")) return text;
        int depth = 1;
        for (int i = 1; i < tail.Length; i++)
        {
            if (tail[i] == '(') depth++;
            if (tail[i] == ')' && --depth < 0)
                return i == tail.Length - 1 ? text[..start] : text;
            if (depth == 0 && tail[i] != ')') return text;
        }
        return text[..start];
    }

    internal bool TryGetWrapper(int start, out CitationRecord[] group) => _wrappers.TryGetValue(start, out group!);

    internal void PlanCitations(IEnumerable<Block> blocks, string text)
    {
        _wrappers.Clear(); _afterClaim.Clear(); _parentheses.Clear();
        if (_sources.Length == 0) return;
        var ordered = CitationRuns(blocks, text, _sources, _sourceOffset).OrderBy(r => r.Start).ThenBy(r => r.End).ToArray();
        foreach (var run in ordered)
            if (run.Start < run.End)
            {
                _parentheses.Add(run.Start); _parentheses.Add(run.End - 1);
                _wrappers[run.Start + 1] = [];
            }
        if (WithholdWrapper) return;
        for (int i = 0; i < ordered.Length;)
        {
            var first = ordered[i++];
            int end = first.End;
            var group = new HashSet<CitationRecord> { first.Source };
            while (i < ordered.Length && ordered[i].Start == end)
            {
                group.Add(ordered[i].Source);
                end = ordered[i++].End;
            }
            var sorted = _sources.Where(group.Contains).ToArray();
            if (first.Start == first.End) _afterClaim[first.Start] = sorted;
            else _wrappers[first.Start + 1] = sorted;
        }
    }

    internal static IEnumerable<(int Start, int End, CitationRecord Source)> CitationRuns(
        IEnumerable<Block> blocks, string text, CitationRecord[] sources, int offset)
    {
        var wrappers = blocks.SelectMany(b => b is LeafBlock leaf ? [leaf] : b.Descendants<LeafBlock>())
            .SelectMany(b => b.Inline?.Descendants<LinkInline>() ?? [])
            .Where(l => !l.IsImage && l.Span.Start > 0 && l.Span.End + 1 < text.Length &&
                text[l.Span.Start - 1] == '(' && text[l.Span.End + 1] == ')')
            .ToLookup(l => CitationPolicy.SafeHttpUrl(l.Url));
        foreach (var source in sources)
        {
            var links = wrappers[CitationPolicy.SafeHttpUrl(source.Url)].ToArray();
            var mapped = new HashSet<LinkInline>();
            foreach (var anchor in source.AnchorsOrEmpty)
            {
                int start = anchor.StartIndex - offset, end = anchor.EndIndex - offset;
                if (start < 0 || end > text.Length || !text.AsSpan(start, end - start).SequenceEqual(anchor.CitedText)) continue;
                var hits = links.Where(l => start < l.Span.End + 2 && end > l.Span.Start - 1).ToArray();
                if (hits.Length > 0) mapped.UnionWith(hits);
                else if (links.Length == 0) yield return (end, end, source);
            }
            if (mapped.Count == 0 && links.Length == 1) mapped.Add(links[0]);
            foreach (var link in mapped) yield return (link.Span.Start - 1, link.Span.End + 2, source);
        }
    }

    // Both the renderer and the selection/search map consume the same literal slices.
    internal IEnumerable<(string Text, int Start, CitationRecord[]? Chip)> LiteralParts(LiteralInline literal)
    {
        string value = literal.Content.ToString();
        int start = literal.Span.Start;
        if (_sources.Length == 0 || literal.Span.Length != value.Length ||
            start < 0 || start + value.Length > owner.Source.Length || !owner.Source.AsSpan(start, value.Length).SequenceEqual(value))
        {
            yield return (value, start, null);
            yield break;
        }
        for (var parent = literal.Parent; parent is not null; parent = parent.Parent)
            if (parent is LinkInline)
            {
                yield return (value, start, null);
                yield break;
            }
        int from = 0;
        for (int i = 0; i < value.Length; i++)
        {
            bool hidden = _parentheses.Contains(start + i);
            if (!_afterClaim.TryGetValue(start + i + 1, out var chip) && !hidden) continue;
            int to = hidden ? i : i + 1;
            if (to > from) yield return (value[from..to], start + from, null);
            if (chip is not null) yield return ("", -1, chip);
            from = i + 1;
        }
        if (from < value.Length) yield return (value[from..], start + from, null);
    }

    internal void InsertCitation(InlineCollection target, CitationRecord[] group, ref int position)
    {
        if (group.Length == 0) return;
        var first = group[0];
        string label = CitationMarkdownProjectionRules.CitationInlineLabel(first);
        string suffix = group.Length > 1 ? $" +{group.Length - 1}" : "";
        var labels = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        labels.Children.Add(new TextBlock { Text = label, MaxWidth = 84, TextTrimming = TextTrimming.CharacterEllipsis });
        if (group.Length > 1) labels.Children.Add(new TextBlock { Text = suffix.TrimStart() });
        foreach (TextBlock text in labels.Children)
        {
            text.FontSize = 11; text.LineHeight = 12; text.FontWeight = FontWeight.SemiBold;
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("CardInk"));
        }
        string context = $"{first.Title}, {label}";
        var button = CitationPresenter.SourceButton(group.Length > 1 ? UiText.Format("%1$d Sources, %2$s", group.Length, context) : context, labels);
        button.Name = "InlineCitation";
        button.Tag = new CitationTag($"[{label}{suffix}]");
        button.Height = 22; button.Padding = new Thickness(7, 0); button.Margin = new Thickness(2, 0);
        button.Click += (_, e) => { e.Handled = true; _openSources?.Invoke(group); };
        CitationPresenter.FadeSource(button);
        target.Add(new InlineUIContainer(button) { BaselineAlignment = BaselineAlignment.Center });
        position++;
    }
}
