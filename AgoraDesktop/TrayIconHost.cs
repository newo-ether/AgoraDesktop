using System;
using System.Runtime.InteropServices;
using Avalonia;

namespace AgoraDesktop;

/// <summary>
/// Owns the notification-area icon. The shell only hands out tray callbacks to a
/// window it can post to, so this keeps a hidden window whose proc forwards the
/// left/right button messages to the product. Using the shell directly (rather
/// than <see cref="Avalonia.Controls.TrayIcon"/>) is what lets the context menu be
/// an ordinary Avalonia surface themed like the rest of the product instead of a
/// Win32 popup menu.
/// </summary>
internal sealed class TrayIconHost : IDisposable
{
    private const string WindowClassName = "AgoraDesktopTray";
    private const string WindowTitle = "AgoraTray";
    private const int TrayMessage = 0x8000 + 1;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmRightButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int WmNull = 0x0000;
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NifMessage = 1;
    private const uint NifIcon = 2;
    private const uint NifTip = 4;
    private const uint NifShowTip = 0x80;

    private readonly string _tip;
    private readonly WndProc _proc;
    private readonly ushort _classAtom;
    private readonly IntPtr _window;
    private readonly uint _taskbarCreated;
    private IntPtr _icon;
    private bool _added;
    private bool _disposed;

    public event Action? LeftButton;
    public event Action<PixelPoint>? RightButton;

    // The tray's message window survives Hide() and minimization. Reuse its
    // left-click route so activation always runs on the original UI thread.
    public static bool TryRestoreExisting()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var handle = FindWindowW(WindowClassName, WindowTitle);
        if (handle == 0 || GetWindowThreadProcessId(handle, out var pid) == 0) return false;
        AllowSetForegroundWindow(pid);
        return PostMessageW(handle, TrayMessage, 1, WmLeftButtonUp);
    }

    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string windowName);
    [DllImport("user32")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")]
    private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32")]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    public TrayIconHost(string tip)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The tray host uses the Windows shell.");
        _tip = tip;
        _proc = WindowProc;
        var instance = GetModuleHandle(null);
        var windowClass = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(),
            WindowProc = Marshal.GetFunctionPointerForDelegate(_proc),
            Instance = instance,
            ClassName = WindowClassName
        };
        _classAtom = RegisterClassEx(ref windowClass);
        _window = CreateWindowEx(0, WindowClassName, WindowTitle, 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _icon = LoadIcon(instance, (IntPtr)32512);
        if (_icon == IntPtr.Zero) _icon = LoadIcon(IntPtr.Zero, (IntPtr)32512);
        Add();
    }

    private void Add()
    {
        var data = CreateData(NifMessage | NifIcon | NifTip);
        _added = ShellNotifyIcon(NimAdd, ref data);
    }

    private NotifyIconData CreateData(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _window,
        Id = 1,
        Flags = flags,
        CallbackMessage = TrayMessage,
        Icon = _icon,
        Tip = _tip
    };

    private IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == TrayMessage)
        {
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case WmLeftButtonUp: LeftButton?.Invoke(); return IntPtr.Zero;
                case WmRightButtonUp:
                case WmContextMenu:
                    var position = GetMessagePos();
                    RightButton?.Invoke(GetCursorPos(out var cursor)
                        ? new PixelPoint(cursor.X, cursor.Y)
                        : new PixelPoint((short)position, (short)(position >> 16)));
                    return IntPtr.Zero;
                case WmNull: return IntPtr.Zero;
            }
        }
        else if (message == _taskbarCreated && _taskbarCreated != 0)
        {
            // Explorer restarted: the shell forgot every icon, so re-register.
            Add();
            return IntPtr.Zero;
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    public void RefreshTip(string tip)
    {
        if (_disposed) return;
        var data = CreateData(NifTip);
        data.Tip = tip;
        ShellNotifyIcon(NimModify, ref data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_added)
        {
            var data = CreateData(0);
            ShellNotifyIcon(NimDelete, ref data);
            _added = false;
        }
        if (_window != IntPtr.Zero) DestroyWindow(_window);
        if (_classAtom != 0) UnregisterClass(WindowClassName, GetModuleHandle(null));
        GC.KeepAlive(_proc);
    }

    private delegate IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size;
        public uint Style;
        public IntPtr WindowProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string? ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern uint GetMessagePos();

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WindowClass windowClass);

    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, IntPtr instance);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
