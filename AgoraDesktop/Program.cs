using System;
using System.Threading;
using Avalonia;

namespace AgoraDesktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        using var instance = new Mutex(false, "AgoraDesktop.Main",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = DesktopPlatform.Current.SessionScopedInstance });
        if (DesktopPlatform.Current.RunSetup(args, instance) is int result)
        {
            Environment.ExitCode = result;
            return;
        }
        if (!AcquireInstance(instance)) return;
        try
        {
            // Also recognize a running build that predates the mutex.
            if (!DesktopPlatform.Current.RestoreExisting()) Run(args);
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
                if (DesktopPlatform.Current.RestoreExisting()) return false;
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
        using var presentation = DesktopPlatform.Current.EnterPresentation();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => DesktopPlatform.Current.Configure(AppBuilder.Configure<App>().UsePlatformDetect())
        .WithInterFont()
        .LogToTrace();
}
