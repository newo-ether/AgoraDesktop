using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;

namespace AgoraDesktop;

// Keep the native caption buttons, hover tracking, snap layouts, resizing and
// window transitions. Hide only the system title and icon on the drag strip.
internal static class WindowsFrame
{
    private const int NonClient = 1;
    private const uint NoDrawCaption = 1, NoDrawIcon = 2, NoSystemIconMenu = 4;
    [StructLayout(LayoutKind.Sequential)]
    private struct ThemeOptions { public uint Flags, Mask; }
    [DllImport("uxtheme")]
    private static extern int SetWindowThemeAttribute(nint window, int attribute, ref ThemeOptions options, int size);

    private const int TransitionsForcedDisabled = 3, BorderColor = 34, CaptionColor = 35;
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref uint value, int size);

    private const uint NcHitTest = 0x0084, GetTitleBarInfoEx = 0x033F;
    private const int Caption = 2, Minimize = 8, Maximize = 9, Close = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    }

    // TITLEBARINFOEX stores six state flags followed by six screen-space rectangles.
    [StructLayout(LayoutKind.Sequential)]
    private struct TitleBarInfo
    {
        public int Size;
        public Rect Title;
        public uint TitleState, ReservedState, MinimizeState, MaximizeState, HelpState, CloseState;
        public Rect Bar, Reserved, Minimize, Maximize, Help, Close;
    }

    [DllImport("dwmapi")] private static extern bool DwmDefWindowProc(nint hwnd, uint msg, nint w, nint l, out nint result);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] private static extern nint SendMessageW(nint hwnd, uint msg, nint w, ref TitleBarInfo info);
    [DllImport("user32")] private static extern bool ScreenToClient(nint hwnd, ref System.Drawing.Point point);

    private static nint CaptionHitTest(nint hwnd, uint msg, nint w, nint l, ref bool handled)
    {
        if (msg != NcHitTest || handled) return 0;
        int x = (short)l, y = (short)(l >> 16);
        var client = new System.Drawing.Point(x, y);
        if (!ScreenToClient(hwnd, ref client) || client.Y >= 0) return 0;
        if (DwmDefWindowProc(hwnd, msg, w, l, out var hit))
        {
            handled = true;
            return hit;
        }

        // On scaled remote desktops, the fallback hit test may use unscaled
        // button widths. Keep the system resize zones and use its actual button bounds.
        int fallback = (int)DefWindowProcW(hwnd, msg, w, l);
        if (fallback is not (Caption or Minimize or Maximize or Close)) return 0;
        var info = new TitleBarInfo { Size = Marshal.SizeOf<TitleBarInfo>() };
        SendMessageW(hwnd, GetTitleBarInfoEx, 0, ref info);
        if (info.Minimize.Contains(x, y)) hit = Minimize;
        else if (info.Maximize.Contains(x, y)) hit = Maximize;
        else if (info.Close.Contains(x, y)) hit = Close;
        else return 0;
        handled = true;
        return hit;
    }

    public static void Attach(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        Win32Properties.AddWndProcHookCallback(window, CaptionHitTest);
        window.Closed += (_, _) => Win32Properties.RemoveWndProcHookCallback(window, CaptionHitTest);
        window.Opened += (_, _) =>
        {
            if (window.TryGetPlatformHandle() is not { Handle: var hwnd }) return;
            const uint hidden = NoDrawCaption | NoDrawIcon | NoSystemIconMenu;
            var options = new ThemeOptions { Flags = hidden, Mask = hidden };
            SetWindowThemeAttribute(hwnd, NonClient, ref options, Marshal.SizeOf<ThemeOptions>());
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
