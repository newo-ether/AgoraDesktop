using System.Runtime.InteropServices;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class PreviewShape
{
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern int XFree(nint p);
    [DllImport("libXext.so.6")] private static extern nint XShapeGetRectangles(nint display, nint window,
        int kind, out int count, out int ordering);
    internal static void CheckPreviewShape(HtmlCanvas canvas, Avalonia.Controls.Window window)
    {
        var display = XOpenDisplay(0);
        if (display == 0 || canvas.BrowserHost == 0) throw new InvalidOperationException();
        var rectangles = XShapeGetRectangles(display, canvas.BrowserHost, 0, out int count, out _);
        try
        {
            int width = (int)Math.Round(canvas.Bounds.Width * window.RenderScaling);
            int height = (int)Math.Round(canvas.Bounds.Height * window.RenderScaling);
            int radius = (int)Math.Round(24 * window.RenderScaling);
            bool Contains(int x, int y)
            {
                for (int i = 0; i < count; i++)
                {
                    int left = Marshal.ReadInt16(rectangles, i * 8);
                    int top = Marshal.ReadInt16(rectangles, i * 8 + 2);
                    if (x >= left && x < left + Marshal.ReadInt16(rectangles, i * 8 + 4) &&
                        y >= top && y < top + Marshal.ReadInt16(rectangles, i * 8 + 6)) return true;
                }
                return false;
            }
            Check(rectangles != 0 && count > 1 && Contains(1, 1) &&
                !Contains(1, height - 2) && !Contains(width - 2, height - 2) && Contains(radius, height - 2),
                "X11 browser follows the 24 dp card corners below its header");
        }
        finally
        {
            if (rectangles != 0) XFree(rectangles);
            XCloseDisplay(display);
        }
    }
}
