using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;

namespace AgoraDesktop;

internal static class Program
{
    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    internal static Win32PlatformOptions PresentationOptions()
    {
        const int remoteSession = 0x1000;
        // RDP can stall the DWM-synchronized path for ~250 ms per frame.
        // Keep native composition and monitor-driven refresh on the local desktop.
        return OperatingSystem.IsWindows() && GetSystemMetrics(remoteSession) != 0
            ? new Win32PlatformOptions { CompositionMode = [Win32CompositionMode.RedirectionSurface] }
            : new Win32PlatformOptions();
    }

    [STAThread]
    public static void Main(string[] args)
    {
        using var instance = new Mutex(false, "AgoraDesktop.Main",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true });
        if (!AcquireInstance(instance)) return;
        try
        {
            // Also recognize a running build that predates the mutex.
            if (!TrayIconHost.TryRestoreExisting()) Run(args);
        }
        finally { instance.ReleaseMutex(); }
    }

    private static bool AcquireInstance(Mutex instance)
    {
        try
        {
            // The winner may still be creating its tray window. During shutdown
            // it can instead release the mutex and let this process take over.
            if (instance.WaitOne(0)) return true;
            for (int i = 0; i < 40; i++)
            {
                if (TrayIconHost.TryRestoreExisting()) return false;
                if (instance.WaitOne(50)) return true;
            }
            return false;
        }
        catch (AbandonedMutexException) { return true; }
    }

    private static void Run(string[] args)
    {
        CrashReports.Install();
        CrashReports.Note("App.start");
        // Keep short render-thread waits accurate on high-refresh displays.
        bool highResolution = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            if (highResolution) timeEndPeriod(1);
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .With(PresentationOptions())
        .WithInterFont()
        .LogToTrace();
}
