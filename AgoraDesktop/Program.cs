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
        if (!DesktopInstance.Start(instance, DesktopPlatform.Current.RestoreExisting, () => Run(args)))
        {
            Console.Error.WriteLine("The running desktop could not be activated.");
            Environment.ExitCode = 1;
        }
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
