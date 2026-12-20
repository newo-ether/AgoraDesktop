using System;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// One drag can run across the sibling blocks of a single message. Each block keeps
// its own native selection; this presenter extends them in order and copies the join.
public sealed partial class MarkdownView
{
    private WebSearchText? _selAnchorBlock;
    private WebSearchText? _selFocusBlock;
    private int _selAnchorIndex;
    private int _selFocusIndex;
    private bool _selCross;
    private string? _crossCopySnapshot;
    private TopLevel? _selTop;

    private void InitializeSelection()
    {
        AddHandler(PointerPressedEvent, OnSelectionPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnSelectionMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnSelectionReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, (_, _) => StopSelectionScroll(), RoutingStrategies.Bubble, true);
    }

    private void AttachSelection()
    {
        DetachSelection();
        _selTop = TopLevel.GetTopLevel(this);
        _selTop?.AddHandler(PointerPressedEvent, OnTopLevelPressed, RoutingStrategies.Tunnel);
    }

    private void DetachSelection()
    {
        StopSelectionScroll();
        _selTop?.RemoveHandler(PointerPressedEvent, OnTopLevelPressed);
        _selTop = null;
    }

    private void OnTopLevelPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_selCross && _crossCopySnapshot is null) return;
        if (!InsidePresenter(this, e.Source as Visual)) ClearSelection();
    }

    private void OnSelectionPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetPosition(this);
        var block = BlockAt(point);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ClearSelection(block);
            if (block is null) return;
            _selAnchorBlock = block;
            _selFocusBlock = block;
            _selAnchorIndex = IndexAt(block, point);
            _selFocusIndex = _selAnchorIndex;
            return;
        }
        if (!_selCross) return;
        // A right click adjusts the native selection before the menu opens, so the
        // cross range is captured here for the menu Copy entry to read back.
        if (block is not null && InCrossRange(block)) _crossCopySnapshot = BuildCrossText();
        else ClearSelection();
    }

    private void OnSelectionMoved(object? sender, PointerEventArgs e)
    {
        if (_selAnchorBlock is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            StopSelectionScroll();
            return;
        }
        if (e.Pointer.Type == PointerType.Mouse) TrackSelectionScroll(e);
        if (ExtendCross(e.GetPosition(this))) e.Handled = true;
    }

    private void OnSelectionReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        StopSelectionScroll();
        if (_selCross) ExtendCross(e.GetPosition(this), dragging: true);
        // Let the originating text block release its native pointer capture.
    }

    private bool ExtendCross(Point point, bool dragging = false)
    {
        if (_selAnchorBlock is not { } anchor) return false;
        var focus = BlockAt(point);
        if (focus is null)
        {
            if (!_selCross && !dragging) return false;
            focus = NearestBlock(point.Y);
        }
        if (focus is null) return false;
        if (!_selCross && !dragging && ReferenceEquals(focus, anchor)) return false;
        int index = IndexAt(focus, point);
        if (_selCross && ReferenceEquals(focus, _selFocusBlock) && index == _selFocusIndex) return true;
        _selCross = true;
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

    internal static string SelectedSource(System.Collections.Generic.IReadOnlyList<SelectableTextBlock> blocks, int a, int f)
    {
        var builder = new StringBuilder();
        for (int index = Math.Min(a, f); index <= Math.Max(a, f); index++)
        {
            var block = blocks[index];
            if (block.SelectionStart == block.SelectionEnd) continue;
            string part = block is WebSearchText text ? text.SelectedSourceText() : block.SelectedText;
            if (part.Length == 0) continue;
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(part);
        }
        return builder.ToString();
    }

    // Native copy asks the focused block first; a live cross range answers for it.
    internal bool TryCopyCrossSelection()
    {
        string text = _crossCopySnapshot ?? (_selCross ? BuildCrossText() : "");
        if (text.Length == 0) return false;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return false;
        _ = WriteClipboardAsync(clipboard, text);
        return true;
    }

    private static async Task WriteClipboardAsync(IClipboard clipboard, string text)
    {
        try { await clipboard.SetTextAsync(text); }
        catch (Exception) { }
    }

    private void ClearSelection(SelectableTextBlock? keep = null)
    {
        StopSelectionScroll();
        foreach (var block in _text)
            if (!ReferenceEquals(block, keep)) ResetSelection(block);
        _selAnchorBlock = null;
        _selFocusBlock = null;
        _selCross = false;
        _crossCopySnapshot = null;
    }

    private bool InCrossRange(SelectableTextBlock block)
    {
        if (_selAnchorBlock is not { } anchor || _selFocusBlock is not { } focus) return false;
        int index = _text.IndexOf(block), a = _text.IndexOf(anchor), f = _text.IndexOf(focus);
        return index >= 0 && index >= Math.Min(a, f) && index <= Math.Max(a, f);
    }

    private WebSearchText? BlockAt(Point point)
    {
        foreach (var block in _text)
        {
            if (block is not WebSearchText text || block.Bounds.Height <= 0) continue;
            if (block.TranslatePoint(default, this) is not { } top) continue;
            if (new Rect(top.X, top.Y, block.Bounds.Width, block.Bounds.Height).Contains(point)) return text;
        }
        return null;
    }

    private WebSearchText? NearestBlock(double y)
    {
        WebSearchText? best = null;
        double distance = double.MaxValue;
        foreach (var block in _text)
        {
            if (block is not WebSearchText text || block.TranslatePoint(default, this) is not { } top) continue;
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
        if (block.TranslatePoint(default, this) is not { } top) return 0;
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
}
