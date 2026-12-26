using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

/// <summary>
/// The composer controls capsule, ported from Compose's ComposerControlGroup layout: the idle
/// capsule hugs its controls but stops short of the microphone reserve; a live capture stretches
/// the capsule to its full width while a moving rounded clip reveals the recording overlay.
/// Children order: [0] pill surface, [1] idle controls, [2] recording overlay, [3] shared attach/cancel ink.
/// </summary>
public sealed class ComposerCapsuleHost : Panel
{
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<ComposerCapsuleHost, double>(nameof(Progress));
    // Footprint of the trailing microphone button that the idle capsule must not slide under.
    public static readonly StyledProperty<double> ReserveProperty =
        AvaloniaProperty.Register<ComposerCapsuleHost, double>(nameof(Reserve));
    // Difference between the stretched capsule's gap to send and the microphone's gap to send.
    public static readonly StyledProperty<double> InsetProperty =
        AvaloniaProperty.Register<ComposerCapsuleHost, double>(nameof(Inset), 12);

    private const double CapsuleRadius = 24;

    private readonly RectangleGeometry clip = new(new Rect(), CapsuleRadius, CapsuleRadius);

    static ComposerCapsuleHost()
    {
        AffectsMeasure<ComposerCapsuleHost>(ReserveProperty, InsetProperty);
        AffectsArrange<ComposerCapsuleHost>(ProgressProperty);
    }

    public double Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public double Reserve { get => GetValue(ReserveProperty); set => SetValue(ReserveProperty, value); }
    public double Inset { get => GetValue(InsetProperty); set => SetValue(InsetProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 0 : Math.Max(0, availableSize.Width);
        double height = double.IsInfinity(availableSize.Height) ? 48 : Math.Max(0, availableSize.Height);
        double full = Math.Max(0, width - Inset);
        double idleMax = Math.Max(0, width - Reserve);
        if (Children.Count > 0) Children[0].Measure(new Size(full, height));
        if (Children.Count > 1) Children[1].Measure(new Size(idleMax, height));
        if (Children.Count > 2) Children[2].Measure(new Size(full, height));
        if (Children.Count > 3) Children[3].Measure(new Size(18, 18));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = Math.Max(0, finalSize.Width), height = finalSize.Height;
        double full = Math.Max(0, width - Inset);
        double idleMax = Math.Max(0, width - Reserve);
        double idle = Children.Count > 1 ? Math.Min(Children[1].DesiredSize.Width, idleMax) : full;
        double progress = Math.Clamp(Progress, 0, 1);
        double capsule = Math.Round(idle + (full - idle) * progress);
        capsule = Math.Clamp(capsule, idle, Math.Max(idle, full));
        if (Children.Count > 0) Children[0].Arrange(new Rect(0, 0, capsule, height));
        if (Children.Count > 1) Children[1].Arrange(new Rect(0, 0, idle, height));
        if (Children.Count > 2) Children[2].Arrange(new Rect(0, 0, full, height));
        // Both 32px hit regions start at x=8. Paint the glyph once above their fades.
        if (Children.Count > 3) Children[3].Arrange(new Rect(15, (height - 18) / 2, 18, 18));
        var bounds = new Rect(0, 0, capsule, height);
        if (clip.Rect != bounds) clip.Rect = bounds;
        Clip = clip;
        return finalSize;
    }
}
