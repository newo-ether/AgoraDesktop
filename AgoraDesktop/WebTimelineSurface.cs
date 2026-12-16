using System;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;

namespace AgoraDesktop;

// The retained Timeline Surface owns its four radii through streaming reparenting.
public sealed class WebTimelineSurface : Border
{
    private CornerRadius _target, _from;
    private bool _initialized;
    private DateTime _started;
    private FrameTimer? _clock;
    private readonly SplineEasing _ease = MotionClock.Standard;

    public WebTimelineSurface()
    {
        Name = "InfoCardSurface";
        ClipToBounds = true;
        AttachedToVisualTree += (_, _) =>
        {
            if (_clock is not null && CornerRadius != _target) { Paint(); _clock.Start(); }
        };
        DetachedFromVisualTree += (_, _) => _clock?.Stop();
    }

    public void SetCorners(CornerRadius target, bool reduced)
    {
        if (_initialized && target == _target) return;
        _target = target;
        _clock?.Stop();
        if (!_initialized || reduced)
        {
            _initialized = true; Draw(target); return;
        }
        _from = CornerRadius; _started = DateTime.UtcNow;
        _clock = new FrameTimer(this, Paint);
        _clock.Start();
    }

    private void Paint()
    {
        double progress = Math.Min(1, (DateTime.UtcNow - _started).TotalMilliseconds / 240);
        double value = _ease.Ease(progress);
        double Radius(double start, double end) => Math.Clamp(start + (end - start) * value, 5, 24);
        Draw(new CornerRadius(Radius(_from.TopLeft, _target.TopLeft), Radius(_from.TopRight, _target.TopRight),
            Radius(_from.BottomRight, _target.BottomRight), Radius(_from.BottomLeft, _target.BottomLeft)));
        if (progress >= 1) { Draw(_target); _clock?.Stop(); }
    }

    private void Draw(CornerRadius corners)
    {
        CornerRadius = corners;
        if (Child is WebInfoItem item) item.CornerRadius = corners;
    }
}
