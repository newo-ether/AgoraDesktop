using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AgoraDesktop;

// Use the desktop's StatusNotifierItem host. Activation is a same-user signal,
// with no arguments or file paths accepted from the other instance.
internal sealed class LinuxTrayIconHost : IDisposable
{
    private readonly TrayIcon icon;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task listener;
    private static readonly string Endpoint = Path.Combine(
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath(),
        "agora-show-" + Environment.UserName);

    internal LinuxTrayIconHost(Action restore, Action newChat, Action settings, Action quit)
    {
        var menu = new NativeMenu();
        void Add(string label, Action invoke)
        {
            var item = new NativeMenuItem(UiText.Get(label));
            item.Click += (_, _) => invoke();
            menu.Items.Add(item);
        }
        Add("Open Agora", restore);
        Add("New Chat", newChat);
        Add("Settings", settings);
        menu.Items.Add(new NativeMenuItemSeparator());
        Add("Exit", quit);
        using var png = AssetLoader.Open(new Uri("avares://AgoraDesktop/Assets/agora.png"));
        icon = new TrayIcon { Icon = new WindowIcon(png), ToolTipText = "Agora", Menu = menu, IsVisible = true };
        icon.Clicked += (_, _) => restore();
        listener = ListenAsync(restore, stopping.Token);
    }

    private static async Task ListenAsync(Action restore, CancellationToken token)
    {
        try
        {
            using var server = new NamedPipeServerStream(Endpoint, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            while (!token.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                server.Disconnect();
                if (!token.IsCancellationRequested) Dispatcher.UIThread.Post(restore);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine("Desktop activation unavailable.");
        }
    }

    internal static bool TryRestore()
    {
        if (!File.Exists(Endpoint)) return false;
        try
        {
            using var signal = new NamedPipeClientStream(".", Endpoint, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            signal.Connect(60);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException) { return false; }
    }

    public void Dispose()
    {
        if (stopping.IsCancellationRequested) return;
        icon.Dispose();
        stopping.Cancel();
        _ = listener.ContinueWith(_ => stopping.Dispose(), TaskScheduler.Default);
    }
}
