using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AgoraDesktop;

// A zero-height paint layer: the56px spinner slot never participates in the message column.
public sealed class MessagePageProgress : Panel
{
    private readonly bool older;
    private readonly MaterialCircularProgress spinner;
    private FrameTimer? fade;
    private DateTime started;
    private double from;
    public bool Active { get; private set; }

    public MessagePageProgress(bool older, bool reduced)
    {
        this.older = older;
        Name = older ? "OlderPageProgress" : "NewerPageProgress";
        IsHitTestVisible = false;
        IsVisible = false;
        Opacity = 0;
        spinner = new MaterialCircularProgress(32, 3, reduced) { IsPaused = true };
        spinner.Bind(MaterialCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary"));
        Children.Add(spinner);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        DetachedFromVisualTree += (_, _) => { fade?.Stop(); spinner.IsPaused = true; };
    }

    public void SetActive(bool active)
    {
        if (Active == active) return;
        Active = active;
        fade?.Stop();
        from = Opacity; started = DateTime.UtcNow;
        if (active) IsVisible = true;
        spinner.IsPaused = !active;
        AutomationProperties.SetAccessibilityView(this, active ? AccessibilityView.Content : AccessibilityView.Raw);
        AutomationProperties.SetName(this, active ? UiText.Get("Loading") : "");
        fade = new FrameTimer(this, () =>
        {
            double t = Math.Clamp((DateTime.UtcNow - started).TotalMilliseconds / 180, 0, 1);
            Opacity = from + ((Active ? 1 : 0) - from) * t;
            if (t < 1) return;
            fade?.Stop();
            if (!Active) IsVisible = false;
        });
        fade.Start();
    }

    public void Position(Control boundary, Visual host)
    {
        if (boundary.TranslatePoint(default, host) is not { } point) return;
        Margin = new Thickness(point.X, point.Y + (older ? 0 : boundary.Bounds.Height), 0, 0);
        Width = boundary.Bounds.Width;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        spinner.Measure(new Size(32, 32));
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        spinner.Arrange(new Rect(Math.Max(0, (finalSize.Width - 32) / 2), older ? -44 : 12, 32, 32));
        return new Size(finalSize.Width, 0);
    }
}
