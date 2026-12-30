using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AgoraDesktop;

// One toolbar visit owns its input, worker, results and cursor. All publication
// and cancellation runs on the UI thread. Workers read immutable rows only.
internal sealed class ThreadSearchSession : IDisposable
{
    private readonly string _conversation;
    private readonly Func<ThreadSearchResults, int> _nearest;
    private IReadOnlyList<StoredMessage> _rows;
    private CancellationTokenSource? _pending;
    private ThreadSearchResults? _results;
    private int _index = -1;
    private bool _disposed;

    public ConversationSearchBar Bar { get; } = new();
    public bool Filtering => !string.IsNullOrWhiteSpace(Bar.Field.Text);
    public TextSearchMatch? Active => _index < 0 ? null : _results!.Matches[_index];
    public IReadOnlyList<TextSearchMatch> Matches(string row) => _index < 0 ? [] : _results!.ForRow(row);
    public event Action? Dismissed;
    public event Action<TextSearchMatch?, TimeSpan>? SelectionChanged;

    public ThreadSearchSession(ChatPath path, Func<ThreadSearchResults, int> nearest)
    {
        _conversation = path.Graph.Conversation.Id;
        _rows = path.Selected;
        _nearest = nearest;
        Bar.Dismissed += Dismiss;
        Bar.Move += Move;
        Bar.Field.TextChanging += InputChanged;
        Bar.SetCount(-1, 0);
        Dispatcher.UIThread.Post(() => { if (!_disposed) Bar.Field.Focus(); }, DispatcherPriority.Loaded);
    }

    private void Dismiss() => Dismissed?.Invoke();
    private void InputChanged(object? sender, TextChangingEventArgs args) => Search();

    public void Refresh(ChatPath? path)
    {
        if (_disposed) return;
        if (path == null || path.Graph.Conversation.Id != _conversation)
        {
            Dismiss();
            return;
        }
        var before = _rows;
        _rows = path.Selected;
        if (Filtering && !ThreadSearchResults.SameRows(before, _rows)) Search();
    }

    private async void Search()
    {
        if (_disposed) return;
        _pending?.Cancel();
        using var request = new CancellationTokenSource();
        _pending = request;
        string query = Bar.Field.Text ?? "";
        var rows = _rows;
        var previous = _results;
        _index = -1;
        try
        {
            bool empty = string.IsNullOrWhiteSpace(query);
            if (empty) _results = null;
            Bar.SetCount(-1, 0, !empty);
            SelectionChanged?.Invoke(null, TimeSpan.Zero);
            if (empty || request.IsCancellationRequested) return;
            long started = Stopwatch.GetTimestamp();
            var token = request.Token;
            var results = await Task.Run(() => ThreadSearchResults.Build(rows, query, previous, token), token);
            if (token.IsCancellationRequested) return;
            _results = results;
            if (results.Matches.Count == 0) { Bar.SetCount(-1, 0); return; }
            int nearest = _nearest(results);
            if (token.IsCancellationRequested) return;
            double remaining = Math.Max(0, 300 - Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Select(nearest, TimeSpan.FromMilliseconds(remaining));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch
        {
            if (!request.IsCancellationRequested) Bar.SetCount(-1, 0, failed: true);
        }
        finally
        {
            if (ReferenceEquals(_pending, request)) _pending = null;
        }
    }

    private void Move(int direction)
    {
        if (_index >= 0) Select(_index + direction, TimeSpan.Zero);
    }

    private void Select(int index, TimeSpan delay)
    {
        if (_disposed || _results == null || index < 0 || index >= _results.Matches.Count || index == _index) return;
        _index = index;
        Bar.SetCount(index, _results.Matches.Count);
        if (_index == index && !_disposed) SelectionChanged?.Invoke(Active, delay);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Bar.Dismissed -= Dismiss;
        Bar.Move -= Move;
        Bar.Field.TextChanging -= InputChanged;
        _pending?.Cancel();
        Dismissed = null;
        SelectionChanged = null;
        _rows = [];
        _results = null;
        _index = -1;
    }
}
