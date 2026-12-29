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
    private bool disposed;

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
        if (exit is not null || disposed) return;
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

    private void Restore() => RestoreAnd(null);

    private void RestoreAnd(Action? command)
    {
        if (exit is not null || disposed) return;
        menu?.Dismiss();
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        if (exit is null && !disposed) command?.Invoke();
    }

    private void NewChat() => RestoreAnd(() => window.StartNewChat());
    private void OpenSettings() => RestoreAnd(() => window.ShowSettings());

    public Task ExitAsync()
    {
        // Tray callbacks run on the UI thread and may reenter through window events.
        if (exit is not null) return exit;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        exit = completion.Task;
        _ = ExitCoreAsync(completion);
        return exit;
    }

    private async Task ExitCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            menu?.Dismiss();
            await window.CloseRuntimeAsync();
            exiting = true;
            Dispose();
            application.Shutdown();
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        tray.Dispose();
        menu?.Close();
    }
}
