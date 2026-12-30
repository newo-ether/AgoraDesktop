using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace AgoraDesktop;

// Compose Crossfade(tween(250)): the outgoing child fades out while the incoming one fades in.
// A null swap finishes immediately, matching an empty branch of the Crossfade content lambda.
public sealed class ContentCrossfade : CrossfadeSurface
{
    private readonly Panel _layers = new();
    private readonly int _duration;
    private Control? _current;
    private Control? _outgoing;
    private FrameTimer? _clock;
    public Control? Current => _current;
    public bool IsTransitioning => _outgoing is not null;

    public ContentCrossfade(Control? initial = null, int durationMs = 250)
    {
        Child = _layers;
        _duration = durationMs;
        DetachedFromVisualTree += (_, _) => Finish();
        if (initial is null) return;
        _current = initial;
        _layers.Children.Add(initial);
    }

    public void Update(Control? content, bool crossfade = true)
    {
        if (ReferenceEquals(content, _current)) return;
        Finish();
        var previous = _current;
        _current = content;
        if (content != null)
        {
            content.Opacity = 1;
            _layers.Children.Add(content);
        }
        if (!crossfade || _duration <= 0 || previous == null || content == null || !IsLoaded)
        {
            if (previous != null) _layers.Children.Remove(previous);
            return;
        }
        _previousHit = previous.IsHitTestVisible;
        _previousView = AutomationProperties.GetAccessibilityView(previous);
        AutomationProperties.SetAccessibilityView(previous, AccessibilityView.Raw);
        previous.IsHitTestVisible = false;
        previous.Opacity = 1;
        _outgoing = previous;
        content.Opacity = 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _clock = new FrameTimer(this, () =>
        {
            double progress = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / _duration);
            if (_current is not null) _current.Opacity = progress;
            if (_outgoing is not null) _outgoing.Opacity = 1 - progress;
            if (progress < 1) return;
            Finish();
        });
        _clock.Start();
    }

    private bool _previousHit;
    private AccessibilityView _previousView;

    private void Finish()
    {
        _clock?.Stop();
        if (_current != null) _current.Opacity = 1;
        if (_outgoing == null) return;
        _layers.Children.Remove(_outgoing);
        _outgoing.IsHitTestVisible = _previousHit;
        AutomationProperties.SetAccessibilityView(_outgoing, _previousView);
        _outgoing = null;
    }
}
