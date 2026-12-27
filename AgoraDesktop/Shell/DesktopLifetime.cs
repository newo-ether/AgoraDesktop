using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace AgoraDesktop;

internal sealed class DesktopLifetime : IDisposable
{
    private readonly MainWindow window;
    private readonly IClassicDesktopStyleApplicationLifetime application;
    private readonly IDisposable tray;
    private TrayMenuWindow? menu;
    private bool exiting;
    private Task? exit;

    public DesktopLifetime(MainWindow window, IClassicDesktopStyleApplicationLifetime application)
    {
        this.window = window;
        this.application = application;
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        tray = DesktopPlatform.Current.CreateTray(new TrayActions(
            Restore, NewChat, OpenSettings, () => _ = ExitAsync(), ShowMenu));
        window.Closing += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            window.Hide();
        };
        application.ShutdownRequested += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            _ = ExitAsync();
        };
        application.Exit += (_, _) => Dispose();
    }

    private void ShowMenu(PixelPoint cursor)
    {
        if (menu is not null)
        {
            menu.Dismiss();
            return;
        }
        menu = new TrayMenuWindow(Restore, NewChat, OpenSettings, () => _ = ExitAsync()) { ReducedMotion = window.FeedbackReducedMotion };
        menu.RequestedThemeVariant = window.ActualThemeVariant;
        foreach (var (key, value) in window.Resources) menu.Resources[key] = value;
        menu.Closed += (_, _) => menu = null;
        menu.ShowNear(cursor);
    }

    private void Restore()
    {
        if (exit is not null) return;
        menu?.Dismiss();
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void NewChat()
    {
        Restore();
        window.StartNewChat();
    }

    private void OpenSettings()
    {
        Restore();
        window.ShowSettings();
    }

    public Task ExitAsync() => exit ??= ExitCoreAsync();

    private async Task ExitCoreAsync()
    {
        await window.CloseRuntimeAsync();
        exiting = true;
        Dispose();
        application.Shutdown();
    }

    public void Dispose()
    {
        tray.Dispose();
        menu?.Close();
    }
}
