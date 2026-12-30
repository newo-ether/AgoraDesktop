using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class DrawerEdgeFade(Visual clock, ScrollViewer DrawerScroll)
{
    private FrameTimer? _drawerFade;
    private double _drawerTop, _drawerBottom;
    internal void Stop() => _drawerFade?.Stop();

    internal void Update()
    {
        if (DrawerScroll is null) return;
        _drawerFade?.Stop();
        double topTarget = DrawerScroll.Offset.Y <= 2 ? 0 : 1;
        double bottomTarget = DrawerScroll.Extent.Height - DrawerScroll.Viewport.Height - DrawerScroll.Offset.Y <= 2 ? 0 : 1;
        double topFrom = _drawerTop, bottomFrom = _drawerBottom;
        var started = DateTime.UtcNow;
        var ease = MotionClock.Standard;
        void Paint(double progress)
        {
            _drawerTop = topFrom + (topTarget - topFrom) * progress;
            _drawerBottom = bottomFrom + (bottomTarget - bottomFrom) * progress;
            double edge = Math.Min(.5, 40 / Math.Max(1, DrawerScroll.Bounds.Height));
            DrawerScroll.OpacityMask = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative), GradientStops = new GradientStops {
                    new GradientStop(Color.FromArgb((byte)Math.Round(255 * (1 - _drawerTop)), 0, 0, 0), 0),
                    new GradientStop(Colors.Black, edge), new GradientStop(Colors.Black, 1 - edge),
                    new GradientStop(Color.FromArgb((byte)Math.Round(255 * (1 - _drawerBottom)), 0, 0, 0), 1) } };
        }
        _drawerFade = new FrameTimer(clock, () =>
        {
            double elapsed = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / 200);
            Paint(ease.Ease(elapsed));
            if (elapsed >= 1) _drawerFade?.Stop();
        });
        _drawerFade.Start();
    }
}
