using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// material/progress.js owns both the determinate track geometry and the 6000ms spinner clock.
public sealed class MaterialCircularProgress : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<MaterialCircularProgress>();
    public static readonly StyledProperty<IBrush?> TrackProperty = AvaloniaProperty.Register<MaterialCircularProgress, IBrush?>(nameof(Track));
    private bool _reduced;
    private readonly double _stroke;
    private FrameTimer? _timer;
    private DateTime _started, _changed, _frozenAt;
    private bool _attached, _determinate, _animating, _paused;
    private readonly List<Visual> _watchedVisuals = new();
    private double _arc, _track = 1, _offset, _fromArc, _fromTrack, _fromOffset, _targetArc, _targetTrack, _targetOffset;
    private static readonly Avalonia.Animation.Easings.SplineEasing Curve = MotionClock.Standard;

    static MaterialCircularProgress() => AffectsRender<MaterialCircularProgress>(ForegroundProperty, TrackProperty);

    public MaterialCircularProgress(double size, double stroke, bool reduced)
    {
        Width = Height = size;
        _stroke = stroke;
        _reduced = reduced;
        IsHitTestVisible = false;
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            WatchVisibility();
            // Reattaching a streaming row should keep the current rotation.
            if (_started == default) _started = DateTime.UtcNow;
            SyncClock();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            UnwatchVisibility();
            if (_frozenAt == default && _started != default) _frozenAt = DateTime.UtcNow;
            _timer?.Stop();
            _timer = null;
        };
    }

    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public IBrush? Track { get => GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public bool IsClockRunning => _timer?.IsEnabled == true;
    public bool IsPaused
    {
        get => _paused;
        set
        {
            if (_paused == value) return;
            _paused = value;
            SyncClock();
            InvalidateVisual();
        }
    }
    public double DisplayedValue => _arc;
    public double DisplayedTrack => _track;
    public double DisplayedTrackOffset => _offset;

    public void UpdateValue(double value, bool reduced, bool animate = true)
    {
        Advance();
        double arc = Math.Clamp(value, 0, 1);
        double gap = (4 + _stroke) / (Math.PI * (Width - _stroke));
        double inset = Math.Min(arc, gap), track = Math.Max(0, 1 - arc - 2 * inset), offset = arc + inset;
        if (_determinate && arc == _targetArc && track == _targetTrack && offset == _targetOffset) return;
        bool tween = _determinate && animate && !reduced;
        _determinate = true;
        _fromArc = _arc; _fromTrack = _track; _fromOffset = _offset;
        _targetArc = arc; _targetTrack = track; _targetOffset = offset;
        _animating = tween; _changed = DateTime.UtcNow;
        if (!tween) { _arc = arc; _track = track; _offset = offset; }
        SyncClock(); InvalidateVisual();
    }

    public void SetReducedMotion(bool reduced)
    {
        if (_reduced == reduced) return;
        _reduced = reduced;
        SyncClock();
        InvalidateVisual();
    }

    private void WatchVisibility()
    {
        UnwatchVisibility();
        for (Visual? current = this; current is not null; current = current.GetVisualParent())
        {
            current.PropertyChanged += OnWatchedPropertyChanged;
            _watchedVisuals.Add(current);
        }
    }

    private void UnwatchVisibility()
    {
        foreach (var visual in _watchedVisuals)
            visual.PropertyChanged -= OnWatchedPropertyChanged;
        _watchedVisuals.Clear();
    }

    private void OnWatchedPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty && e.Property != Window.WindowStateProperty) return;
        SyncClock();
        if (ShouldRunClock()) InvalidateVisual();
    }

    private bool IsTreeVisible()
    {
        if (!_attached) return false;
        for (Visual? current = this; current is not null; current = current.GetVisualParent())
        {
            if (!current.IsVisible) return false;
            if (current is Window window && window.WindowState == WindowState.Minimized) return false;
        }
        return true;
    }

    private bool ShouldRunClock()
    {
        if (_paused || !IsTreeVisible()) return false;
        if (!_determinate) return !_reduced;
        return _animating;
    }

    private void SyncClock()
    {
        if (_determinate && _animating) Advance();
        if (!ShouldRunClock())
        {
            if (_frozenAt == default && _started != default) _frozenAt = DateTime.UtcNow;
            _timer?.Stop();
            return;
        }
        if (_started == default) _started = DateTime.UtcNow;
        else if (_frozenAt != default)
        {
            _started += DateTime.UtcNow - _frozenAt;
            _frozenAt = default;
        }
        _timer ??= new FrameTimer(this, () =>
        {
            if (!ShouldRunClock()) { _timer?.Stop(); return; }
            Advance(); InvalidateVisual();
            if (_determinate && !_animating) _timer?.Stop();
        });
        _timer.Start();
    }

    private void Advance()
    {
        if (!_animating) return;
        double elapsed = Math.Clamp((DateTime.UtcNow - _changed).TotalMilliseconds / 400, 0, 1), t = Curve.Ease(elapsed);
        _arc = _fromArc + (_targetArc - _fromArc) * t;
        _track = _fromTrack + (_targetTrack - _fromTrack) * t;
        _offset = _fromOffset + (_targetOffset - _fromOffset) * t;
        if (elapsed >= 1) _animating = false;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_determinate)
        {
            DrawArc(context, Track, -Math.PI / 2 + _offset * 2 * Math.PI, _track);
            DrawArc(context, Foreground, -Math.PI / 2, _arc);
            return;
        }
        double progress = _reduced || _started == default
            ? 0
            : ((_frozenAt != default ? _frozenAt : DateTime.UtcNow) - _started).TotalMilliseconds % 6000 / 6000;
        double step = Math.Floor(progress * 4) + Math.Min(1, progress * 20 % 5);
        double sweep = _reduced ? .75 : progress <= .5 ? .1 + 1.54 * progress :
            .87 - .77 * MotionClock.Bezier(.2, 0, 0, 1).Ease((progress - .5) * 2);
        double start = _reduced ? -Math.PI / 2 : (progress * 1080 + step * 90) * Math.PI / 180;
        DrawArc(context, Foreground, start, sweep);
    }

    private void DrawArc(DrawingContext context, IBrush? brush, double start, double sweep)
    {
        if (brush is null) return;
        double radius = (Math.Min(Bounds.Width, Bounds.Height) - _stroke) / 2;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        Point At(double angle) => new(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
        var pen = new Pen(brush, _stroke, lineCap: PenLineCap.Round);
        if (sweep >= 1) { context.DrawEllipse(null, pen, center, radius, radius); return; }
        if (sweep <= 0) { context.DrawEllipse(brush, null, At(start), _stroke / 2, _stroke / 2); return; }
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(At(start), false);
            path.ArcTo(At(start + sweep * 2 * Math.PI), new Size(radius, radius), 0, sweep > .5, SweepDirection.Clockwise);
            path.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }
}
