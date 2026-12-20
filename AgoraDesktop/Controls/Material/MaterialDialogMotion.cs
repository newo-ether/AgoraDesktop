using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class MaterialDialogMotion
{
    private readonly Control owner, surface, scrim;
    private readonly bool reduced;
    private readonly TranslateTransform _translation = new();
    private FrameTimer? _motion;

    public MaterialDialogMotion(Control owner, Control surface, Control scrim, bool reduced)
    {
        this.owner = owner;
        this.surface = surface;
        this.scrim = scrim;
        this.reduced = reduced;
        surface.RenderTransform = _translation;
    }

    public void Stop() => _motion?.Stop();

    public void Animate(bool closing, Action? finish)
    {
        Stop();
        if (reduced) { surface.Opacity = scrim.Opacity = closing ? 0 : 1; _translation.Y = 0; finish?.Invoke(); return; }
        double fromAlpha = closing ? surface.Opacity : 0, fromY = closing ? _translation.Y : 20;
        double scrimAlpha = closing ? scrim.Opacity : 0;
        surface.Opacity = fromAlpha; scrim.Opacity = scrimAlpha; _translation.Y = fromY;
        var ease = closing ? MotionClock.Bezier(.3, 0, 1, 1) : MotionClock.Bezier(.2, 0, 0, 1);
        long started = Stopwatch.GetTimestamp();
        _motion = new FrameTimer(owner, () =>
        {
            double elapsed = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / (closing ? 150 : 220));
            double progress = ease.Ease(elapsed);
            surface.Opacity = fromAlpha + ((closing ? 0 : 1) - fromAlpha) * progress;
            scrim.Opacity = scrimAlpha + ((closing ? 0 : 1) - scrimAlpha) * progress;
            _translation.Y = fromY + ((closing ? -10 : 0) - fromY) * progress;
            if (elapsed < 1) return;
            Stop(); finish?.Invoke();
        });
        _motion.Start();
    }
}
