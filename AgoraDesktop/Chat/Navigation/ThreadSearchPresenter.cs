using Agora.Execution;
using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class ThreadSearchPresenter(
    Grid TopBar, Control MoreButton, ChatComposer ComposerHost, ScrollViewer MessageScroll,
    TopBarTransition transition, MountedMessages mounted, MessageViewport viewport, MessageScrollController motion,
    Func<ChatPath?> path, Func<bool> closed, Func<bool> switching, Func<bool> reduced)
{
    private ThreadSearchSession? _threadSearch;
    internal bool IsOpen => _threadSearch != null;
    internal bool Filtering => _threadSearch?.Filtering == true;
    internal string? Target => _threadSearch?.Active?.MessageId;
    internal void Close() => _threadSearch?.Dispose();

    internal void Open()
    {
        var selected = path();
        if (selected == null || closed() || switching() || _threadSearch != null) return;
        viewport.CancelPaging();
        _threadSearch = new ThreadSearchSession(selected, NearestThreadMatch);
        _threadSearch.Dismissed += Dismiss;
        _threadSearch.SelectionChanged += ThreadSelectionChanged;
        var search = _threadSearch.Bar;
        foreach (var markdown in mounted.Bodies.Values) markdown.HtmlSearchActive = true;
        transition.Change(true, reduced(), () =>
        {
            Grid.SetColumnSpan(search, 3); TopBar.Children.Add(search);
            foreach (var child in TopBar.Children.Where(child => !ReferenceEquals(child, search))) child.IsVisible = false;
        });
    }

    internal void Dismiss()
    {
        if (_threadSearch is not { } session) return;
        var search = session.Bar;
        _threadSearch = null;
        session.Dispose();
        motion.Release();
        viewport.RememberReadingAnchor();
        viewport.QueueMessageWindow();
        foreach (var markdown in mounted.Bodies.Values) markdown.HtmlSearchActive = false;
        PaintThreadMatches(null);
        transition.Change(false, reduced(), () =>
        {
            TopBar.Children.Remove(search);
            foreach (var child in TopBar.Children) child.IsVisible = true;
        });
        MoreButton.Focus();
    }

    internal void Refresh()
    {
        if (_threadSearch == null) return;
        _threadSearch.Refresh(path());
        if (_threadSearch != null) Paint();
    }

    private int NearestThreadMatch(ThreadSearchResults results)
    {
        double top = 60, bottom = ComposerHost.TranslatePoint(default, MessageScroll)?.Y ?? MessageScroll.Bounds.Height;
        double center = (top + bottom) / 2;
        double best = double.PositiveInfinity;
        int index = -1;
        foreach (var id in mounted.Rows.Keys)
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
        var nearest = viewport.VisibleRows
            .MinBy(row => Math.Abs((row.TranslatePoint(default, MessageScroll)?.Y ?? 0) + row.Bounds.Height / 2 - center));
        return nearest?.Tag is string rowId ? results.NearestRow(rowId) : 0;
    }

    private void ThreadSelectionChanged(TextSearchMatch? match, TimeSpan delay)
    {
        if (_threadSearch == null || closed()) return;
        Paint();
        if (match == null)
        {
            if (_threadSearch?.Filtering == true) viewport.CancelPaging();
            motion.Release();
            return;
        }
        bool Current() => ReferenceEquals(_threadSearch?.Active, match) && !switching() && !closed();
        if (!Current()) return;
        viewport.SeekMatch(match.MessageId);
        if (!Current()) return;
        motion.SeekSearch(() =>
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
        if (!mounted.Rows.TryGetValue(rowId, out var cached) || cached.Row.Id.StartsWith("compact_", StringComparison.Ordinal)) yield break;
        if (cached.Row.Role == StoredMessageRole.User)
        {
            foreach (var text in cached.Control.GetVisualDescendants().OfType<SearchableTextBlock>().Where(text => text.Name == "SearchableUserBody"))
                yield return (text, text.FindAncestorOfType<UserDisclosure>()?.SourceOffset ?? 0);
            yield break;
        }
        int offset = 0;
        foreach (var pair in mounted.Bodies.Where(pair => pair.Key.Row == rowId && cached.Control.IsVisualAncestorOf(pair.Value)).OrderBy(pair => pair.Key.Segment))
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
        else if (mounted.Rows.TryGetValue(match.MessageId, out var row) && row.Control.TranslatePoint(default, MessageScroll) is { } point)
            bounds = new Rect(point, row.Control.Bounds.Size);
        return bounds;
    }

    internal void Paint()
    {
        // Every Markdown block publication can reach this callback. Dismissal
        // restores the original inlines once, so idle frames have no work here.
        if (_threadSearch != null && !closed()) PaintThreadMatches(_threadSearch);
    }

    private void PaintThreadMatches(ThreadSearchSession? search)
    {
        var selected = search?.Active;
        bool filtering = search?.Filtering == true;
        foreach (var row in mounted.Rows.Keys)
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
