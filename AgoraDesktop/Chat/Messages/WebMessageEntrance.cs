using System;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// RowEntrance owns one 320ms alpha clock; checkpoint body replacement cannot replay it.
public sealed class WebMessageEntrance : Decorator
{
    private readonly bool _entering;
    private bool _opaque;
    private long? _started;
    private FrameTimer? _clock;
    private double _entranceOpacity = 1;
    public double BranchOpacity { get; private set; } = 1;

    // Exit, entrance and context dimming have independent clocks. In particular,
    // never drive a per-frame exit through the content's 240 ms theme transition.
    public void SetBranchOpacity(double value)
    {
        BranchOpacity = value;
        Opacity = _entranceOpacity * value;
    }

    private void SetEntranceOpacity(double value)
    {
        _entranceOpacity = value;
        Opacity = value * BranchOpacity;
    }

    public WebMessageEntrance(Control child, bool entering, bool opaque)
    {
        _entering = entering;
        Child = child;
        SetForceOpaque(opaque);
        SetEntranceOpacity(entering && !opaque ? 0 : 1);
        AttachedToVisualTree += (_, _) => Resume();
        DetachedFromVisualTree += (_, _) => _clock?.Stop();
    }

    public void SetForceOpaque(bool opaque)
    {
        _opaque = opaque;
        if (opaque) { _clock?.Stop(); SetEntranceOpacity(1); }
        else if (this.IsAttachedToVisualTree()) Resume();
    }

    private void Resume()
    {
        _clock?.Stop();
        if (!_entering || _opaque) { SetEntranceOpacity(1); return; }
        _started ??= System.Diagnostics.Stopwatch.GetTimestamp();
        void Paint()
        {
            double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_started.Value).TotalMilliseconds;
            SetEntranceOpacity(Math.Clamp(elapsed / 320, 0, 1));
            if (elapsed >= 320) _clock?.Stop();
        }
        Paint();
        if (_entranceOpacity == 1) return;
        _clock ??= new FrameTimer(this, Paint);
        _clock.Start();
    }
}
