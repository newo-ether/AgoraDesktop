using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

// Like composer.js travel(), only the input and attachments change height.
// The queue and the action row remain at their intrinsic sizes.
public sealed class WebComposerTravel : Decorator
{
    private readonly FrameTimer _frames;
    private readonly Avalonia.Animation.Easings.SplineEasing _ease = MotionClock.Standard;
    private double _from, _target = double.NaN, _height;
    private long _started;
    private bool _expanded, _reduced;

    public WebComposerTravel()
    {
        _frames = new FrameTimer(this, InvalidateMeasure);
        DetachedFromVisualTree += (_, _) => Reset();
    }

    internal void SetReducedMotion(bool reduced)
    {
        if (_reduced == reduced) return;
        _reduced = reduced;
        Reset();
        InvalidateMeasure();
    }

    internal void SetExpanded(bool expanded)
    {
        Reset();
        _expanded = expanded;
        if (!expanded && Bounds.Height > 0)
            _height = _target = Bounds.Height;
        InvalidateMeasure();
    }

    private void Reset()
    {
        _frames.Stop();
        _target = double.NaN;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size natural = base.MeasureOverride(availableSize);
        if (_expanded || _reduced || !IsLoaded) return natural;
        if (double.IsNaN(_target))
            _target = _height = natural.Height;
        if (_target != natural.Height)
        {
            _from = _height;
            _target = natural.Height;
            _started = Stopwatch.GetTimestamp();
            if (Math.Abs(_target - _from) > .5) _frames.Start();
            else _frames.Stop();
        }
        if (!_frames.IsEnabled)
        {
            _height = _target;
            return natural;
        }
        double t = Math.Min(1, Stopwatch.GetElapsedTime(_started).TotalMilliseconds / 400);
        _height = _from + (_target - _from) * _ease.Ease(t);
        if (t >= 1) _frames.Stop();
        return new Size(natural.Width, _height);
    }
}
