using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed record WebDrawerEntry(string Key, double Height, Func<Control> Create);

// DrawerContent mounts only the viewport plus264px and retains painted placement across updates.
public sealed class WebDrawerList : StackPanel
{
    private sealed class Placement
    {
        public double Top, From;
        public long Started;
        public TranslateTransform Transform { get; } = new();
    }
    private readonly Dictionary<Control, Placement> _placements = new();
    private readonly Dictionary<string, Control> _mounted = new(StringComparer.Ordinal);
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly FrameTimer _clock;
    private IReadOnlyList<WebDrawerEntry>? _entries;
    private readonly Dictionary<Control, double> _tops = new();
    private double _viewportTop, _viewportHeight = 500, _totalHeight;
    public bool PlacementEnabled { get; set; } = true;
    public double TotalHeight => _totalHeight;

    public WebDrawerList()
    {
        _clock = new FrameTimer(this, Paint);
        AttachedToVisualTree += (_, _) => { if (_placements.Values.Any(value => value.Started != 0)) _clock.Start(); };
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    public void SetRows(IReadOnlyList<WebDrawerEntry> entries)
    {
        _entries = entries;
        MountViewport();
    }

    public bool TryGetTop(string key, out double top)
    {
        top = 0;
        if (_entries is null) return false;
        foreach (var entry in _entries)
        {
            if (entry.Key == key) return true;
            top += entry.Height;
        }
        return false;
    }

    public void SetViewport(double top, double height)
    {
        if (_viewportTop == top && _viewportHeight == height) return;
        _viewportTop = top; _viewportHeight = Math.Max(0, height);
        if (_entries is not null) MountViewport();
    }

    private void MountViewport()
    {
        if (_entries is null) return;
        var visible = new List<Control>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        double top = 0;
        _tops.Clear();
        foreach (var entry in _entries)
        {
            if (top + entry.Height >= _viewportTop - 264 && top <= _viewportTop + _viewportHeight + 264)
            {
                keys.Add(entry.Key);
                if (!_mounted.TryGetValue(entry.Key, out var control)) _mounted.Add(entry.Key, control = entry.Create());
                control.Height = entry.Height;
                visible.Add(control); _tops.Add(control, top);
            }
            top += entry.Height;
        }
        _totalHeight = top;
        foreach (var key in _mounted.Keys.Where(key => !keys.Contains(key)).ToArray())
        {
            var control = _mounted[key];
            Children.Remove(control); _placements.Remove(control); _mounted.Remove(key);
        }
        for (int index = 0; index < visible.Count; index++)
        {
            int old = Children.IndexOf(visible[index]);
            if (old < 0) Children.Insert(index, visible[index]);
            else if (old != index) Children.Move(old, index);
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_entries is null) return base.MeasureOverride(availableSize);
        double width = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, child.Height));
            width = Math.Max(width, child.DesiredSize.Width);
        }
        return new Size(width, _totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_entries is null) base.ArrangeOverride(finalSize);
        else foreach (var child in Children) child.Arrange(new Rect(0, _tops[child], finalSize.Width, child.Height));
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var stale in _placements.Keys.Where(control => !Children.Contains(control)).ToArray()) _placements.Remove(stale);
        foreach (var child in Children)
        {
            if (!_placements.TryGetValue(child, out var value))
            {
                value = new Placement { Top = child.Bounds.Y };
                _placements.Add(child, value);
                child.RenderTransform = value.Transform;
            }
            if (!PlacementEnabled) { value.Started = 0; value.Transform.Y = 0; }
            else if (value.Top != child.Bounds.Y)
            {
                value.From = value.Top + value.Transform.Y - child.Bounds.Y;
                value.Started = now;
                value.Transform.Y = value.From;
                _clock.Start();
            }
            value.Top = child.Bounds.Y;
        }
        return finalSize;
    }

    private void Paint()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool running = false;
        foreach (var value in _placements.Values)
        {
            if (value.Started == 0) continue;
            double ratio = PlacementEnabled ? Math.Clamp((double)(now - value.Started) /
                System.Diagnostics.Stopwatch.Frequency / .4, 0, 1) : 1;
            value.Transform.Y = value.From * (1 - _ease.Ease(ratio));
            if (ratio >= 1) value.Started = 0; else running = true;
        }
        if (!running) _clock.Stop();
    }
}
