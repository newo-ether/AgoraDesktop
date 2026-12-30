using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public sealed record TextSearchMatch(string MessageId, int Start, int End)
{
    public string Key => $"{MessageId}:{Start}:{End}";
}

// Search changes only inline paint. Original nodes and native selection return unchanged on dismissal.
public sealed class SearchableTextBlock : SelectableTextBlock
{
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    private static readonly IBrush Highlight = new SolidColorBrush(Color.Parse("#ffd54f"));
    private static readonly IBrush ActiveHighlight = new SolidColorBrush(Color.Parse("#ffa000"));
    private static readonly IBrush HighlightInk = new SolidColorBrush(Color.Parse("#241a00"));
    private readonly List<(InlineCollection Parent, Run Original, Run[] Painted)> _painted = new();
    private int[]? _sourcePositions;
    private string _paintKey = "";
    private string? _plain;
    private bool _convertedPlain;
    private IReadOnlyList<(int Position, string Source)> _formulaSources = [];

    public bool UseMaxContentWidth { get; init; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        // Like width: max-content, a soft-wrapped line uses the full available
        // measure. Explicit line breaks alone should still hug their content.
        if (UseMaxContentWidth && double.IsFinite(availableSize.Width))
        {
            var lines = TextLayout.TextLines;
            for (int i = 0; i + 1 < lines.Count; i++)
                if (lines[i].NewLineLength == 0) return new Size(availableSize.Width, size.Height);
        }
        return size;
    }

    public SearchableTextBlock()
    {
        CopyingToClipboard += async (_, args) =>
        {
            if (this.FindAncestorOfType<MarkdownView>() is { } markdown && markdown.Selection.TryCopyCrossSelection())
            {
                args.Handled = true;
                return;
            }
            if (_formulaSources.Count == 0) return;
            args.Handled = true;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, SelectedSourceText());
        };
    }

    public void SetFormulaSources(IReadOnlyList<(int Position, string Source)> sources) => _formulaSources = sources;

    public string SelectedSourceText()
    {
        string selected = SelectedText;
        int start = Math.Min(SelectionStart, SelectionEnd);
        foreach (var formula in _formulaSources.OrderByDescending(item => item.Position))
        {
            int at = formula.Position - start;
            if (at >= 0 && at < selected.Length) selected = selected[..at] + formula.Source + selected[(at + 1)..];
        }
        return selected;
    }

    internal ReadOnlySpan<int> SourcePositions => _sourcePositions;
    public void SetSourcePositions(int[] positions) => _sourcePositions = positions;

    public IEnumerable<Rect> MatchRects(TextSearchMatch match, int sourceStart)
    {
        var positions = _sourcePositions ?? Enumerable.Range(0, Text?.Length ?? 0).ToArray();
        int start = -1;
        for (int index = 0; index <= positions.Length; index++)
        {
            bool inside = index < positions.Length && positions[index] >= 0 && positions[index] + sourceStart >= match.Start && positions[index] + sourceStart < match.End;
            if (inside && start < 0) start = index;
            if (!inside && start >= 0)
            {
                foreach (var rect in TextLayout.HitTestTextRange(start, index - start)) yield return rect;
                start = -1;
            }
        }
    }

    public void PaintSearch(IReadOnlyList<TextSearchMatch> matches, string? activeKey, int sourceStart = 0)
    {
        if (matches.Count == 0 && _painted.Count == 0 && !_convertedPlain)
        {
            _paintKey = "";
            return;
        }
        string key = sourceStart + ":" + activeKey + ":" + string.Join(",", matches.Select(match => match.Key));
        if (key == _paintKey) return;
        _paintKey = key;
        int selectionStart = SelectionStart, selectionEnd = SelectionEnd;
        foreach (var item in _painted)
        {
            int index = item.Parent.IndexOf(item.Painted[0]);
            foreach (var run in item.Painted) item.Parent.Remove(run);
            item.Parent.Insert(index, item.Original);
        }
        _painted.Clear();
        if (_convertedPlain)
        {
            Inlines = null; Text = _plain; _convertedPlain = false;
        }
        if (matches.Count > 0)
        {
            if (Inlines is null || Inlines.Count == 0)
            {
                _plain = Text ?? ""; Text = null;
                Inlines = new InlineCollection { new Run(_plain) }; _convertedPlain = true;
            }
            int position = 0;
            Paint(Inlines, matches, activeKey, sourceStart, ref position);
        }
        SelectionStart = selectionStart; SelectionEnd = selectionEnd;
        InvalidateVisual();
    }

    private void Paint(InlineCollection collection, IReadOnlyList<TextSearchMatch> matches, string? activeKey, int sourceStart, ref int position)
    {
        foreach (var inline in collection.ToArray())
        {
            if (inline is Span span) { Paint(span.Inlines, matches, activeKey, sourceStart, ref position); continue; }
            if (inline is not Run run) { if (inline is LineBreak or InlineUIContainer) position++; continue; }
            string value = run.Text ?? "";
            var groups = new List<Run>();
            int start = 0;
            string? last = null;
            for (int index = 0; index <= value.Length; index++)
            {
                int offset = position + index;
                int source = _sourcePositions is { } map ? offset < map.Length ? map[offset] : -1 : offset;
                string? matchKey = index < value.Length && source >= 0 ? matches.FirstOrDefault(match => source + sourceStart >= match.Start && source + sourceStart < match.End)?.Key : null;
                if (index > 0 && (matchKey != last || index == value.Length))
                {
                    var fragment = CopyRun(run, value[start..index]);
                    if (last is not null) { fragment.Background = last == activeKey ? ActiveHighlight : Highlight; fragment.Foreground = HighlightInk; }
                    groups.Add(fragment); start = index;
                }
                last = matchKey;
            }
            position += value.Length;
            if (!groups.Any(fragment => ReferenceEquals(fragment.Foreground, HighlightInk))) continue;
            int at = collection.IndexOf(run); collection.RemoveAt(at);
            foreach (var fragment in groups) collection.Insert(at++, fragment);
            _painted.Add((collection, run, groups.ToArray()));
        }
    }

    private static Run CopyRun(Run source, string text)
    {
        var run = new Run(text);
        Copy(TextElement.FontFamilyProperty); Copy(TextElement.FontSizeProperty); Copy(TextElement.FontWeightProperty);
        Copy(TextElement.FontStyleProperty); Copy(TextElement.FontStretchProperty); Copy(TextElement.ForegroundProperty);
        Copy(TextElement.BackgroundProperty); Copy(Inline.TextDecorationsProperty); Copy(Inline.BaselineAlignmentProperty);
        return run;
        void Copy<T>(StyledProperty<T> property) { if (source.IsSet(property)) run.SetValue(property, source.GetValue(property)); }
    }
}
