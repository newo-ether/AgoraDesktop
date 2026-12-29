using System;
using System.IO;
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
    private readonly LinuxActivationPipe? listener;
    private readonly LinuxActivationPipe? legacy;
    private static readonly string RuntimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath();
    private static readonly string Endpoint = Path.Combine(RuntimeDirectory, "agora-open-" + Environment.UserName);
    private static readonly string LegacyEndpoint = Path.Combine(RuntimeDirectory, "agora-show-" + Environment.UserName);
    private bool disposed;

    internal LinuxTrayIconHost(Func<ActivationResult> activate, Action newChat, Action settings, Action quit)
    {
        var menu = new NativeMenu();
        void Add(string label, Action invoke)
        {
            var item = new NativeMenuItem(UiText.Get(label));
            item.Click += (_, _) => invoke();
            menu.Items.Add(item);
        }
        Add("Open Agora", () => activate());
        Add("New Chat", newChat);
        Add("Settings", settings);
        menu.Items.Add(new NativeMenuItemSeparator());
        Add("Exit", quit);
        using var png = AssetLoader.Open(new Uri("avares://AgoraDesktop/Assets/agora.png"));
        icon = new TrayIcon { Icon = new WindowIcon(png), ToolTipText = "Agora", Menu = menu, IsVisible = true };
        icon.Clicked += (_, _) => activate();

        async Task<ActivationResult> RestoreAsync(CancellationToken token) =>
            await Dispatcher.UIThread.InvokeAsync(activate, DispatcherPriority.Normal, token);
        try
        {
            listener = new LinuxActivationPipe(Endpoint, false, RestoreAsync);
            legacy = new LinuxActivationPipe(LegacyEndpoint, true, RestoreAsync);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError("Desktop activation unavailable: " + e.GetType().Name);
        }
    }

    internal static ActivationResult TryRestore()
    {
        bool legacy = File.Exists(LegacyEndpoint);
        if (File.Exists(Endpoint))
        {
            var reply = LinuxActivationPipe.Request(Endpoint, false);
            if (reply != ActivationResult.Absent) return reply;
        }
        // A stale socket left after a crash can coexist with a running old build.
        if (legacy) return LinuxActivationPipe.Request(LegacyEndpoint, true);
        return ActivationResult.Absent;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { legacy?.Dispose(); }
        finally
        {
            try { listener?.Dispose(); }
            finally { icon.Dispose(); }
        }
    }
}
