using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// SettingsStatsComponents.kt: a figure that has not arrived yet sits in a solid capsule filled
// with surfaceContainerHighest while a slightly brighter band sweeps across it every 1100ms.
// The band holds still when continuous motion is off.
internal static class MaterialShimmer
{
    private const double Period = 1100;
    private const double Travel = 1.56;
    private const double BandFraction = .56;

    internal static Border Placeholder(double width, double height, bool reduced, string? name = null)
    {
        var capsule = Capsule(height, reduced, name);
        capsule.Width = width;
        return capsule;
    }

    internal static Control Fill(double fraction, double height, bool reduced, string? name = null)
    {
        var host = new Panel { Height = height };
        var capsule = Capsule(height, reduced, name);
        host.Children.Add(capsule);
        host.SizeChanged += (_, _) => capsule.Width = Math.Max(0, host.Bounds.Width * fraction);
        return host;
    }

    private static Border Capsule(double height, bool reduced, string? name)
    {
        var capsule = new Border
        {
            Height = height,
            CornerRadius = new CornerRadius(height / 2),
            ClipToBounds = true,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (name is not null) capsule.Name = name;
        capsule.Bind(Border.BackgroundProperty, capsule.GetResourceObservable("SurfaceHighest"));
        if (reduced) return capsule;

        var band = new Border
        {
            Opacity = .09,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false,
            OpacityMask = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Colors.Transparent, 0),
                    new GradientStop(Colors.White, .5),
                    new GradientStop(Colors.Transparent, 1)
                }
            }
        };
        band.Bind(Border.BackgroundProperty, band.GetResourceObservable("OnSurface"));
        var offset = new TranslateTransform();
        band.RenderTransform = offset;
        capsule.Child = band;
        long start = Stopwatch.GetTimestamp();
        var timer = new FrameTimer(capsule, () =>
        {
            double phase = Stopwatch.GetElapsedTime(start).TotalMilliseconds % Period / Period;
            offset.X = (phase * Travel - (Travel - 1)) * capsule.Bounds.Width;
        });
        capsule.SizeChanged += (_, _) => band.Width = BandFraction * capsule.Bounds.Width;
        void SyncMotion()
        {
            if (capsule.IsVisible && TopLevel.GetTopLevel(capsule) != null) timer.Start();
            else timer.Stop();
        }
        capsule.AttachedToVisualTree += (_, _) => SyncMotion();
        capsule.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty) SyncMotion();
        };
        capsule.DetachedFromVisualTree += (_, _) => timer.Stop();
        return capsule;
    }
}
