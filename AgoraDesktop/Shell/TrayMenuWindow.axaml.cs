using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using System.Diagnostics;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AgoraDesktop;

/// <summary>
/// The tray context menu. It is a normal Avalonia window rather than a native
/// menu so it follows the product's Material surface, and it positions itself
/// above the cursor like a shell menu.
/// </summary>
public partial class TrayMenuWindow : Window
{
    private readonly Action _open;
    private readonly Action _newChat;
    private readonly Action _settings;
    private readonly Action _quit;
    private bool _placed, _closing;
    private readonly ScaleTransform _scale = new();
    private FrameTimer? _motion;
    public bool ReducedMotion { get; init; }

    public TrayMenuWindow() : this(() => { }, () => { }, () => { }, () => { }) { }

    public TrayMenuWindow(Action open, Action newChat, Action settings, Action quit)
    {
        _open = open;
        _newChat = newChat;
        _settings = settings;
        _quit = quit;
        InitializeComponent();
        MenuSurface.RenderTransform = _scale;
        Closed += (_, _) => _motion?.Stop();
        Deactivated += (_, _) => Dismiss();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Dismiss();
        };
        Opened += (_, _) => Dispatcher.UIThread.Post(PlaceNearCursor, DispatcherPriority.Loaded);
    }

    public void ShowNear(PixelPoint cursor)
    {
        OpenLabel.Text = UiText.Get("Open Agora");
        NewChatLabel.Text = UiText.Get("New Chat");
        SettingsLabel.Text = UiText.Get("Settings");
        QuitLabel.Text = UiText.Get("Quit Agora");
        Position = cursor;
        Show();
    }

    private void PlaceNearCursor()
    {
        if (_placed || _closing) return;
        _placed = true;
        double scaling = RenderScaling <= 0 ? 1 : RenderScaling;
        var width = (int)Math.Round(Bounds.Width * scaling);
        var height = (int)Math.Round(Bounds.Height * scaling);
        int x = Position.X - width + 16;
        int y = Position.Y - height - 8;
        if (Screens.ScreenFromPoint(new PixelPoint(Position.X, Position.Y)) is { } screen)
        {
            var area = screen.WorkingArea;
            if (y < area.Y) y = Position.Y + 8;
            if (x + width > area.Right) x = area.Right - width;
            if (x < area.X) x = area.X;
        }
        bool above = y < Position.Y;
        Position = new PixelPoint(x, y);
        MenuSurface.RenderTransformOrigin = new RelativePoint(1, above ? 1 : 0, RelativeUnit.Relative);
        Animate(true);
        Activate();
        OpenItem.Focus();
    }

    internal void Dismiss(Action? action = null)
    {
        if (_closing) return;
        _closing = true;
        MenuSurface.IsHitTestVisible = false;
        Animate(false, action);
    }

    private void Animate(bool opening, Action? action = null)
    {
        _motion?.Stop();
        double start = MenuSurface.Opacity;
        long began = Stopwatch.GetTimestamp();
        var ease = MotionClock.Standard;
        _motion = new FrameTimer(this, () =>
        {
            double t = Math.Min(1, Stopwatch.GetElapsedTime(began).TotalMilliseconds / (opening ? 200 : 140));
            double value = start + ((opening ? 1 : 0) - start) * ease.Ease(t);
            MenuSurface.Opacity = value;
            _scale.ScaleX = _scale.ScaleY = ReducedMotion ? 1 : .88 + .12 * value;
            if (t < 1) return;
            _motion!.Stop();
            if (!opening) { Close(); action?.Invoke(); }
        });
        _motion.Start();
    }

    private void OpenClick(object? sender, RoutedEventArgs e) => Dismiss(_open);

    private void NewChatClick(object? sender, RoutedEventArgs e) => Dismiss(_newChat);

    private void SettingsClick(object? sender, RoutedEventArgs e) => Dismiss(_settings);

    private void QuitClick(object? sender, RoutedEventArgs e) => Dismiss(_quit);
}
