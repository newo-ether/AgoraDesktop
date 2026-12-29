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

// Estimates are scoped to the active page. Realized rows retain exact measurements,
// text selection and horizontal scroll while they remain inside the overscan band.
internal sealed class MessageLayout(
    ScrollViewer scroll, StackPanel column,
    IReadOnlyDictionary<string, (StoredMessage Row, WebMessageEntrance Control)> mounted)
{
    // WebMessagePages limits *turns*. One turn can still contain thousands of model
    // and tool rows. Keep only heights and IDs outside the realized viewport.
    private const int EagerRowLimit = 12;
    private StoredMessage[] _windowRows = [];
    private string? _windowConversation;
    private long _windowEpoch;
    private readonly Dictionary<string, int> _windowIndices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _rowHeights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double[]> _horizontalPositions = new(StringComparer.Ordinal);
    private readonly HashSet<WebMessageEntrance> _restoringOffsets = new();
    private double[] _rowTops = [0];
    private int[] _realizedIndices = [];
    private int _lastTurnAnchor;
    private int[] _turnStarts = [];
    private bool _measuresDirty;
    public StoredMessage[] Rows => _windowRows;
    public string? Conversation => _windowConversation;
    public bool VirtualPage => _windowRows.Length > EagerRowLimit;
    public Border AnchorRoom { get; } = new() { Height = 0, IsHitTestVisible = false };

    public string? ReadingTurn(bool hasNewer)
    {
        if (Rows.Length == 0) return null;
        int at = 0;
        foreach (var i in _realizedIndices)
        {
            if (i >= Rows.Length) break;
            if (mounted.TryGetValue(Rows[i].Id, out var entry) &&
                entry.Control.TranslatePoint(default, scroll) is { } p && p.Y <= 112) at = i;
        }
        if (!hasNewer && scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1)
            at = Rows.Length - 1;
        int user = at < _turnStarts.Length ? _turnStarts[at] : -1;
        return user >= 0 ? Rows[user].Id : null;
    }

    internal static bool SameOwner(StoredMessage previous, StoredMessage next) =>
        previous.Id == next.Id && previous.ConversationId == next.ConversationId && previous.RunId == next.RunId &&
        previous.ParentId == next.ParentId && previous.Role == next.Role;

    private bool CurrentRow(StoredMessage row) =>
        _windowIndices.TryGetValue(row.Id, out int index) && SameOwner(_windowRows[index], row);

    public void Reset(string conversation, long epoch, StoredMessage[] rows)
    {
        if (_windowConversation != conversation || _windowEpoch != epoch)
        {
            _rowHeights.Clear();
            _horizontalPositions.Clear();
            _windowConversation = conversation;
            _windowEpoch = epoch;
        }
        else
        {
            foreach (var row in rows)
            {
                if (!_windowIndices.ContainsKey(row.Id) || CurrentRow(row)) continue;
                _rowHeights.Remove(row.Id);
                _horizontalPositions.Remove(row.Id);
            }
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
        foreach (var (row, control) in mounted.Values)
        {
            if (control.Parent != column || !CurrentRow(row) ||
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

    public int[]? UpdateIndices((string Id, double Offset)? pageAnchor, bool viewportOnly,
        ReadingPosition reading, string? railDestination)
    {
        if (!VirtualPage) return _realizedIndices = Enumerable.Range(0, _windowRows.Length).ToArray();
        ReadRowHeights();
        var chosen = new SortedSet<int>();
        void Include(string? id)
        {
            if (id != null && _windowIndices.TryGetValue(id, out int index)) chosen.Add(index);
        }
        var height = Math.Max(240, scroll.Viewport.Height);
        double top = scroll.Offset.Y - column.Margin.Top;
        // On open the scroll actor will seek the tail, not the old conversation's offset.
        if (!viewportOnly && reading.Loading && reading.Destination is null)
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
        Include(reading.BranchTarget);
        Include(reading.Destination);
        Include(railDestination);
        Include(reading.CoverAnchor);
        Include(reading.SearchTarget);
        foreach (var (row, control) in mounted.Values)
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

        var indices = chosen.ToArray();
        if (viewportOnly && _realizedIndices.SequenceEqual(indices)) return null;
        return _realizedIndices = indices;
    }

    public void SaveHorizontalPositions(string id, WebMessageEntrance row)
    {
        if (_restoringOffsets.Contains(row) || !mounted.TryGetValue(id, out var prior) ||
            prior.Control != row || !CurrentRow(prior.Row)) return;
        var offsets = HorizontalAreas(row).Select(area => area.Offset.X).ToArray();
        if (offsets.Any(x => x > 0)) _horizontalPositions[id] = offsets;
        else _horizontalPositions.Remove(id);
    }

    private static IEnumerable<ScrollViewer> HorizontalAreas(WebMessageEntrance row) =>
        row.GetVisualDescendants().OfType<ScrollViewer>().Where(area =>
            area.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled);

    public async Task RestoreHorizontalPositionsAsync(string id, WebMessageEntrance row,
        IReadOnlyDictionary<(string Row, int Segment), MarkdownView> markdown, CancellationToken closing)
    {
        if (!_horizontalPositions.TryGetValue(id, out var offsets) ||
            !mounted.TryGetValue(id, out var entry) || entry.Control != row || !CurrentRow(entry.Row)) return;
        // Only restore to this exact visual and body. A second eviction while
        // parsing must not overwrite the last good sample with an empty viewport.
        var body = row.Child;
        using var detached = CancellationTokenSource.CreateLinkedTokenSource(closing);
        void Cancel(object? sender, VisualTreeAttachmentEventArgs args) => detached.Cancel();
        row.DetachedFromVisualTree += Cancel;
        _restoringOffsets.Add(row);
        try
        {
            await Task.WhenAll(markdown.Where(pair => pair.Key.Row == id)
                .Select(pair => pair.Value.RenderCompletion)).WaitAsync(detached.Token);
            await NextLayoutAsync().WaitAsync(detached.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            System.Diagnostics.Trace.WriteLine($"Message scroll restore skipped ({error.GetType().Name})");
            return;
        }
        finally
        {
            row.DetachedFromVisualTree -= Cancel;
            _restoringOffsets.Remove(row);
        }
        if (closing.IsCancellationRequested || detached.IsCancellationRequested || row.Parent != column ||
            row.Child != body || !mounted.TryGetValue(id, out var current) || current.Control != row ||
            !_horizontalPositions.TryGetValue(id, out var latest) || !ReferenceEquals(offsets, latest)) return;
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

    public void PresentWindow(int[] indices, WebMessageEntrance[]? outgoing)
    {
        var gaps = new Queue<MessageGap>(column.Children.OfType<MessageGap>());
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
            children.Add(mounted[_windowRows[index].Id].Control);
            previousEnd = index + 1;
        }
        if (outgoing != null)
            children.AddRange(outgoing.Where(row => row.Parent == column && !children.Contains(row)));
        children.Add(AnchorRoom);

        ReconcileChildren(column, children);
    }

    internal static void ReconcileChildren(Panel panel, List<Control> children)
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

    public static Task NextLayoutAsync()
    {
        var completion = new TaskCompletionSource();
        Dispatcher.UIThread.Post(() => completion.TrySetResult(), DispatcherPriority.Loaded);
        return completion.Task;
    }
}
