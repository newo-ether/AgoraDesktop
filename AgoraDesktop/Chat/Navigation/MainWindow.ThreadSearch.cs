using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private ThreadSearchSession? _threadSearch;
    private TopBarTransition? _topBarTransition;

    private void OpenThreadSearch()
    {
        if (_path == null || _windowClosed || _closingRuntime || ConversationSwitching || _threadSearch != null) return;
        _viewport.CancelPaging();
        _threadSearch = new ThreadSearchSession(_path, NearestThreadMatch);
        _threadSearch.Dismissed += DismissThreadSearch;
        _threadSearch.SelectionChanged += ThreadSelectionChanged;
        var search = _threadSearch.Bar;
        foreach (var markdown in _mounted.Bodies.Values) markdown.HtmlSearchActive = true;
        _topBarTransition!.Change(true, ReducedMotion, () =>
        {
            Grid.SetColumnSpan(search, 3); TopBar.Children.Add(search);
            foreach (var child in TopBar.Children.Where(child => !ReferenceEquals(child, search))) child.IsVisible = false;
        });
    }

    private void DismissThreadSearch()
    {
        if (_threadSearch is not { } session) return;
        var search = session.Bar;
        _threadSearch = null;
        session.Dispose();
        _messageScrollMotion?.Release();
        _viewport.RememberReadingAnchor();
        _viewport.QueueMessageWindow();
        foreach (var markdown in _mounted.Bodies.Values) markdown.HtmlSearchActive = false;
        PaintThreadMatches(null);
        _topBarTransition!.Change(false, ReducedMotion, () =>
        {
            TopBar.Children.Remove(search);
            foreach (var child in TopBar.Children) child.IsVisible = true;
        });
        MoreButton.Focus();
    }

    private void RefreshThreadSearch()
    {
        if (_threadSearch == null) return;
        _threadSearch.Refresh(_path);
        if (_threadSearch != null) PaintThreadSearch();
    }

    private int NearestThreadMatch(ThreadSearchResults results)
    {
        double top = 60, bottom = ComposerHost.TranslatePoint(default, MessageScroll)?.Y ?? MessageScroll.Bounds.Height;
        double center = (top + bottom) / 2;
        double best = double.PositiveInfinity;
        int index = -1;
        foreach (var id in _mounted.Rows.Keys)
        {
            int cursor = results.FirstIndex(id);
            foreach (var match in results.ForRow(id))
            {
                if (ThreadMatchBounds(match, true) is { } bounds && bounds.Bottom > top && bounds.Top < bottom)
                {
                    double delta = Math.Abs(bounds.Center.Y - center);
                    if (delta < best || delta == best && cursor < index)
                    {
                        best = delta;
                        index = cursor;
                    }
                }
                cursor++;
            }
        }
        if (index >= 0) return index;
        // Logical distance remains meaningful across unloaded gaps and page boundaries.
        var nearest = MessageColumn.Children.OfType<MessageEntrance>()
            .MinBy(row => Math.Abs((row.TranslatePoint(default, MessageScroll)?.Y ?? 0) + row.Bounds.Height / 2 - center));
        return nearest?.Tag is string rowId ? results.NearestRow(rowId) : 0;
    }

    private void ThreadSelectionChanged(TextSearchMatch? match, TimeSpan delay)
    {
        if (_threadSearch == null || _closingRuntime || _windowClosed) return;
        PaintThreadSearch();
        if (match == null)
        {
            if (_threadSearch?.Filtering == true) _viewport.CancelPaging();
            _messageScrollMotion?.Release();
            return;
        }
        bool Current() => ReferenceEquals(_threadSearch?.Active, match) && !ConversationSwitching && !_closingRuntime && !_windowClosed;
        if (!Current()) return;
        _viewport.SeekMatch(match.MessageId);
        if (!Current()) return;
        _messageScrollMotion?.SeekSearch(() =>
        {
            if (!Current()) return null;
            var measured = ThreadMatchBounds(match, true);
            var bounds = measured ?? ThreadMatchBounds(match, false);
            if (bounds is null) return null;
            double bottom = ComposerHost.TranslatePoint(default, MessageScroll)?.Y ?? MessageScroll.Bounds.Height;
            return (bounds.Value.Center.Y - (60 + bottom) / 2, measured is not null);
        }, delay);
    }

    private IEnumerable<(SearchableTextBlock Text, int Offset)> SearchTextParts(string rowId)
    {
        if (!_mounted.Rows.TryGetValue(rowId, out var cached) || cached.Row.Id.StartsWith("compact_", StringComparison.Ordinal)) yield break;
        if (cached.Row.Role == StoredMessageRole.User)
        {
            foreach (var text in cached.Control.GetVisualDescendants().OfType<SearchableTextBlock>().Where(text => text.Name == "SearchableUserBody"))
                yield return (text, text.FindAncestorOfType<UserDisclosure>()?.SourceOffset ?? 0);
            yield break;
        }
        int offset = 0;
        foreach (var pair in _mounted.Bodies.Where(pair => pair.Key.Row == rowId && cached.Control.IsVisualAncestorOf(pair.Value)).OrderBy(pair => pair.Key.Segment))
        {
            foreach (var text in pair.Value.GetVisualDescendants().OfType<SearchableTextBlock>()) yield return (text, offset);
            offset += pair.Value.Source.Length;
        }
    }

    private Rect? ThreadMatchBounds(TextSearchMatch match, bool precise)
    {
        Rect? bounds = null;
        if (precise)
        {
            foreach (var (text, offset) in SearchTextParts(match.MessageId))
                foreach (var rect in text.MatchRects(match, offset))
                    if (text.TranslatePoint(rect.Position, MessageScroll) is { } point)
                    {
                        var translated = new Rect(point, rect.Size);
                        bounds = bounds?.Union(translated) ?? translated;
                    }
        }
        else if (_mounted.Rows.TryGetValue(match.MessageId, out var row) && row.Control.TranslatePoint(default, MessageScroll) is { } point)
            bounds = new Rect(point, row.Control.Bounds.Size);
        return bounds;
    }

    private void PaintThreadSearch()
    {
        // Every Markdown block publication can reach this callback. Dismissal
        // restores the original inlines once, so idle frames have no work here.
        if (_threadSearch != null && !_closingRuntime && !_windowClosed) PaintThreadMatches(_threadSearch);
    }

    private void PaintThreadMatches(ThreadSearchSession? search)
    {
        var selected = search?.Active;
        bool filtering = search?.Filtering == true;
        foreach (var row in _mounted.Rows.Keys)
        {
            var active = selected?.MessageId == row ? selected.Key : null;
            var matches = search?.Matches(row) ?? [];
            foreach (var (text, offset) in SearchTextParts(row))
            {
                if (text.FindAncestorOfType<UserDisclosure>() is { } body)
                    body.Search(filtering, matches, active);
                else text.PaintSearch(matches, active, offset);
            }
        }
    }
}
