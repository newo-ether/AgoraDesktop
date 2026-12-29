using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace AgoraDesktop;

internal sealed class DesktopLifetime : IDisposable
{
    private readonly MainWindow window;
    private readonly IDisposable tray;
    private TrayMenuWindow? menu;
    private readonly DesktopExit exit;
    private bool disposed;

    public DesktopLifetime(MainWindow window, IClassicDesktopStyleApplicationLifetime application)
    {
        this.window = window;
        exit = new DesktopExit(DrainAsync, () =>
        {
            application.Shutdown();
            Dispose();
        }, message => System.Diagnostics.Trace.TraceError("Desktop lifetime " + message));
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        tray = DesktopPlatform.Current.CreateTray(new TrayActions(
            Activate, NewChat, OpenSettings, () => _ = ExitAsync(), ShowMenu));
        window.Closing += (_, e) =>
        {
            if (exit.CanClose) return;
            e.Cancel = true;
            window.Hide();
        };
        application.ShutdownRequested += (_, e) =>
        {
            if (exit.CanClose) return;
            e.Cancel = true;
            _ = ExitAsync();
        };
        application.Exit += (_, _) => Dispose();
    }

    private void ShowMenu(PixelPoint cursor)
    {
        if (disposed) return;
        if (exit.Started) { exit.RetryShutdownIfNeeded(); return; }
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

    private ActivationResult Activate()
    {
        if (disposed) return ActivationResult.Exiting;
        var reply = exit.Activate(Restore);
        return disposed ? ActivationResult.Exiting : reply;
    }

    private void Restore() => RestoreAnd(null);

    private void RestoreAnd(Action? command)
    {
        if (exit.Started || disposed) return;
        menu?.Dismiss();
        if (exit.Started || disposed) return;
        window.Show();
        if (exit.Started || disposed) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (exit.Started || disposed) return;
        window.Activate();
        if (!exit.Started && !disposed) command?.Invoke();
    }

    private void NewChat() => RestoreAnd(() => window.StartNewChat());
    private void OpenSettings() => RestoreAnd(() => window.ShowSettings());

    public Task ExitAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess()) return Dispatcher.UIThread.InvokeAsync(ExitAsync);
        return exit.RequestAsync();
    }

    private Task DrainAsync()
    {
        // Stop accepting remote commands before dismissing any re-entrant UI.
        try { return window.CloseRuntimeAsync(); }
        finally { exit.Try("dismiss", () => menu?.Dismiss()); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        exit.Try("tray", tray.Dispose);
        exit.Try("menu", () => menu?.Close());
    }
}
