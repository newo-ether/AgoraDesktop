using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private FrameTimer? _selectionScroll;
    private ScrollViewer? _selectionViewport;
    private IPointer? _selectionPointer;
    private Point _windowPointer;
    private long _selectionTick;

    private void TrackSelectionScroll(PointerEventArgs e)
    {
        if (e.Pointer.Captured is not WebSearchText captured || !InsidePresenter(this, captured))
        {
            StopSelectionScroll();
            return;
        }
        var viewer = _selectionViewport ?? this.GetVisualAncestors().OfType<ScrollViewer>()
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
        (_selectionScroll ??= new FrameTimer(this, AdvanceSelectionScroll)).Start();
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
            _selectionPointer?.Captured is not WebSearchText captured || !InsidePresenter(this, captured) ||
            !IsEffectivelyVisible || _selTop is Window { IsActive: false })
        {
            StopSelectionScroll();
            return;
        }
        // Re-hit-test at the stationary screen position as text travels past the pointer.
        if (_selTop?.TranslatePoint(_windowPointer, this) is { } local)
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
