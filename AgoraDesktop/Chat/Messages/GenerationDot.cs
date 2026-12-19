using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public sealed class GenerationDot : Ellipse
{
    private readonly List<Visual> _watchedVisuals = new();
    private readonly FrameTimer? _timer;
    private bool _attached;

    public bool IsClockRunning => _timer?.IsEnabled == true;

    public GenerationDot(bool reducedMotion)
    {
        Width = Height = 11;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        this.Bind(FillProperty, this.GetResourceObservable("OnSurface"));
        if (reducedMotion) return;
        var transform = new ScaleTransform(.55, .55);
        RenderTransform = transform;
        RenderTransformOrigin = RelativePoint.Center;
        var easing = MotionClock.Standard;
        var start = DateTime.UtcNow;
        _timer = new FrameTimer(this, () =>
        {
            if (!IsTreeVisible()) { _timer?.Stop(); return; }
            double cycle = (DateTime.UtcNow - start).TotalMilliseconds / 1000;
            double progress = cycle % 2;
            if (progress > 1) progress = 2 - progress;
            transform.ScaleX = transform.ScaleY = .55 + .75 * easing.Ease(progress);
        });
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            WatchVisibility();
            SyncClock();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            UnwatchVisibility();
            _timer.Stop();
        };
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

    private void SyncClock()
    {
        if (IsTreeVisible()) _timer?.Start();
        else _timer?.Stop();
    }
}
