using System;
using System.Diagnostics;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// SettingsTwoPane uses a category crossfade. GuardedAnimatedContent slides
// narrow destinations and nested editors with a low-bouncy, low-stiffness spring.
public sealed class DesktopSettingsNavigation : Panel
{
    private readonly Dictionary<string, double> positions = new(StringComparer.Ordinal);
    private bool crossfade, spatial;
    private int direction;
    private double Duration => crossfade ? .25 : spatial ? .72 : .3;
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

    public void Navigate(DesktopSettingsPage? page, bool forward, Action? completed = null, bool crossfade = false)
    {
        if (ReferenceEquals(target, page)) return;
        if (target?.ScrollKey is { } key) positions[key] = target.Viewport.Offset.Y;
        this.crossfade = crossfade && target?.TwoPane == true;
        spatial = !this.crossfade && !reduced();
        direction = forward ? 1 : -1;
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
            if (page.ScrollKey is { } path && positions.TryGetValue(path, out var y) && y > 0)
            {
                // Wait for the first populated layout (instruction files load asynchronously).
                void Restore(object? sender, EventArgs args)
                {
                    if (ReferenceEquals(target, page) && page.Body.Children.Count == 0) return;
                    page.LayoutUpdated -= Restore;
                    if (ReferenceEquals(target, page)) page.Viewport.Offset = new Vector(0, Math.Min(y, Math.Max(0, page.Viewport.Extent.Height - page.Viewport.Viewport.Height)));
                }
                page.LayoutUpdated += Restore;
            }
            Dispatcher.UIThread.Post(() => { if (ReferenceEquals(target, page) && page.Back.IsVisible) page.Back.Focus(); }, DispatcherPriority.Loaded);
        }
        if (outgoing is null)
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
        double eased = Curve.Ease(Math.Clamp(elapsed / (crossfade ? .25 : .3), 0, 1));
        if (target is not null) target.Opacity = eased;
        if (outgoing is not null) outgoing.Opacity = 1 - eased;
        if (!spatial || target == null || outgoing == null) return;
        // Solve the zero-initial-velocity spring (damping .75, stiffness 200).
        double decay = .75 * Math.Sqrt(200), omega = Math.Sqrt(200 - decay * decay);
        double rest = Math.Exp(-decay * elapsed) * (Math.Cos(omega * elapsed) + decay / omega * Math.Sin(omega * elapsed));
        double distance = Bounds.Width * .75 * direction;
        void Place(DesktopSettingsPage view, double x, double scale)
        {
            view.RenderTransformOrigin = RelativePoint.Center;
            view.RenderTransform = new MatrixTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(x, 0));
        }
        Place(target, distance * rest, 1 - .06 * rest);
        Place(outgoing, -distance * (1 - rest), .94 + .06 * rest);
        outgoing.Opacity = Math.Clamp(rest, 0, 1);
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