using System;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

// Thinking's two Settings expansions share Android's 400ms top-anchored height and opacity tween.
internal sealed class DesktopSettingsReveal : Decorator
{
    private readonly bool reduced, vertical;
    private readonly FrameTimer clock;
    private double progress, from, target;
    private DateTime started;
    public bool IsTransitioning => clock.IsEnabled;

    public DesktopSettingsReveal(Control child, bool expanded, bool reduced, bool vertical = false)
    {
        Child = child; this.reduced = reduced; this.vertical = vertical; ClipToBounds = true;
        progress = target = expanded ? 1 : 0; Opacity = vertical && !reduced ? 1 : progress; IsHitTestVisible = expanded;
        if (vertical) IsVisible = expanded;
        clock = new FrameTimer(this, () =>
        {
            double elapsed = (DateTime.UtcNow - started).TotalMilliseconds;
            double fraction = Math.Clamp(elapsed / (vertical && reduced ? 150 : 400), 0, 1);
            double t = fraction * 9;
            double ease = vertical && !reduced ? 1 - (1 + t) * Math.Exp(-t) : MotionClock.Standard.Ease(fraction);
            progress = fraction >= 1 ? target : from + (target - from) * ease;
            if (!vertical || reduced) Opacity = progress;
            InvalidateMeasure();
            if (fraction >= 1)
            {
                clock!.Stop();
                if (vertical) IsVisible = target > 0;
            }
        });
        DetachedFromVisualTree += (_, _) => clock.Stop();
    }

    public void SetExpanded(bool expanded)
    {
        double next = expanded ? 1 : 0;
        if (target == next) return;
        target = next; IsHitTestVisible = expanded;
        if (vertical) IsVisible = true;
        if (!vertical && reduced) { progress = next; Opacity = progress; InvalidateMeasure(); return; }
        from = progress; started = DateTime.UtcNow; clock.Start();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Child!.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return new Size(Child.DesiredSize.Width, Child.DesiredSize.Height * (vertical && reduced ? 1 : progress));
    }
    protected override Size ArrangeOverride(Size finalSize)
    {
        double top = vertical && !reduced ? finalSize.Height - Child!.DesiredSize.Height : 0;
        Child!.Arrange(new Rect(0, top, finalSize.Width, Child.DesiredSize.Height));
        return finalSize;
    }
}
