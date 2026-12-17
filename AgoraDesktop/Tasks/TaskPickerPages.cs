using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// Only the current page handles input. Keep at most one outgoing page, even during rapid paging.
internal sealed class TaskPickerPages : Grid
{
    private readonly bool reduced;
    private readonly FrameTimer timer;
    private readonly Avalonia.Animation.Easings.SplineEasing ease = MotionClock.Standard;
    private long started;
    private Action<double>? update;

    public TaskPickerPages(bool reduced)
    {
        this.reduced = reduced;
        ClipToBounds = true;
        timer = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => Finish();
    }

    public void Show(Control page, int direction, Action<double>? onFrame = null)
    {
        Finish();
        if (reduced || Children.Count == 0)
        {
            Children.Clear();
            Children.Add(page);
            onFrame?.Invoke(1);
            return;
        }
        var old = Children[0];
        old.IsHitTestVisible = false;
        Avalonia.Input.KeyboardNavigation.SetTabNavigation(old, Avalonia.Input.KeyboardNavigationMode.None);
        var outgoing = new TranslateTransform();
        var incoming = new TranslateTransform();
        old.RenderTransform = outgoing;
        page.RenderTransform = incoming;
        Children.Add(page);
        update = t =>
        {
            outgoing.X = -direction * 36 * t;
            incoming.X = direction * 36 * (1 - t);
            old.Opacity = 1 - t;
            page.Opacity = t;
            onFrame?.Invoke(t);
        };
        update(0);
        started = Stopwatch.GetTimestamp();
        timer.Start();
    }

    private void Tick()
    {
        double t = Stopwatch.GetElapsedTime(started).TotalMilliseconds / 220;
        if (t >= 1) Finish();
        else update?.Invoke(ease.Ease(t));
    }

    public void Finish()
    {
        if (update is null) return;
        timer.Stop();
        update(1);
        update = null;
        Children.RemoveAt(0);
    }
}
