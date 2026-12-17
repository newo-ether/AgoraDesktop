using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed class GenerationDot : Ellipse
{
    public GenerationDot(bool reducedMotion)
    {
        Width = Height = 11;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        this.Bind(FillProperty, this.GetResourceObservable("OnSurface"));
        if (reducedMotion) return;
        var transform = new ScaleTransform(.55, .55);
        RenderTransform = transform;
        RenderTransformOrigin = RelativePoint.Center;
        var easing = MotionClock.Standard;
        var start = DateTime.UtcNow;
        var timer = new FrameTimer(this, () =>
        {
            double cycle = (DateTime.UtcNow - start).TotalMilliseconds / 1000;
            double progress = cycle % 2;
            if (progress > 1) progress = 2 - progress;
            transform.ScaleX = transform.ScaleY = .55 + .75 * easing.Ease(progress);
        });
        AttachedToVisualTree += (_, _) => timer.Start();
        DetachedFromVisualTree += (_, _) => timer.Stop();
    }
}
