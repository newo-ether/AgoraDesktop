using Avalonia.Animation.Easings;

namespace AgoraDesktop;

// Material and WebUI curves shared by frame-driven transitions.
internal static class MotionClock
{
    // Avalonia 12.1.2's four-argument SplineEasing constructor copies y2 into
    // Y1. Set the properties explicitly to preserve both CSS control points.
    public static SplineEasing Bezier(double x1, double y1, double x2, double y2) =>
        new() { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 };

    public static SplineEasing Standard => Bezier(.4, 0, .2, 1);
    public static SplineEasing LinearOutSlowIn => Bezier(0, 0, .2, 1);
}
