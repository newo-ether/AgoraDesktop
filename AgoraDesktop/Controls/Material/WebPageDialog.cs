using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Centered WebUI dialog: retained modal ownership includes its 150ms exit.
public class WebPageDialog : Grid
{
    protected TextBlock Heading { get; }
    public Border Surface { get; }
    public StackPanel Section { get; } = new() { Margin = new Thickness(24) };
    public StackPanel Footer { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 8,
        Margin = new Thickness(0, 24, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
    protected readonly Border _scrim = new() { Background = new SolidColorBrush(Color.FromArgb(82, 0, 0, 0)) };
    private readonly TranslateTransform _translation = new();
    private readonly ScaleTransform? _scale;
    protected readonly bool _reduced;
    private readonly TaskCompletionSource<string?> _completion = new();
    private FrameTimer? _motion;
    protected bool IsClosing { get; private set; }
    public Task<string?> Completion => _completion.Task;
    public bool CanDismiss { get; set; } = true;
    private double _preferredWidth = 480;
    public double PreferredWidth
    {
        get => _preferredWidth;
        set { _preferredWidth = value; Resize(); }
    }

    public WebPageDialog(string title, bool reduced, bool scaleFromCenter = false)
    {
        Name = "PageDialogLayer";
        Focusable = true;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        _reduced = reduced;
        if (scaleFromCenter && !reduced) _scale = new ScaleTransform(.9, .9);
        Heading = new TextBlock { Name = "PageDialogTitle", Text = title, FontSize = 23, LineHeight = 29,
            FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 16) };
        Section.Children.Add(Heading);
        Surface = new Border { Name = "PageDialogSurface", CornerRadius = new CornerRadius(28), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = Section },
            RenderTransform = _scale is null ? _translation : _scale };
        Surface.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainer"));
        Children.Add(_scrim); Children.Add(Surface);
        _scrim.PointerPressed += (_, e) => { Dismiss(); e.Handled = true; };
        // Consume only Escape. Marking any other KeyDown as handled makes Avalonia drop the
        // WM_CHAR that follows it, which would silently block typing in the dialog's fields.
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { Dismiss(); e.Handled = true; } };
        SizeChanged += (_, _) => Resize();
        AttachedToVisualTree += (_, _) => { Resize(); Animate(false); };
        DetachedFromVisualTree += (_, _) => _motion?.Stop();
    }

    protected virtual void Resize()
    {
        Surface.Width = Math.Min(PreferredWidth, Math.Max(0, Bounds.Width - 32));
        Surface.MaxHeight = Math.Max(0, Bounds.Height - 48);
    }

    public void Dismiss(string? result = null)
    {
        if (IsClosing || !CanDismiss) return;
        IsClosing = true;
        Section.IsHitTestVisible = false;
        Focus();
        Animate(true, () => _completion.TrySetResult(result));
    }

    protected virtual void Animate(bool closing, Action? finish = null)
    {
        _motion?.Stop();
        if (_reduced) { Surface.Opacity = _scrim.Opacity = closing ? 0 : 1; _translation.Y = 0; finish?.Invoke(); return; }
        double fromAlpha = closing ? Surface.Opacity : 0, fromY = closing ? _translation.Y : 20;
        double scrimAlpha = closing ? _scrim.Opacity : 0;
        Surface.Opacity = fromAlpha; _scrim.Opacity = scrimAlpha; _translation.Y = fromY;
        var ease = closing ? MotionClock.Bezier(.3, 0, 1, 1) : MotionClock.Bezier(.2, 0, 0, 1);
        double fromScale = _scale?.ScaleX ?? 1;
        long started = Stopwatch.GetTimestamp();
        _motion = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / (closing ? 150 : 220));
            double progress = ease.Ease(elapsed);
            Surface.Opacity = fromAlpha + ((closing ? 0 : 1) - fromAlpha) * progress;
            _scrim.Opacity = scrimAlpha + ((closing ? 0 : 1) - scrimAlpha) * progress;
            if (_scale is not null)
                _scale.ScaleX = _scale.ScaleY = fromScale + ((closing ? .94 : 1) - fromScale) * progress;
            else _translation.Y = fromY + ((closing ? -10 : 0) - fromY) * progress;
            if (elapsed < 1) return;
            _motion?.Stop(); finish?.Invoke();
        });
        _motion.Start();
    }
}
