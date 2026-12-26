using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebConversationSearchBar? _threadSearch;
    private WebTopBarTransition? _topBarTransition;
    private IReadOnlyList<WebSearchMatch> _threadMatches = [];
    private int _threadMatch = -1;
    private long _threadRevision;
    private string _threadSearchSignature = "";

    private void OpenThreadSearch()
    {
        if (_graph is null || ConversationSwitching || _threadSearch is not null) return;
        var search = new WebConversationSearchBar();
        _threadSearch = search;
        foreach (var markdown in _markdownBodies.Values) markdown.HtmlSearchActive = true;
        _topBarTransition!.Change(true, ReducedMotion, () =>
        {
            Grid.SetColumnSpan(search, 3); TopBar.Children.Add(search);
            foreach (var child in TopBar.Children.Where(child => !ReferenceEquals(child, search))) child.IsVisible = false;
        });
        search.Dismissed += DismissThreadSearch;
        search.Move += direction => SelectThreadMatch(_threadMatch + direction, false);
        search.Field.TextChanging += (_, _) => QueueThreadSearch();
        search.SetCount(-1, 0);
        Dispatcher.UIThread.Post(() => search.Field.Focus(), DispatcherPriority.Loaded);
    }

    private void DismissThreadSearch()
    {
        if (_threadSearch is not { } search) return;
        ++_threadRevision; _threadSearch = null; _threadMatches = []; _threadMatch = -1; _threadSearchSignature = "";
        _messageScrollMotion?.Release();
        RememberReadingAnchor();
        QueueMessageWindow();
        PaintThreadSearch();
        _topBarTransition!.Change(false, ReducedMotion, () =>
        {
            TopBar.Children.Remove(search);
            foreach (var child in TopBar.Children) child.IsVisible = true;
        });
        MoreButton.Focus();
    }

    private async void QueueThreadSearch()
    {
        if (_threadSearch is not { } search || _graph is not { } graph) return;
        long revision = ++_threadRevision;
        string query = search.Field.Text ?? "";
        _threadMatches = []; _threadMatch = -1; search.SetCount(-1, 0, !string.IsNullOrWhiteSpace(query));
        PaintThreadSearch();
        if (!string.IsNullOrWhiteSpace(query)) _messageScrollMotion?.Release();
        try
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var matches = await Task.Run(() => ConversationSearchIndex.Find(graph, query));
            if (_threadSearch != search || revision != _threadRevision || graph.Conversation.Id != _conversationId) return;
            _threadMatches = matches;
            _threadSearchSignature = SearchSignature(graph);
            if (matches.Count == 0) { search.SetCount(-1, 0); return; }
            int nearest = NearestThreadMatch();
            _threadMatch = nearest; search.SetCount(nearest, matches.Count); PaintThreadSearch();
            double remaining = Math.Max(0, 300 - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            SeekThreadMatch(TimeSpan.FromMilliseconds(remaining));
        }
        catch
        {
            if (_threadSearch == search && revision == _threadRevision) search.SetCount(-1, 0, failed: true);
        }
    }

    private static string SearchSignature(DurableGraphSnapshot graph) => string.Join("\n", Agora.Execution.DesktopRuntime.SelectedMessages(graph)
        .Select(row => row.Id + ":" + (row.Role == StoredMessageRole.Model ? ConversationSearchIndex.AnswerSource(row) : StringValue(row.Payload.Element, "text"))));

    private void RefreshThreadSearch()
    {
        if (_threadSearch is null) return;
        PaintThreadSearch();
        if (_graph is { } graph && SearchSignature(graph) != _threadSearchSignature) QueueThreadSearch();
    }

    private int NearestThreadMatch()
    {
        double top = 60, bottom = ComposerHost.TranslatePoint(default, MessageScroll)?.Y ?? MessageScroll.Bounds.Height;
        double center = (top + bottom) / 2;
        var visible = _threadMatches.Select((match, index) => (Bounds: ThreadMatchBounds(match, true), Index: index))
            .Where(value => value.Bounds is { } bounds && bounds.Bottom > top && bounds.Top < bottom)
            .OrderBy(value => Math.Abs(value.Bounds!.Value.Center.Y - center)).FirstOrDefault((null, -1));
        if (visible.Index >= 0) return visible.Index;
        // Logical distance remains meaningful across unloaded gaps and page boundaries.
        if (_graph is null) return 0;
        var nearest = MessageColumn.Children.OfType<WebMessageEntrance>()
            .MinBy(row => Math.Abs((row.TranslatePoint(default, MessageScroll)?.Y ?? 0) + row.Bounds.Height / 2 - center));
        if (nearest?.Tag is not string id) return 0;
        var indices = Agora.Execution.DesktopRuntime.SelectedMessages(_graph)
            .Select((row, index) => (row.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        int anchor = indices.GetValueOrDefault(id);
        return _threadMatches.Select((match, index) => (Index: index, Distance: Math.Abs(indices.GetValueOrDefault(match.MessageId) - anchor)))
            .MinBy(value => value.Distance).Index;
    }

    private void SelectThreadMatch(int index, bool initial)
    {
        if (_threadSearch is null || index < 0 || index >= _threadMatches.Count || index == _threadMatch) return;
        _threadMatch = index; _threadSearch.SetCount(index, _threadMatches.Count); PaintThreadSearch();
        SeekThreadMatch(initial ? TimeSpan.FromMilliseconds(300) : TimeSpan.Zero);
    }

    private void SeekThreadMatch(TimeSpan delay)
    {
        if (_threadMatch < 0 || _threadMatch >= _threadMatches.Count) return;
        var match = _threadMatches[_threadMatch];
        if (_messagePages.Target(match.MessageId)) RenderGraph();
        else QueueMessageWindow();
        _messageScrollMotion?.SeekSearch(() =>
        {
            if (_threadSearch is null || ConversationSwitching) return null;
            var measured = ThreadMatchBounds(match, true);
            var bounds = measured ?? ThreadMatchBounds(match, false);
            if (bounds is null) return null;
            double bottom = ComposerHost.TranslatePoint(default, MessageScroll)?.Y ?? MessageScroll.Bounds.Height;
            return (bounds.Value.Center.Y - (60 + bottom) / 2, measured is not null);
        }, delay);
    }

    private IEnumerable<(WebSearchText Text, int Offset)> SearchTextParts(string rowId)
    {
        if (!_messageRows.TryGetValue(rowId, out var cached) || cached.Row.Id.StartsWith("compact_", StringComparison.Ordinal)) yield break;
        if (cached.Row.Role == StoredMessageRole.User)
        {
            foreach (var text in cached.Control.GetVisualDescendants().OfType<WebSearchText>().Where(text => text.Name == "SearchableUserBody"))
                yield return (text, text.FindAncestorOfType<UserDisclosure>()?.SourceOffset ?? 0);
            yield break;
        }
        int offset = 0;
        foreach (var pair in _markdownBodies.Where(pair => pair.Key.Row == rowId && cached.Control.IsVisualAncestorOf(pair.Value)).OrderBy(pair => pair.Key.Segment))
        {
            foreach (var text in pair.Value.GetVisualDescendants().OfType<WebSearchText>()) yield return (text, offset);
            offset += pair.Value.Source.Length;
        }
    }

    private Rect? ThreadMatchBounds(WebSearchMatch match, bool precise)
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
        else if (_messageRows.TryGetValue(match.MessageId, out var row) && row.Control.TranslatePoint(default, MessageScroll) is { } point)
            bounds = new Rect(point, row.Control.Bounds.Size);
        return bounds;
    }

    private void PaintThreadSearch()
    {
        foreach (var markdown in _markdownBodies.Values) markdown.HtmlSearchActive = _threadSearch is not null;
        string? active = _threadMatch >= 0 && _threadMatch < _threadMatches.Count ? _threadMatches[_threadMatch].Key : null;
        foreach (var row in _messageRows.Keys)
        {
            var matches = _threadMatches.Where(match => match.MessageId == row).ToArray();
            foreach (var (text, offset) in SearchTextParts(row))
            {
                if (text.FindAncestorOfType<UserDisclosure>() is { } body)
                    body.Search(!string.IsNullOrWhiteSpace(_threadSearch?.Field.Text), matches, active);
                else text.PaintSearch(matches, active, offset);
            }
        }
    }
}
