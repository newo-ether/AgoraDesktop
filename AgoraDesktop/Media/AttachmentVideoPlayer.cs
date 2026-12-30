using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

internal sealed class AttachmentVideoPlayer : Grid
{
    private readonly DesktopVideoSurface _surface;
    private readonly Button _play, _mute;
    private readonly Slider _seek;
    private readonly TextBlock _time;
    private readonly MaterialIcon _playIcon, _muteIcon;
    private readonly MaterialCircularProgress _loading;
    private readonly Border _error;
    private readonly DispatcherTimer _clock;
    private bool _seeking, _updating, _muted, _playing, _ready, _ended;
    public bool IsReady => _ready;
    public bool IsPlaying => _surface.Player?.IsPlaying ?? false;
    public int? FailureCode { get; private set; }
    public bool HasFailed { get; private set; }
    public long Position => _surface.Player?.Position ?? 0;
    public long Duration => _surface.Player?.Duration ?? 0;
    public long FrameCount => _surface.FrameCount;
    public System.Threading.Tasks.Task Release => _surface.Release;
    public bool AudioOutputUnavailable => _surface.Player?.AudioOutputUnavailable ?? false;
    public bool HasAudio => _surface.Player?.HasAudio ?? false;
    public long AudioBytesWritten => _surface.Player?.AudioBytesWritten ?? 0;
    public bool IsMuted => _muted;
    public event Action<bool>? PlaybackLoaded;

