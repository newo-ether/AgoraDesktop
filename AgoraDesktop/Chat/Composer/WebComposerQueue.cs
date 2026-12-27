using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace AgoraDesktop;

// ComposerStatusColumn keys the whole stack by ordered IDs. Measure both snapshots
// at full height so only the space reserved above the text field changes size.
public sealed class WebComposerQueue : Panel
{
    private sealed class Layer(string[] ids) : StackPanel
    {
        public readonly string[] Ids = ids;
        private double _from;
        private long _start;

        public void Fade(bool entering)
        {
            _from = Opacity;
            _start = 0;
            IsHitTestVisible = IsEnabled = entering;
            ZIndex = entering ? 1 : 0;
            AutomationProperties.SetAccessibilityView(this, entering ? AccessibilityView.Default : AccessibilityView.Raw);
        }

        public bool Advance(long now)
        {
            if (_start == 0) _start = now;
            var progress = Math.Min(1, Stopwatch.GetElapsedTime(_start, now).TotalMilliseconds / (IsEnabled ? 180 : 140));
            Opacity = IsEnabled ? _from + (1 - _from) * progress : _from * (1 - progress);
            return progress < 1;
        }
    }

    private readonly FrameTimer _frames;
    private readonly Avalonia.Animation.Easings.SplineEasing _ease = MotionClock.Standard;
    private Layer? _current;
    private long _started;
    private double _from, _target, _height;
    private bool _reduced, _pendingLayout;

    public WebComposerQueue()
    {
        _frames = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) =>
        {
            _frames.Stop();
            for (int i = Children.Count - 1; i >= 0; i--)
                if (Children[i] != _current) Children.RemoveAt(i);
            if (_current != null) _current.Opacity = 1;
            _height = _target;
        };
    }

    internal StackPanel? Current => _current;

    internal void Reset()
    {
        _frames.Stop();
        _current = null;
        _pendingLayout = false;
        _height = _target = _from = 0;
        Children.Clear();
        InvalidateMeasure();
    }

    internal void SetReducedMotion(bool reduced)
    {
        _reduced = reduced;
        if (reduced && _height != _target)
        {
            _height = _target;
            InvalidateMeasure();
        }
    }

    internal StackPanel? Present(string[] ids)
    {
        if (_current != null && _current.Ids.SequenceEqual(ids)) return _current;
        _current?.Fade(false);
        _current = null;
        if (ids.Length != 0)
        {
            // A -> B -> A may return to a still-fading layer.
            _current = Children.OfType<Layer>().FirstOrDefault(layer => layer.Ids.SequenceEqual(ids));
            if (_current == null)
            {
                _current = new Layer(ids) { Opacity = 0 };
                Children.Add(_current);
            }
            _current.Fade(true);
        }
        _pendingLayout = true;
        InvalidateMeasure();
        return _current;
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(available.Width, double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
        }
        double natural = _current?.DesiredSize.Height ?? 0;
        if (_target != natural)
        {
            _from = _height;
            _target = natural;
            _started = 0;
            if (_reduced || !IsLoaded) _height = natural;
            else _frames.Start();
        }
        if (_pendingLayout)
        {
            _pendingLayout = false;
            _frames.Start();
        }
        return new Size(width, _height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
        {
            var height = child.DesiredSize.Height;
            child.Arrange(new Rect(0, finalSize.Height - height, finalSize.Width, height));
        }
        return finalSize;
    }

    private void Tick()
    {
        // The first frame after measuring owns both clocks. Processing a receipt and
        // building a new stack must not consume the outgoing layer's fade budget.
        if (_pendingLayout) return;
        var now = Stopwatch.GetTimestamp();
        bool fading = false;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            var layer = (Layer)Children[i];
            if (layer.Advance(now)) fading = true;
            else if (layer != _current) Children.RemoveAt(i);
        }
        if (_height != _target)
        {
            if (_started == 0) _started = now;
            var progress = Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds / 220;
            _height = progress >= 1 ? _target : _from + (_target - _from) * _ease.Ease(progress);
            InvalidateMeasure();
        }
        if (!fading && _height == _target) _frames.Stop();
    }
}
