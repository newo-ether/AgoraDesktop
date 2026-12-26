using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    // WebMessagePages limits *turns*. One turn can still contain thousands of model
    // and tool rows. Keep only heights and IDs outside the realized viewport.
    private const int EagerRowLimit = 12;
    private StoredMessage[] _windowRows = [];
    private string? _windowConversation;
    private readonly Dictionary<string, int> _windowIndices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _rowHeights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double[]> _horizontalPositions = new(StringComparer.Ordinal);
    private readonly HashSet<WebMessageEntrance> _restoringOffsets = new();
    private double[] _rowTops = [0];
    private int[] _realizedIndices = [];
    private int _lastTurnAnchor;
    private int[] _turnStarts = [];
    private bool _windowUpdateQueued, _measuresDirty;
    private double? _readingEnd;
    private (WebMessageEntrance Row, double Top)? _readingAnchor;

    private bool VirtualPage => _windowRows.Length > EagerRowLimit;

    private void InitializeMessageWindow()
    {
        MessageScroll.ScrollChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, MessageScroll)) QueueMessageWindow();
        };
        MessageScroll.SizeChanged += (_, _) => QueueMessageWindow();
        MessageColumn.LayoutUpdated += (_, _) =>
        {
            if (_readingEnd is { } end)
            {
                double bottom = MessageScroll.Extent.Height - MessageScroll.Viewport.Height;
                if (!CanPreserveReadingAnchor || MessageScroll.Offset.Y < Math.Min(end, bottom) - .5)
                    _readingEnd = null;
                else if (Math.Abs(bottom - end) > .1)
                {
                    _readingEnd = bottom;
                    MessageScroll.Offset = new Vector(MessageScroll.Offset.X, bottom);
                }
            }
            if (_readingAnchor is not { } anchor) return;
            double delta = anchor.Row.Bounds.Top - anchor.Top;
            if (Math.Abs(delta) < .1) return;
            if (!CanPreserveReadingAnchor || anchor.Row.Parent != MessageColumn)
            {
                _readingAnchor = null;
                return;
            }
            _readingAnchor = (anchor.Row, anchor.Row.Bounds.Top);
            // Reflow and delayed Markdown measurement above the viewport change row
            // origins. Shift by the difference, preserving simultaneous wheel deltas.
            SmoothScroll.Rebase(MessageScroll, MessageScroll.Offset.Y + delta);
            QueueMessageWindow();
        };
    }

    private void SetMessageWindow(StoredMessage[] rows)
    {
        _readingAnchor = null;
        _readingEnd = null;
        if (_windowConversation != _conversationId)
        {
            _rowHeights.Clear();
            _horizontalPositions.Clear();
            _windowConversation = _conversationId;
        }
        _windowRows = rows;
        _windowIndices.Clear();
        _lastTurnAnchor = -1;
        _turnStarts = new int[rows.Length];
        int user = -1;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            _windowIndices[row.Id] = i;
            if (row.Role == StoredMessageRole.User) user = i;
            _turnStarts[i] = user;
            if (row.Role == StoredMessageRole.User || row.Id.StartsWith("compact_", StringComparison.Ordinal))
                _lastTurnAnchor = i;
        }
        foreach (var id in _rowHeights.Keys.Where(id => !_windowIndices.ContainsKey(id)).ToArray())
            _rowHeights.Remove(id);
        foreach (var id in _horizontalPositions.Keys.Where(id => !_windowIndices.ContainsKey(id)).ToArray())
            _horizontalPositions.Remove(id);
        _rowTops = new double[rows.Length + 1];
        _measuresDirty = true;
        _realizedIndices = [];
    }

    private void ReadRowHeights()
    {
        foreach (var (row, control) in _messageRows.Values)
        {
            if (control.Parent != MessageColumn || !_windowIndices.ContainsKey(row.Id) ||
                !control.IsArrangeValid || control.Bounds.Height <= 0) continue;
            double height = control.Bounds.Height;
            if (_rowHeights.GetValueOrDefault(row.Id) == height) continue;
            _rowHeights[row.Id] = height;
            _measuresDirty = true;
        }
        if (!_measuresDirty) return;
        _measuresDirty = false;
        for (int i = 0; i < _windowRows.Length; i++)
        {
            var row = _windowRows[i];
            double estimate = row.Role == StoredMessageRole.User ? 108 : 96;
            _rowTops[i + 1] = _rowTops[i] + _rowHeights.GetValueOrDefault(row.Id, estimate);
        }
    }

    private void QueueMessageWindow()
    {
        if (!VirtualPage || _windowUpdateQueued || _windowClosed) return;
        _windowUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _windowUpdateQueued = false;
            if (_windowClosed || !VirtualPage || _windowConversation != _conversationId ||
                _branchVisual is not null || _changingMessagePage || _freshMount is not null) return;
            RealizeMessageRows(_windowRows, null, viewportOnly: true);
        }, DispatcherPriority.Loaded);
    }

    private bool CanPreserveReadingAnchor =>
        !_changingMessagePage && !ConversationSwitching && !_loadingConversation && _branchVisual is null &&
        _messageScrollMotion is { OwnsMotion: false, Pinned: false } && MessageScroll.Offset.Y > 0;

    private int[] WindowIndices((string Id, double Offset)? pageAnchor, bool viewportOnly)
    {
        if (!VirtualPage) return Enumerable.Range(0, _windowRows.Length).ToArray();
        ReadRowHeights();
        var chosen = new SortedSet<int>();
        void Include(string? id)
        {
            if (id != null && _windowIndices.TryGetValue(id, out int index)) chosen.Add(index);
        }
        var height = Math.Max(240, MessageScroll.Viewport.Height);
        double top = MessageScroll.Offset.Y - MessageColumn.Margin.Top;
        // On open the scroll actor will seek the tail, not the old conversation's offset.
        if (!viewportOnly && _loadingConversation && _switchDestination is null)
            top = _rowTops[^1] - height;
        else if (pageAnchor is { } retained && _windowIndices.TryGetValue(retained.Id, out int index))
            top = _rowTops[index] - retained.Offset;

        double overscan = Math.Max(320, height * .75);
        double start = Math.Max(0, top - overscan);
        int first = Array.BinarySearch(_rowTops, start);
        if (first < 0) first = ~first - 1;
        for (int i = first; i < _windowRows.Length && _rowTops[i] < top + height + overscan; i++)
            chosen.Add(i);

        // Pin navigation destinations even across an unrealized gap. Scroll ownership
        // and action placement still use full-page indices, never the visible slice.
        if (_lastTurnAnchor >= 0) chosen.Add(_lastTurnAnchor);
        chosen.Add(_windowRows.Length - 1);
        Include(pageAnchor?.Id);
        Include(_branchVisual?.TargetUser);
        Include(_switchDestination);
        Include(_railDestination);
        if (_switchDestination is { } destination) Include(CoverScrollTargetId(destination));
        if (_threadMatch >= 0 && _threadMatch < _threadMatches.Count)
            Include(_threadMatches[_threadMatch].MessageId);
        foreach (var (row, control) in _messageRows.Values)
        {
            if (!_windowIndices.TryGetValue(row.Id, out int slot) || chosen.Contains(slot)) continue;
            // Leave a small hysteresis band so delayed markup layout at either
            // prefetch edge cannot continually evict and recreate the same row.
            if (_rowTops[slot + 1] >= start - height * .4 && _rowTops[slot] <= top + height + overscan + height * .4 ||
                control.IsKeyboardFocusWithin || control.IsPointerOver ||
                control.GetVisualDescendants().OfType<WebSearchText>().Any(t => t.SelectionStart != t.SelectionEnd))
                Include(row.Id);
        }

        // Regenerate is anchored to the preceding user message, even on a long
        // non-final turn whose user row would otherwise have been recycled.
        foreach (int slot in chosen.ToArray())
        {
            if (_windowRows[slot].Role == StoredMessageRole.Model && _turnStarts[slot] >= 0 &&
                (slot == _windowRows.Length - 1 || _windowRows[slot + 1].Role != StoredMessageRole.Model))
                chosen.Add(_turnStarts[slot]);
        }

        // Keep a visible row near the middle of the readable area still on reflow.
        // The tail, cover and branch actors already own their own offsets.
        if (pageAnchor == null) RememberReadingAnchor(preserveEnd: viewportOnly);
        return chosen.ToArray();
    }

    private void RememberReadingAnchor(bool preserveEnd = true)
    {
        _readingAnchor = null;
        _readingEnd = null;
        if (VirtualPage && CanPreserveReadingAnchor)
        {
            if (MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y <= .5)
            {
                // Only viewport recycling can retain the end. Live updates defer to tail-follow.
                if (preserveEnd) _readingEnd = MessageScroll.Offset.Y;
                return;
            }
            double center = MessageScroll.Offset.Y - MessageColumn.Margin.Top + MessageScroll.Viewport.Height * .4;
            foreach (var reader in MessageColumn.Children.OfType<WebMessageEntrance>())
            {
                if (reader.Bounds.Bottom <= center || reader.Bounds.Top > center) continue;
                _readingAnchor = (reader, reader.Bounds.Top);
                break;
            }
        }
    }

    private void SaveHorizontalPositions(string id, WebMessageEntrance row)
    {
        if (!_windowIndices.ContainsKey(id) || _restoringOffsets.Contains(row)) return;
        var offsets = HorizontalAreas(row).Select(area => area.Offset.X).ToArray();
        if (offsets.Any(x => x > 0)) _horizontalPositions[id] = offsets;
        else _horizontalPositions.Remove(id);
    }

    private static IEnumerable<ScrollViewer> HorizontalAreas(WebMessageEntrance row) =>
        row.GetVisualDescendants().OfType<ScrollViewer>().Where(area =>
            area.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled);

    private async void RestoreHorizontalPositions(string id, WebMessageEntrance row)
    {
        if (!_horizontalPositions.TryGetValue(id, out var offsets)) return;
        // Only restore to this exact visual and body. A second eviction while
        // parsing must not overwrite the last good sample with an empty viewport.
        var body = row.Child;
        using var detached = new CancellationTokenSource();
        void Cancel(object? sender, VisualTreeAttachmentEventArgs args) => detached.Cancel();
        row.DetachedFromVisualTree += Cancel;
        _restoringOffsets.Add(row);
        try
        {
            await Task.WhenAll(_markdownBodies.Where(pair => pair.Key.Row == id)
                .Select(pair => pair.Value.RenderCompletion)).WaitAsync(detached.Token);
            await NextBranchLayoutAsync().WaitAsync(detached.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception) { return; } // A failed markup render has no viewport to restore.
        finally
        {
            row.DetachedFromVisualTree -= Cancel;
            _restoringOffsets.Remove(row);
        }
        if (_windowClosed || detached.IsCancellationRequested || row.Parent != MessageColumn ||
            row.Child != body || !_messageRows.TryGetValue(id, out var current) || current.Control != row) return;
        int index = 0;
        foreach (var area in HorizontalAreas(row))
        {
            if (index == offsets.Length) break;
            if (area.Offset.X == 0 && offsets[index] > 0)
                area.Offset = new Vector(offsets[index], area.Offset.Y);
            index++;
        }
    }

    private sealed class MessageGap : Border
    {
        public MessageGap() { IsHitTestVisible = false; Name = "VirtualMessageGap"; }
    }

    private void PresentWindow(int[] indices)
    {
        var outgoing = _branchVisual?.Outgoing;
        var gaps = new Queue<MessageGap>(MessageColumn.Children.OfType<MessageGap>());
        var children = new List<Control>();
        int previousEnd = 0;
        foreach (var index in indices)
        {
            if (index > previousEnd)
            {
                var gap = gaps.TryDequeue(out var cached) ? cached : new MessageGap();
                gap.Height = _rowTops[index] - _rowTops[previousEnd];
                children.Add(gap);
            }
            children.Add(_messageRows[_windowRows[index].Id].Control);
            previousEnd = index + 1;
        }
        if (outgoing != null)
            children.AddRange(outgoing.Where(row => row.Parent == MessageColumn && !children.Contains(row)));
        children.Add(_pageAnchorRoom);

        ReconcileChildren(MessageColumn, children);
    }

    private static void ReconcileChildren(Panel panel, List<Control> children)
    {
        // Remove stale visuals before inserting new ones so the retained range stays
        // attached and does not restart fades, lose capture or reset horizontal scroll.
        var keep = children.ToHashSet();
        var current = panel.Children;
        for (int i = current.Count - 1; i >= 0; i--)
            if (!keep.Contains(current[i])) current.RemoveAt(i);
        for (int i = 0; i < children.Count; i++)
        {
            var item = children[i];
            if (i < current.Count && current[i] == item) continue;
            int previous = current.IndexOf(item);
            if (previous >= 0) current.Move(previous, i);
            else
            {
                if (item.Parent is Panel old) old.Children.Remove(item);
                current.Insert(i, item);
            }
        }
    }
}
