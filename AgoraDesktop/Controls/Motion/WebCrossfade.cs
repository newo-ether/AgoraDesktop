using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace AgoraDesktop;

// Compose Crossfade(tween(250)): the outgoing child fades out while the incoming one fades in.
// A null swap finishes immediately, matching an empty branch of the Crossfade content lambda.
public sealed class WebCrossfade : Panel
{
    private readonly int _duration;
    private Control? _current;
    private Control? _outgoing;
    private FrameTimer? _clock;
    public Control? Current => _current;
    public bool IsTransitioning => _outgoing is not null;

    public WebCrossfade(Control? initial = null, int durationMs = 250)
    {
        _duration = durationMs;
        if (initial is null) return;
        _current = initial;
        Children.Add(initial);
    }

    public void Update(Control? content, bool crossfade = true)
    {
        if (ReferenceEquals(content, _current)) return;
        _clock?.Stop();
        if (_outgoing is not null) { Children.Remove(_outgoing); _outgoing = null; }
        var previous = _current;
        _current = content;
        if (previous is not null) Children.Remove(previous);
        if (content is not null && !Children.Contains(content)) { content.Opacity = 1; Children.Add(content); }
        if (!crossfade || _duration <= 0 || previous is null || content is null) return;
        AutomationProperties.SetAccessibilityView(previous, AccessibilityView.Raw);
        previous.IsHitTestVisible = false;
        previous.Opacity = 1;
        Children.Insert(0, previous);
        _outgoing = previous;
        content.Opacity = 0;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _clock = new FrameTimer(this, () =>
        {
            double progress = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / _duration);
            if (_current is not null) _current.Opacity = progress;
            if (_outgoing is not null) _outgoing.Opacity = 1 - progress;
            if (progress < 1) return;
            _clock?.Stop();
            if (_outgoing is not null) Children.Remove(_outgoing);
            _outgoing = null;
        });
        _clock.Start();
    }
}
