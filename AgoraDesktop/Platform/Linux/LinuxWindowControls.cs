using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AgoraDesktop;

// The GTK child owns the actual controls in the end slot; the managed buttons
// remain available when a compositor, session or minimal install lacks GTK4.
internal sealed class LinuxWindowControls : NativeControlHost
{
    private readonly Window owner;
    private readonly ClientWindowFrame frame;
    private readonly string path;
    private Process? current;
    private string state = "";

    private LinuxWindowControls(Window owner, ClientWindowFrame frame, string path)
    {
        this.owner = owner;
        this.frame = frame;
        this.path = path;
        Margin = new Thickness(0, 0, 7, 0);
        owner.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty) RenderControls();
        };
        owner.ScalingChanged += (_, _) => RenderControls();
        SizeChanged += (_, _) => RenderControls();
        frame.Surface.PropertyChanged += (_, e) =>
        {
            if (e.Property == Border.BackgroundProperty) RenderControls();
        };
    }

    internal static bool SupportsGtk(string? handle, string? session, string? display, string? socket) =>
        handle == "XID" && !string.Equals(session?.Trim(), "wayland", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrWhiteSpace(display) && string.IsNullOrWhiteSpace(socket);

    internal static void TryAttach(Window owner, ClientWindowFrame frame)
    {
        // Avalonia also reports XID under XWayland. Never create the separate
        // GTK/X11 child there: a mapped but unpainted child covers the caption.
        if (!SupportsGtk(owner.TryGetPlatformHandle()?.HandleDescriptor,
                Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
                Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
                Environment.GetEnvironmentVariable("WAYLAND_SOCKET"))) return;
        string path = Path.Combine(AppContext.BaseDirectory, "agora-controls");
        if (File.Exists(path))
            frame.HostControls(new LinuxWindowControls(owner, frame, path));
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var child = base.CreateNativeControlCore(parent);
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
        };
        start.Environment["GDK_BACKEND"] = "x11";
        start.Environment["GSK_RENDERER"] = "cairo";
        // Native pixel dimensions are supplied on every monitor change, including
        // fractional scaling. Avoid rounding the monitor scale to an integer.
        start.Environment["GDK_SCALE"] = "1";
        start.ArgumentList.Add(child.Handle.ToString(CultureInfo.InvariantCulture));
        try
        {
            if (Process.Start(start) is not { } process) throw new InvalidOperationException();
            current = process;
            state = "";
            _ = ListenAsync(process);
            Dispatcher.UIThread.Post(RenderControls);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Dispatcher.UIThread.Post(() => IsVisible = false);
        }
        return child;
    }

    private async Task ListenAsync(Process process)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (await process.StandardOutput.ReadLineAsync(timeout.Token) != "ready") return;
            if (current == process) { state = ""; RenderControls(); }
            while (await process.StandardOutput.ReadLineAsync() is { } action)
                if (current == process) frame.CaptionAction(action);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException) { }
        finally
        {
            if (current == process)
            {
                current = null;
                IsVisible = false;
            }
            try { process.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
            process.Dispose();
        }
    }

    private void RenderControls()
    {
        if (current == null || Bounds.Width <= 0 || Bounds.Height <= 0 ||
            frame.Surface.Background is not ISolidColorBrush fill) return;
        var c = fill.Color;
        int dark = c.R * 299 + c.G * 587 + c.B * 114 < 128000 ? 1 : 0;
        double ratio = owner.RenderScaling;
        var next = FormattableString.Invariant($"{Math.Ceiling(Bounds.Width * ratio)} {Math.Ceiling(Bounds.Height * ratio)} {c.R:X2}{c.G:X2}{c.B:X2} {dark} {(owner.WindowState == WindowState.Maximized ? 1 : 0)}");
        if (state == next) return;
        try { current.StandardInput.WriteLine(next); state = next; }
        catch (Exception e) when (e is IOException or InvalidOperationException) { IsVisible = false; }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        var old = current;
        current = null;
        try { old?.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
        base.DestroyNativeControlCore(control);
    }
}
