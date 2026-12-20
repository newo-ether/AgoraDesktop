using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AgoraDesktop;

// Desktop navigation keeps both pages in place. Only the new page accepts input.
internal sealed class MaterialPageFade
{
    private readonly FrameTimer timer;
    private readonly Avalonia.Animation.Easings.SplineEasing ease = MotionClock.Standard;
    private long start;
    private bool opaqueCover;
    private Control? previous, current;
    private Action<double>? onFrame;
    private Action? completed;
    public bool IsRunning => timer.IsEnabled;

    public MaterialPageFade(Visual owner) => timer = new FrameTimer(owner, Tick);

    public void Start(Control oldPage, Control newPage, Action finish, Action<double>? frame = null)
    {
        Finish();
        previous = oldPage;
        current = newPage;
        completed = finish;
        onFrame = frame;
        // Full settings pages have their own opaque background. Keeping the old
        // page solid under the fading new group gives exact linear weights while
        // retaining native scrolling and virtualized content.
        opaqueCover = newPage is DesktopSettingsPage { Background: ISolidColorBrush { Color.A: 255, Opacity: 1 } };
        RenderOptions.SetRequiresFullOpacityHandling(current, true);
        RenderOptions.SetRequiresFullOpacityHandling(previous, true);
        previous.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(previous, KeyboardNavigationMode.None);
        current.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(current, KeyboardNavigationMode.Continue);
        Draw(0);
        start = Stopwatch.GetTimestamp();
        timer.Start();
    }

    private void Tick()
    {
        double t = Stopwatch.GetElapsedTime(start).TotalMilliseconds / 250;
        if (t >= 1) Finish();
        else Draw(ease.Ease(t));
    }

    private void Draw(double progress)
    {
        if (previous != null) previous.Opacity = opaqueCover && progress < 1 ? 1 : 1 - progress;
        if (current != null) current.Opacity = progress;
        onFrame?.Invoke(progress);
    }

    public void Finish()
    {
        if (current == null) return;
        timer.Stop();
        Draw(1);
        var done = completed;
        completed = null;
        onFrame = null;
        current = previous = null;
        done?.Invoke();
    }
}
