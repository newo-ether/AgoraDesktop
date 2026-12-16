using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// Settings page transitions are a 250 ms crossfade on the Material
// fast-out-slow-in curve. The shell fades the whole surface in and out when it
// opens and closes; this panel only crossfades the content pane when the
// category changes inside an already visible shell.
public sealed class DesktopSettingsNavigation : Panel
{
    private const double Duration = 0.25;
    private static readonly SplineEasing Curve = MotionClock.Standard;
    private DesktopSettingsPage? target, outgoing;
    private readonly Func<bool> reduced;
    private readonly FrameTimer timer;
    private double elapsed;
    private long last;
    private Action? completed;
    public bool IsTransitioning => timer.IsEnabled;

    public DesktopSettingsNavigation(Func<bool> reduced)
    {
        this.reduced = reduced;
        Name = "SettingsNavigation"; ClipToBounds = true;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Continue);
        timer = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => timer.Stop();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            target?.Back.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        };
    }

    public void Navigate(DesktopSettingsPage? page, bool forward, Action? completed = null)
    {
        timer.Stop();
        if (outgoing is not null) Children.Remove(outgoing);
        outgoing = target; target = page; this.completed = completed;
        if (outgoing is not null)
        {
            outgoing.IsHitTestVisible = false;
            KeyboardNavigation.SetTabNavigation(outgoing, KeyboardNavigationMode.None);
            outgoing.RenderTransform = null; outgoing.Opacity = 1;
        }
        if (page is not null)
        {
            page.RenderTransform = null;
            page.IsHitTestVisible = true;
            KeyboardNavigation.SetTabNavigation(page, KeyboardNavigationMode.Continue);
            Children.Add(page);
            Dispatcher.UIThread.Post(() => { if (ReferenceEquals(target, page) && page.Back.IsVisible) page.Back.Focus(); }, DispatcherPriority.Loaded);
        }
        if (reduced() || outgoing is null)
        {
            // First page of a freshly opened shell: the shell fade owns the
            // appearance, so snap the content instead of fading it twice.
            Finish();
            return;
        }
        page!.Opacity = 0;
        elapsed = 0;
        last = Stopwatch.GetTimestamp();
        Draw();
        timer.Start();
    }

    /// <summary>Aborts an in-flight crossfade; the shell close uses this.</summary>
    public void Cancel()
    {
        timer.Stop();
        if (outgoing is not null) { Children.Remove(outgoing); outgoing = null; }
        if (target is not null) Snap(target);
        completed = null;
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((double)(now - last) / Stopwatch.Frequency, 0, .05);
        last = now; elapsed += dt;
        Draw();
        if (elapsed < Duration) return;
        timer.Stop();
        Finish();
    }

    private void Draw()
    {
        double eased = reduced() ? 1 : Curve.Ease(Math.Clamp(elapsed / Duration, 0, 1));
        if (target is not null) target.Opacity = eased;
        if (outgoing is not null) outgoing.Opacity = 1 - eased;
    }

    private static void Snap(DesktopSettingsPage page)
    {
        page.RenderTransform = null; page.Opacity = 1;
        page.IsHitTestVisible = true;
    }

    private void Finish()
    {
        if (outgoing is not null) { Children.Remove(outgoing); outgoing = null; }
        if (target is not null) Snap(target);
        var action = completed; completed = null; action?.Invoke();
    }
}