    public AttachmentVideoPlayer(string path, string root, bool reduced, bool preview = false)
    {
        Name = "VideoPlayer"; Background = Brushes.Black;
        RowDefinitions = new RowDefinitions(preview ? "*" : "*,48");
        _surface = new DesktopVideoSurface(path, root, preview) { Name = "VideoFrameSurface" };
        Children.Add(_surface); _muted = preview;
        _loading = new MaterialCircularProgress(18, 3, reduced) { Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Children.Add(_loading);
        _error = new Border { Name = "VideoPlaybackError", Background = Brushes.Black, IsVisible = false,
            Child = new MaterialIcon { Data = StreamGeometry.Parse("M12 2 C6.48 2 2 6.48 2 12 C2 17.52 6.48 22 12 22 C17.52 22 22 17.52 22 12 C22 6.48 17.52 2 12 2 z M12 13 C11.45 13 11 12.55 11 12 L11 8 C11 7.45 11.45 7 12 7 C12.55 7 13 7.45 13 8 V12 C13 12.55 12.55 13 12 13 z M13 17 H11 V15 H13 V17 z"), Width = 32, Height = 32,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        Children.Add(_error);
        var controls = new Grid { Name = "VideoPlaybackControls", ColumnDefinitions = new ColumnDefinitions("40,*,Auto,40"), Background = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0)),
            IsVisible = !preview, Height = 48 };
        _playIcon = new MaterialIcon { Width = 20, Height = 20 };
        _muteIcon = new MaterialIcon { Width = 20, Height = 20 };
        Button Command(string name, MaterialIcon icon)
        {
            var button = new MaterialButton { Name = name, Width = 40, Height = 40, CornerRadius = new CornerRadius(20),
                Foreground = Brushes.White, Content = icon, VerticalAlignment = VerticalAlignment.Center, IsEnabled = false };
            return button;
        }
        _play = Command("ToggleVideoPlayback", _playIcon); controls.Children.Add(_play);
        _seek = new MaterialRangeSlider(false, reduced) { Name = "VideoSeek", SmallChange = 5000, LargeChange = 10000, Minimum = 0, Maximum = 1, IsEnabled = false, Margin = new Thickness(4, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_seek, 1); controls.Children.Add(_seek);
        _time = new TextBlock { Name = "VideoTime", FontSize = 11, LineHeight = 15, Foreground = Brushes.White, Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_time, 2); controls.Children.Add(_time);
        _mute = Command("ToggleVideoMute", _muteIcon); Grid.SetColumn(_mute, 3); controls.Children.Add(_mute);
        if (!preview) { Grid.SetRow(controls, 1); Children.Add(controls); }
        _play.Click += (_, _) => Try(() => { if (IsPlaying) _surface.Player?.Pause(); else { if (_ended) _surface.Player?.Seek(0); _surface.Player?.Play(); } });
        _mute.Click += (_, _) => { _muted = !_muted; _surface.Player?.Mute(_muted); Refresh(); };
        _seek.AddHandler(PointerPressedEvent, (_, _) => _seeking = true, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _seek.AddHandler(PointerReleasedEvent, (_, _) => _seeking = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _seek.PointerCaptureLost += (_, _) => _seeking = false;
        _seek.ValueChanged += (_, _) => { if (!_updating && _ready) Try(() => _surface.Player?.Seek((long)_seek.Value)); };
        _surface.Changed += (type, result) =>
        {
            if (type == 12) { _mute.IsEnabled = false; Refresh(); return; }
            if (result < 0 || type == 10) { Fail(result); return; }
            if (type == 6) { bool first = !_ready; _ready = true; _loading.IsVisible = false; _loading.IsPaused = true; _play.IsEnabled = _seek.IsEnabled = true; _mute.IsEnabled = HasAudio && !AudioOutputUnavailable; if (first) PlaybackLoaded?.Invoke(true); }
            if (type == 0) { _playing = true; _ended = false; }
            if (type is 1 or 2 or 11) { _playing = false; _ended = type == 11; }
            Refresh();
        };
        _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => Refresh());
        AttachedToVisualTree += (_, _) => _clock.Start();
        DetachedFromVisualTree += (_, _) => _clock.Stop(); Refresh();
    }
    public void Play() => Try(() => _surface.Player?.Play());
    private void Try(Action action)
    {
        try { action(); } catch (System.Runtime.InteropServices.COMException error) { Fail(error.HResult); }
    }
    private void Fail(int code)
    {
        FailureCode = code;
        HasFailed = true; _ready = _playing = false;
        _surface.IsVisible = false; _loading.IsVisible = false; _loading.IsPaused = true; _error.IsVisible = true;
        _play.IsEnabled = _mute.IsEnabled = _seek.IsEnabled = false; PlaybackLoaded?.Invoke(false);
    }
    private void Refresh()
    {
        _updating = true;
        _seek.Maximum = Math.Max(1, Duration);
        if (!_seeking) _seek.Value = Math.Min(Position, _seek.Maximum);
        _updating = false;
        static string Format(long value) => $"{value / 60000}:{value / 1000 % 60:00}";
        _time.Text = Format(Position) + " / " + Format(Duration);
        _playIcon.Data = StreamGeometry.Parse(_playing ? "M8 19 C9.1 19 10 18.1 10 17 L10 7 C10 5.9 9.1 5 8 5 C6.9 5 6 5.9 6 7 V17 C6 18.1 6.9 19 8 19 z M14 7 V17 C14 18.1 14.9 19 16 19 C17.1 19 18 18.1 18 17 L18 7 C18 5.9 17.1 5 16 5 C14.9 5 14 5.9 14 7 z" : "M8 6.82 V17.18 C8 17.97 8.87 18.45 9.54 18.02 L17.68 12.84 C18.3 12.45 18.3 11.55 17.68 11.15 L9.54 5.98 C8.87 5.55 8 6.03 8 6.82 z");
        _muteIcon.Data = StreamGeometry.Parse(_muted ? "M3.63 3.63 C3.24 4.02 3.24 4.65 3.63 5.04 L7.29 8.7 L7 9 L4 9 C3.45 9 3 9.45 3 10 V14 C3 14.55 3.45 15 4 15 H7 L10.29 18.29 C10.92 18.92 12 18.47 12 17.58 V13.41 L16.18 17.59 C15.69 17.96 15.16 18.27 14.58 18.5 C14.22 18.65 14 19.03 14 19.42 C14 20.14 14.73 20.6 15.39 20.33 C16.19 20 16.94 19.56 17.61 19.02 L18.95 20.36 C19.34 20.75 19.97 20.75 20.36 20.36 C20.75 19.97 20.75 19.34 20.36 18.95 L5.05 3.63 C4.66 3.24 4.03 3.24 3.63 3.63 z M19 12 C19 12.82 18.85 13.61 18.59 14.34 L20.12 15.87 C20.68 14.7 21 13.39 21 12 C21 8.17 18.6 4.89 15.22 3.6 C14.63 3.37 14 3.83 14 4.46 V4.65 C14 5.03 14.25 5.36 14.61 5.5 C17.18 6.54 19 9.06 19 12 z M10.29 5.71 L10.12 5.88 L12 7.76 L12 6.41 C12 5.52 10.92 5.08 10.29 5.71 z M16.5 12 C16.5 10.23 15.48 8.71 14 7.97 V9.76 L16.48 12.24 C16.49 12.16 16.5 12.08 16.5 12 z" : "M3 10 V14 C3 14.55 3.45 15 4 15 H7 L10.29 18.29 C10.92 18.92 12 18.47 12 17.58 L12 6.41 C12 5.52 10.92 5.07 10.29 5.7 L7 9 L4 9 C3.45 9 3 9.45 3 10 z M16.5 12 C16.5 10.23 15.48 8.71 14 7.97 V16.02 C15.48 15.29 16.5 13.77 16.5 12 z M14 4.45 V4.65 C14 5.03 14.25 5.36 14.6 5.5 C17.18 6.53 19 9.06 19 12 C19 14.94 17.18 17.47 14.6 18.5 C14.24 18.64 14 18.97 14 19.35 V19.55 C14 20.18 14.63 20.62 15.21 20.4 C18.6 19.11 21 15.84 21 12 C21 8.16 18.6 4.89 15.21 3.6 C14.63 3.37 14 3.82 14 4.45 z");
        string command = _playing ? UiText.Get("Pause") : UiText.Get("Play");
        AutomationProperties.SetName(_play, command);
        AutomationProperties.SetName(_seek, UiText.Get("Video position"));
        string audioLabel = AudioOutputUnavailable ? UiText.Get("Audio output unavailable") : _muted ? UiText.Get("Unmute") : UiText.Get("Mute");
        AutomationProperties.SetName(_mute, audioLabel);
    }
}
