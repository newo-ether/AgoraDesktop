using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// Mask only the clipped content. The scrollbar keeps its own hover and press styling.
internal static class HorizontalEdgeFade
{
    internal static void Attach(ScrollViewer viewport, double width = 40)
    {
        var left = new GradientStop(Colors.Black, 0);
        var leftEdge = new GradientStop(Colors.Black, 0);
        var rightEdge = new GradientStop(Colors.Black, 1);
        var right = new GradientStop(Colors.Black, 1);
        var mask = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = { left, leftEdge, rightEdge, right }
        };
        viewport.ScrollChanged += (_, e) => { if (e.Source == viewport) Update(); };
        viewport.SizeChanged += (_, _) => Update();
        viewport.TemplateApplied += (_, _) => Update();

        void Update()
        {
            if (viewport.Presenter is not Control presenter) return;
            double visible = viewport.Viewport.Width;
            double range = viewport.Extent.Width - visible;
            if (visible <= 0 || range <= 0)
            {
                if (presenter.OpacityMask == mask) presenter.OpacityMask = null;
                return;
            }
            double band = Math.Min(width, visible / 2);
            double x = Math.Clamp(viewport.Offset.X, 0, range);
            leftEdge.Offset = band / visible;
            rightEdge.Offset = 1 - leftEdge.Offset;
            left.Color = Ink(x / band);
            right.Color = Ink((range - x) / band);
            presenter.OpacityMask = mask;
        }

        static Color Ink(double distance) =>
            Color.FromArgb((byte)Math.Round(255 * (1 - Math.Clamp(distance, 0, 1))), 0, 0, 0);
    }
}
