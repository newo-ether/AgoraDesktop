using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// Leave the complete non-client area (caption, resize frame, hit testing and
// transitions) with Windows. Only the colors of the native frame are customized.
internal static class WindowsFrame
{
    private const int TransitionsForcedDisabled = 3, BorderColor = 34, CaptionColor = 35;
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref uint value, int size);

    public static void Attach(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        window.Opened += (_, _) =>
        {
            if (window.TryGetPlatformHandle() is not { Handle: var hwnd }) return;
            uint disabled = 0;
            DwmSetWindowAttribute(hwnd, TransitionsForcedDisabled, ref disabled, sizeof(uint));
            if (window.Background is ISolidColorBrush brush) ApplyCaption(window, brush.Color);
        };
    }

    public static void ApplyCaption(Window window, Color surface)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) ||
            window.TryGetPlatformHandle() is not { Handle: var hwnd }) return;
        uint dark = surface.R * 299 + surface.G * 587 + surface.B * 114 < 128000 ? 1u : 0u;
        DwmSetWindowAttribute(hwnd, OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? 20 : 19, ref dark, sizeof(uint));
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        uint noBorder = 0xfffffffe;
        uint caption = (uint)(surface.R | surface.G << 8 | surface.B << 16);
        DwmSetWindowAttribute(hwnd, BorderColor, ref noBorder, sizeof(uint));
        DwmSetWindowAttribute(hwnd, CaptionColor, ref caption, sizeof(uint));
    }
}
