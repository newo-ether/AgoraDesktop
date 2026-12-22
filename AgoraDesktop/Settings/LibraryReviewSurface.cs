using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

// The review keeps a single live form (including its selection and draft).
// A drawing of the previous view can fade out without retaining its buttons.
internal sealed class LibraryReviewSurface : Panel
{
    private readonly Control content;
    private readonly bool reduced;
    private readonly FrameTimer clock;
    private readonly Avalonia.Animation.Easings.SplineEasing ease = MotionClock.Standard;
    private TransitionPicture? previous;
    private long started;
    private double from, target, fraction;
    private bool changing;

    internal bool IsTransitioning => changing || clock.IsEnabled;

    internal LibraryReviewSurface(Control content, bool reduced)
    {
        this.content = content;
        this.reduced = reduced;
        ClipToBounds = true;
        Children.Add(content);
        clock = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => Finish();
    }

    internal void BeginChange()
    {
        if (reduced || !IsLoaded || Bounds.Height <= 0 || Bounds.Width <= 0 || changing) return;
        var picture = new TransitionPicture(this);
        Finish();
        previous = picture;
        Children.Add(picture);
        content.Opacity = 0;
        changing = true;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        content.Measure(availableSize);
        var desired = content.DesiredSize;
        if (previous is { } old) old.Measure(new Size(old.Width, old.Height));
        if (changing)
        {
            changing = false;
            from = Bounds.Height;
            fraction = 0;
            started = Stopwatch.GetTimestamp();
            clock.Start();
        }
        target = desired.Height;
        if (!clock.IsEnabled) return desired;
        return new Size(desired.Width, from + (target - from) * fraction);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        content.Arrange(new Rect(0, (finalSize.Height - target) / 2, finalSize.Width, target));
        if (previous is { } old)
            old.Arrange(new Rect((finalSize.Width - old.Width) / 2, (finalSize.Height - old.Height) / 2, old.Width, old.Height));
        return finalSize;
    }

    private double Progress => Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / 220);

    private void Tick()
    {
        double progress = Progress;
        if (progress >= 1) Finish();
        else
        {
            fraction = ease.Ease(progress);
            content.Opacity = fraction;
            if (previous != null) previous.Opacity = 1 - fraction;
        }
        InvalidateMeasure();
    }

    private void Finish()
    {
        clock.Stop();
        changing = false;
        content.Opacity = 1;
        if (previous == null) return;
        Children.Remove(previous);
        previous.Dispose();
        previous = null;
    }
}
