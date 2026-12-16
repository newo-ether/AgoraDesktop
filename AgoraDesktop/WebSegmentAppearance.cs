using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// SegmentAppearance claims its session key outside this draw-only wrapper.
public sealed class WebSegmentAppearance : Decorator
{
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly bool _opaque, _reduced;
    private readonly bool _entering;
    private DateTime? _started;
    private FrameTimer? _clock;

    public WebSegmentAppearance(Control child, bool entering, bool opaque, bool reduced)
    {
        Child = child; _entering = entering; _opaque = opaque; _reduced = reduced;
        RenderTransform = _scale; RenderTransformOrigin = RelativePoint.Center;
        if (entering)
        {
            Opacity = opaque ? 1 : 0;
            _scale.ScaleX = _scale.ScaleY = reduced ? 1 : .9;
        }
        AttachedToVisualTree += (_, _) => Resume();
        DetachedFromVisualTree += (_, _) => _clock?.Stop();
    }

    private void Resume()
    {
        if (!_entering || _started is not null && (DateTime.UtcNow - _started.Value).TotalMilliseconds >= 420)
        { Opacity = 1; _scale.ScaleX = _scale.ScaleY = 1; return; }
        _started ??= DateTime.UtcNow;
        _clock?.Stop();
        var ease = MotionClock.LinearOutSlowIn;
        void Paint()
        {
            double progress = Math.Clamp((DateTime.UtcNow - _started.Value).TotalMilliseconds / 420, 0, 1);
            Opacity = _opaque ? 1 : progress;
            _scale.ScaleX = _scale.ScaleY = _reduced ? 1 : .9 + .1 * ease.Ease(progress);
            if (progress >= 1) _clock?.Stop();
        }
        _clock = new FrameTimer(this, Paint);
        Paint(); _clock.Start();
    }
}
