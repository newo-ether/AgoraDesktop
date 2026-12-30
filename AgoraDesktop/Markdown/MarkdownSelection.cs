using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// One drag can run across the sibling blocks of a single message. Each block keeps
// its own native selection; this presenter extends them in order and copies the join.
internal sealed class MarkdownSelection
{
    private SearchableTextBlock? _selAnchorBlock;
    private SearchableTextBlock? _selFocusBlock;
    private int _selAnchorIndex;
    private int _selFocusIndex;
    internal bool Crossing { get; private set; }
    private string? _crossCopySnapshot;
    private TopLevel? _selTop;

    private readonly MarkdownView _owner;
    private readonly List<SelectableTextBlock> _text = new();
    private readonly List<(Control Block, int TextEnd)> _ranges = new();

    internal MarkdownSelection(MarkdownView owner)
    {
        _owner = owner;
        owner.AttachedToVisualTree += (_, _) => AttachSelection();
        owner.DetachedFromVisualTree += (_, _) => DetachSelection();
        owner.AddHandler(InputElement.PointerPressedEvent, OnSelectionPressed, RoutingStrategies.Tunnel);
        owner.AddHandler(InputElement.PointerMovedEvent, OnSelectionMoved, RoutingStrategies.Tunnel);
        owner.AddHandler(InputElement.PointerReleasedEvent, OnSelectionReleased, RoutingStrategies.Tunnel);
        owner.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => StopSelectionScroll(), RoutingStrategies.Bubble, true);
    }

    internal IReadOnlyList<SelectableTextBlock> Rebuild()
    {
        ClearSelection();
        // A retained Markdown block owns the same selectable controls. Keep
        // their original order without walking an unchanged visual subtree.
        int prefix = 0;
        while (prefix < _ranges.Count && prefix < _owner.Children.Count &&
            ReferenceEquals(_ranges[prefix].Block, _owner.Children[prefix])) prefix++;
        int start = prefix == 0 ? 0 : _ranges[prefix - 1].TextEnd;
        _text.RemoveRange(start, _text.Count - start);
        _ranges.RemoveRange(prefix, _ranges.Count - prefix);
        for (int i = prefix; i < _owner.Children.Count; i++)
        {
            var block = _owner.Children[i];
            CollectText(block);
            _ranges.Add((block, _text.Count));
        }
        for (int i = start; i < _text.Count; i++) _text[i].IsHitTestVisible = !_owner.IsStreaming;
        return _text;
    }

    internal void UpdateHitTesting()
    {
        foreach (var text in _text) text.IsHitTestVisible = !_owner.IsStreaming;
    }

    private void CollectText(Control control)
    {
        if (control is SelectableTextBlock text) _text.Add(text);
        foreach (var child in Avalonia.LogicalTree.LogicalExtensions.GetLogicalChildren(control).OfType<Control>()) CollectText(child);
    }

    private void AttachSelection()
    {
        DetachSelection();
        _selTop = TopLevel.GetTopLevel(_owner);
        _selTop?.AddHandler(InputElement.PointerPressedEvent, OnTopLevelPressed, RoutingStrategies.Tunnel);
    }

    private void DetachSelection()
    {
        StopSelectionScroll();
        _selTop?.RemoveHandler(InputElement.PointerPressedEvent, OnTopLevelPressed);
        _selTop = null;
    }

    private void OnTopLevelPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!Crossing && _crossCopySnapshot is null) return;
        if (!InsidePresenter(_owner, e.Source as Visual)) ClearSelection();
    }

    private void OnSelectionPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetPosition(_owner);
        var block = BlockAt(point);
        if (e.GetCurrentPoint(_owner).Properties.IsLeftButtonPressed)
        {
            ClearSelection(block);
            if (block is null) return;
            _selAnchorBlock = block;
            _selFocusBlock = block;
            _selAnchorIndex = IndexAt(block, point);
            _selFocusIndex = _selAnchorIndex;
            return;
        }
        if (!Crossing) return;
        // A right click adjusts the native selection before the menu opens, so the
        // cross range is captured here for the menu Copy entry to read back.
        if (block is not null && InCrossRange(block)) _crossCopySnapshot = BuildCrossText();
        else ClearSelection();
    }

    private void OnSelectionMoved(object? sender, PointerEventArgs e)
    {
        if (_selAnchorBlock is null || !e.GetCurrentPoint(_owner).Properties.IsLeftButtonPressed)
        {
            StopSelectionScroll();
            return;
        }
        if (e.Pointer.Type == PointerType.Mouse) TrackSelectionScroll(e);
        if (ExtendCross(e.GetPosition(_owner))) e.Handled = true;
    }

    private void OnSelectionReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        StopSelectionScroll();
        if (Crossing) ExtendCross(e.GetPosition(_owner), dragging: true);
        // Let the originating text block release its native pointer capture.
    }

    private bool ExtendCross(Point point, bool dragging = false)
    {
        if (_selAnchorBlock is not { } anchor) return false;
        var focus = BlockAt(point);
        if (focus is null)
        {
            if (!Crossing && !dragging) return false;
            focus = NearestBlock(point.Y);
        }
        if (focus is null) return false;
        if (!Crossing && !dragging && ReferenceEquals(focus, anchor)) return false;
        int index = IndexAt(focus, point);
        if (Crossing && ReferenceEquals(focus, _selFocusBlock) && index == _selFocusIndex) return true;
        Crossing = true;
        _selFocusBlock = focus;
        _selFocusIndex = index;
        ApplyCrossSelection();
        return true;
    }

    private void ApplyCrossSelection()
    {
        if (_selAnchorBlock is not { } anchor || _selFocusBlock is not { } focus) return;
        int a = _text.IndexOf(anchor), f = _text.IndexOf(focus);
        if (a < 0 || f < 0) return;
        for (int index = 0; index < _text.Count; index++)
        {
            var block = _text[index];
            if (index < Math.Min(a, f) || index > Math.Max(a, f)) { ResetSelection(block); continue; }
            if (a == f)
            {
                SelectRange(block, Math.Min(_selAnchorIndex, _selFocusIndex), Math.Max(_selAnchorIndex, _selFocusIndex));
                continue;
            }
            if (index == a)
            {
                block.SelectAll();
                if (a < f) block.SelectionStart = _selAnchorIndex;
                else block.SelectionEnd = _selAnchorIndex;
                continue;
            }
            if (index == f)
            {
                block.SelectAll();
                if (a < f) block.SelectionEnd = _selFocusIndex;
                else block.SelectionStart = _selFocusIndex;
                continue;
            }
            block.SelectAll();
        }
    }

    private string BuildCrossText()
    {
        if (_selAnchorBlock is not { } anchor || _selFocusBlock is not { } focus) return "";
        int a = _text.IndexOf(anchor), f = _text.IndexOf(focus);
        if (a < 0 || f < 0) return "";
        return SelectedSource(_text, a, f);
    }

    internal static string SelectedSource(IReadOnlyList<SelectableTextBlock> blocks, int a, int f)
    {
        var builder = new StringBuilder();
        for (int index = Math.Min(a, f); index <= Math.Max(a, f); index++)
        {
            var block = blocks[index];
            if (block.SelectionStart == block.SelectionEnd) continue;
            string part = block is SearchableTextBlock text ? text.SelectedSourceText() : block.SelectedText;
            if (part.Length == 0) continue;
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(part);
        }
        return builder.ToString();
    }

    // Native copy asks the focused block first; a live cross range answers for it.
    internal bool TryCopyCrossSelection()
    {
        string text = _crossCopySnapshot ?? (Crossing ? BuildCrossText() : "");
        if (text.Length == 0) return false;
        var clipboard = TopLevel.GetTopLevel(_owner)?.Clipboard;
        if (clipboard is null) return false;
        _ = WriteClipboardAsync(clipboard, text);
        return true;
    }

    private static async Task WriteClipboardAsync(IClipboard clipboard, string text)
    {
        try { await clipboard.SetTextAsync(text); }
        catch (Exception error) { Trace.WriteLine($"Markdown clipboard failed ({error.GetType().Name})"); }
    }

    private void ClearSelection(SelectableTextBlock? keep = null)
    {
        StopSelectionScroll();
        foreach (var block in _text)
            if (!ReferenceEquals(block, keep)) ResetSelection(block);
        _selAnchorBlock = null;
        _selFocusBlock = null;
        Crossing = false;
        _crossCopySnapshot = null;
    }

    private bool InCrossRange(SelectableTextBlock block)
    {
        if (_selAnchorBlock is not { } anchor || _selFocusBlock is not { } focus) return false;
        int index = _text.IndexOf(block), a = _text.IndexOf(anchor), f = _text.IndexOf(focus);
        return index >= 0 && index >= Math.Min(a, f) && index <= Math.Max(a, f);
    }

    private SearchableTextBlock? BlockAt(Point point)
    {
        foreach (var block in _text)
        {
            if (block is not SearchableTextBlock text || block.Bounds.Height <= 0) continue;
            if (block.TranslatePoint(default, _owner) is not { } top) continue;
            if (new Rect(top.X, top.Y, block.Bounds.Width, block.Bounds.Height).Contains(point)) return text;
        }
        return null;
    }

    private SearchableTextBlock? NearestBlock(double y)
    {
        SearchableTextBlock? best = null;
        double distance = double.MaxValue;
        foreach (var block in _text)
        {
            if (block is not SearchableTextBlock text || block.TranslatePoint(default, _owner) is not { } top) continue;
            double offset = Math.Abs(y - Math.Clamp(y, top.Y, top.Y + block.Bounds.Height));
            if (offset >= distance) continue;
            distance = offset;
            best = text;
        }
        return best;
    }

    private int IndexAt(SelectableTextBlock block, Point viewPoint)
    {
        if (block.TextLayout is not { } layout) return 0;
        if (block.TranslatePoint(default, _owner) is not { } top) return 0;
        if (viewPoint.Y < top.Y) return 0;
        if (viewPoint.Y >= top.Y + block.Bounds.Height) return layout.TextLines.Count == 0
            ? 0 : layout.TextLines[^1].FirstTextSourceIndex + layout.TextLines[^1].Length;
        double x = Math.Clamp(viewPoint.X - top.X, 0, Math.Max(0, block.Bounds.Width));
        double y = Math.Clamp(viewPoint.Y - top.Y, 0, Math.Max(0, block.Bounds.Height - 0.5));
        return Math.Max(0, layout.HitTestPoint(new Point(x, y)).TextPosition);
    }

    private static void SelectRange(SelectableTextBlock block, int start, int end)
    {
        if (block.SelectionStart != start) block.SelectionStart = start;
        if (block.SelectionEnd != end) block.SelectionEnd = end;
    }

    private static void ResetSelection(SelectableTextBlock block)
    {
        if (block.SelectionStart == block.SelectionEnd) return;
        block.SelectionStart = 0;
        block.SelectionEnd = 0;
    }

    private static bool InsidePresenter(MarkdownView view, Visual? source)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
            if (ReferenceEquals(current, view)) return true;
        return false;
    }

    private FrameTimer? _selectionScroll;
    private ScrollViewer? _selectionViewport;
    private IPointer? _selectionPointer;
    private Point _windowPointer;
    private long _selectionTick;

    private void TrackSelectionScroll(PointerEventArgs e)
    {
        if (e.Pointer.Captured is not SearchableTextBlock captured || !InsidePresenter(_owner, captured))
        {
            StopSelectionScroll();
            return;
        }
        var viewer = _selectionViewport ?? _owner.GetVisualAncestors().OfType<ScrollViewer>()
            .FirstOrDefault(v => v.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled);
        if (viewer is null || _selTop is null) return;
        _windowPointer = e.GetPosition(_selTop);
        if (SelectionSpeed(viewer) == 0)
        {
            StopSelectionScroll();
            return;
        }
        _selectionPointer = e.Pointer;
        if (_selectionViewport == viewer) return;
        _selectionViewport = viewer;
        SmoothScroll.Stop(viewer);
        (_selTop as MainWindow)?.BeginSelectionScroll(viewer);
        _selectionTick = Stopwatch.GetTimestamp();
        (_selectionScroll ??= new FrameTimer(_owner, AdvanceSelectionScroll)).Start();
    }

    private double SelectionSpeed(ScrollViewer viewer)
    {
        var (top, bottom) = (_selTop as MainWindow)?.SelectionInsets(viewer) ?? (0d, 0d);
        double end = viewer.Viewport.Height - bottom;
        double band = Math.Min(36, (end - top) / 3);
        if (band <= 0) return 0;
        if (_selTop?.TranslatePoint(_windowPointer, viewer) is not { } point) return 0;
        double y = point.Y;
        double speed = Math.Clamp((y - Math.Clamp(y, top + band, end - band)) / band, -1, 1);
        return speed * 850;
    }

    private void AdvanceSelectionScroll()
    {
        if (_selectionViewport is not { } viewer || _selAnchorBlock is null ||
            _selectionPointer?.Captured is not SearchableTextBlock captured || !InsidePresenter(_owner, captured) ||
            !_owner.IsEffectivelyVisible || _selTop is Window { IsActive: false })
        {
            StopSelectionScroll();
            return;
        }
        // Re-hit-test at the stationary screen position as text travels past the pointer.
        if (_selTop?.TranslatePoint(_windowPointer, _owner) is { } local)
            ExtendCross(local, dragging: true);
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Min(.05, Stopwatch.GetElapsedTime(_selectionTick, now).TotalSeconds);
        _selectionTick = now;
        double y = Math.Clamp(viewer.Offset.Y + SelectionSpeed(viewer) * seconds, 0,
            Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
        if (y == viewer.Offset.Y) StopSelectionScroll();
        else viewer.Offset = new Vector(viewer.Offset.X, y);
    }

    private void StopSelectionScroll()
    {
        _selectionScroll?.Stop();
        _selectionPointer = null;
        _selectionViewport = null;
    }
}
