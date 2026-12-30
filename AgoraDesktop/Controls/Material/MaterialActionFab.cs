using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Compose AnimatedActionFab. The parent reserves 56 DIP so the centre stays put during a press.
internal sealed class MaterialActionFab : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private readonly StackPanel row;
    private readonly TextBlock caption;
    private readonly MaterialIcon icon;
    private readonly Func<bool> reducedMotion;
    private readonly FrameTimer timer;
    private readonly ScaleTransform scale = new();
    private long last;
    private double travel, velocity;

    public MaterialActionFab(string geometry, Func<bool> reducedMotion)
    {
        this.reducedMotion = reducedMotion;
        Classes.Add("actionFab");
        ClipToBounds = false;
        Padding = new Thickness(16, 0);
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        icon = new MaterialIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(geometry) };
        caption = new TextBlock { FontSize = 14, FontWeight = FontWeight.Medium, MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        row = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, caption } };
        Content = row;
        timer = new FrameTimer(this, Tick);
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsPressedProperty && e.Property != IsEffectivelyEnabledProperty) return;
            if (!timer.IsEnabled) last = Stopwatch.GetTimestamp();
            if (!reducedMotion()) timer.Start();
            else Reset();
        };
        DetachedFromVisualTree += (_, _) => Reset();
        Apply();
    }

    public void SetLabel(string text, bool loading)
    {
        caption.Text = text;
        AutomationProperties.SetName(this, text);
        if (loading == (row.Children[0] is MaterialCircularProgress)) return;
        row.Children[0] = loading ? new MaterialCircularProgress(22, 2, reducedMotion()) : icon;
        row.Children[0].RenderTransform = scale;
    }

    private void Reset()
    {
        timer.Stop();
        travel = velocity = 0;
        Apply();
    }

    private void Tick()
    {
        var now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(last, now).TotalSeconds;
        last = now;
        double target = IsEffectivelyEnabled && IsPressed && !reducedMotion() ? 1 : 0;
        // Analytic damped spring, stiffness 400 and damping ratio 0.25.
        double omega = Math.Sqrt(375), decay = Math.Exp(-5 * dt);
        double sin = Math.Sin(omega * dt) / omega, cos = Math.Cos(omega * dt);
        double delta = travel - target;
        travel = target + decay * (delta * cos + (velocity + 5 * delta) * sin);
        velocity = decay * (velocity * cos - (5 * velocity + 400 * delta) * sin);
        if (Math.Abs(travel - target) < .001 && Math.Abs(velocity) < .02)
        {
            travel = target;
            velocity = 0;
            timer.Stop();
        }
        Apply();
    }

    private void Apply()
    {
        Width = 200 + 40 * travel;
        Height = Math.Min(56, 48 + 8 * travel);
        CornerRadius = new CornerRadius(Height / 2);
        row.Spacing = 10 + 6 * travel;
        scale.ScaleX = scale.ScaleY = 1 + .1 * travel;
        icon.RenderTransform = caption.RenderTransform = scale;
    }
}
