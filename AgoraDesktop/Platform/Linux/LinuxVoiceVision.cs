using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace AgoraDesktop;

// Never capture on opening the dialog. X11 users select a monitor, Wayland
// users select a window or monitor in the portal. No audio track is requested.
internal sealed class LinuxVoiceVision : IVoiceVision
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<Process>? _testPattern;
    private CancellationTokenRegistration _registration;
    private Window? _preview;
    private Process? _capture;
    private Bitmap? _frame;
    private byte[]? _last;
    private bool _closed;
    private readonly record struct Input(string Title, string? Device, PixelRect? Screen)
    {
        public override string ToString() => Title;
    }
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Button _start = new MaterialButton() { Name = "StartCapture", MinHeight = 40, Padding = new Thickness(18, 8) };
    private readonly Button _stop = new MaterialButton() { Name = "StopCapture", MinHeight = 40, Padding = new Thickness(18, 8) };
    private readonly ComboBox _sources = new() { MaxWidth = 280, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _status = new() { FontSize = 16, FontWeight = FontWeight.SemiBold };
    private bool _screen;
    public event Action? Ended;

    public LinuxVoiceVision() { }
    internal LinuxVoiceVision(Func<Process> testPattern) => _testPattern = testPattern;

    private IEnumerable<Input> Inputs(Window owner, bool screen)
    {
        if (_testPattern != null) { yield return new Input("Test", null, null); yield break; }
        if (screen)
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
                Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland")
                yield return new Input(UiText.Get("Choose screen"), null, null);
            else
            {
                int number = 0;
                foreach (var monitor in owner.Screens.All)
                {
                    var bounds = monitor.Bounds;
                    yield return new Input($"{++number} · {bounds.Width} × {bounds.Height}", null, bounds);
                }
            }
            yield break;
        }
        foreach (var device in Directory.EnumerateFiles("/dev", "video*").Order(StringComparer.Ordinal))
            if (int.TryParse(device.AsSpan("/dev/video".Length), out _)) yield return new Input(device, device, null);
    }

    public async Task StartAsync(Window owner, bool screen, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        token.ThrowIfCancellationRequested();
        if (_closed || _preview != null) throw new InvalidOperationException();
        _screen = screen;
        _registration = token.Register(() => Dispatcher.UIThread.Post(Stop));
        try
        {
            var inputs = Inputs(owner, screen).ToList();
            if (inputs.Count == 0) throw new IOException("No video source available.");
            _sources.ItemsSource = inputs;
            _sources.SelectedIndex = 0;
            _sources.IsVisible = inputs.Count > 1 || !screen || inputs[0].Screen.HasValue;
            _start.Content = UiText.Get(screen ? "Choose screen" : "Start camera");
            _start.Click += (_, _) => Begin((Input)_sources.SelectedItem!);
            _stop.Content = UiText.Get("Cancel");
            _stop.Click += (_, _) => Stop();
            foreach (var action in new[] { _start, _stop })
            {
                action.CornerRadius = new CornerRadius(20);
                action.FontWeight = FontWeight.Medium;
                action.FontSize = 14;
                action.Bind(Button.BackgroundProperty, action.GetResourceObservable(action == _start ? "Primary" : "SurfaceContainer"));
                action.Bind(Button.ForegroundProperty, action.GetResourceObservable(action == _start ? "OnPrimary" : "OnSurface"));
            }
            var buttons = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            _stop.Margin = new Thickness(4);
            _start.Margin = new Thickness(4);
            buttons.Children.Add(_stop);
            buttons.Children.Add(_start);
            var footer = new StackPanel { Spacing = 8, Children = { _sources, buttons } };
            var view = new DockPanel { Margin = new Thickness(24, 0, 24, 16) };
            DockPanel.SetDock(footer, Dock.Bottom);
            view.Children.Add(footer);
            var icon = new MaterialIcon { Width = 36, Height = 36, Viewport = 24,
                Data = StreamGeometry.Parse(screen ? IVoiceVision.ShareScreenIcon : ChatIcons.Video) };
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));
            var card = new Border { Margin = new Thickness(0, 0, 0, 16), ClipToBounds = true,
                CornerRadius = new CornerRadius(24), Child = new Grid { Children = { icon, _image } } };
            card.Bind(Border.BackgroundProperty, card.GetResourceObservable("SurfaceContainer"));
            view.Children.Add(card);
            var preview = _preview = VoicePreviewWindow.Create(owner, screen, _status, view);
            preview.Closed += (_, _) => { _preview = null; Stop(); };
            preview.Show(owner);
            await _started.Task;
            token.ThrowIfCancellationRequested();
        }
        catch { Dispose(); throw; }
    }

    private static Process Open(Input input)
    {
        if (input.Device == null && !input.Screen.HasValue)
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "agora-screencast"))
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            return Process.Start(start) ?? throw new IOException("Unable to connect to the desktop portal.");
        }
        string[] source = input.Device != null
            ? ["-f", "v4l2", "-i", input.Device]
            : ["-f", "x11grab", "-framerate", "5", "-video_size", $"{input.Screen!.Value.Width}x{input.Screen.Value.Height}",
                "-i", $"{Environment.GetEnvironmentVariable("DISPLAY")}+{input.Screen.Value.X},{input.Screen.Value.Y}"];
        return DesktopMediaPlayer.Start("ffmpeg", ["-nostdin", "-loglevel", "error", .. source,
            "-an", "-vf", "fps=5,scale='min(1280,iw)':'min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2",
            "-q:v", "4", "-f", "image2pipe", "-vcodec", "mjpeg", "pipe:1"]);
    }

    private async void Begin(Input input)
    {
        if (_closed || _capture != null) return;
        _start.IsEnabled = false;
        _sources.IsEnabled = false;
        var token = _lifetime.Token;
        try
        {
            using var process = _capture = _testPattern?.Invoke() ?? Open(input);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                await PumpAsync(process.StandardOutput.BaseStream, token);
                await process.WaitForExitAsync(token);
                await errors;
                if (!_started.Task.IsCompleted && process.ExitCode != 2)
                    throw new IOException("No video frames received.");
            }
            finally
            {
                Kill(process);
                _capture = null;
                await errors.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { _started.TrySetException(e); }
        finally { Stop(); }
    }

    private async Task PumpAsync(Stream stream, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var jpeg = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            int length = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (length == 0) break;
            int offset = 0;
            for (int i = 0; i < length; i++)
            {
                if (buffer[i] != 0xd9 || (i == 0 ? jpeg.Length == 0 || jpeg.GetBuffer()[jpeg.Length - 1] != 0xff : buffer[i - 1] != 0xff))
                    continue;
                jpeg.Write(buffer, offset, i - offset + 1);
                offset = i + 1;
                var bytes = jpeg.ToArray();
                jpeg.SetLength(0);
                if (bytes is not [255, 216, ..]) throw new InvalidDataException();
                await Dispatcher.UIThread.InvokeAsync(() => Display(bytes), DispatcherPriority.Background, token);
            }
            jpeg.Write(buffer, offset, length - offset);
            if (jpeg.Length > 6_000_000) throw new InvalidDataException();
        }
    }

    private void Display(byte[] jpeg)
    {
        if (_closed) return;
        var previous = _frame;
        _image.Source = _frame = new Bitmap(new MemoryStream(jpeg, false));
        previous?.Dispose();
        _last = jpeg;
        if (_started.Task.IsCompleted) return;
        _start.IsVisible = _sources.IsVisible = false;
        if (_image.Parent is Grid layout) layout.Children[0].IsVisible = false;
        _stop.Content = UiText.Get("Stop sharing");
        _status.Text = UiText.Get(_screen ? "Sharing screen" : "Live camera");
        _started.TrySetResult();
    }

    public async Task<byte[]?> SnapshotAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => SnapshotAsync(token));
        return _closed || !_started.Task.IsCompletedSuccessfully ? null : _last;
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private void Stop()
    {
        if (_closed) return;
        Dispose();
        Ended?.Invoke();
    }
    public void Dispose()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(Dispose); return; }
        if (_closed) return;
        _closed = true;
        _registration.Dispose();
        _lifetime.Cancel();
        if (_capture != null) Kill(_capture);
        _image.Source = null;
        _frame?.Dispose();
        _frame = null;
        _last = null;
        _preview?.Close();
        _preview = null;
        _started.TrySetCanceled();
        _lifetime.Dispose();
    }
}
