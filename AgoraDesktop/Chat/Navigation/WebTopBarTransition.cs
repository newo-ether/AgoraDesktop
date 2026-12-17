using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// shell.js keeps an inert picture of the previous header until the incoming search/title frame settles.
public sealed class WebTopBarTransition : IDisposable
{
    private readonly Panel _host;
    private readonly Control _bar;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly FrameTimer _clock;
    private Image? _outgoing;
    private RenderTargetBitmap? _snapshot;
    private long _started;
    private double _enterMs, _exitMs, _fromScale, _toScale;
    public bool Active => _clock.IsEnabled;

    public WebTopBarTransition(Panel host, Control bar)
    {
        _host = host; _bar = bar;
        bar.RenderTransform = _scale; bar.RenderTransformOrigin = RelativePoint.Center;
        _clock = new FrameTimer(host, Tick);
    }

    public void Change(bool search, bool reduced, Action change)
    {
        Clear();
        if (_bar.Bounds.Width <= 0 || _bar.Bounds.Height <= 0) { change(); return; }
        var position = _bar.TranslatePoint(default, _host) ?? default;
        _snapshot = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(_bar.Bounds.Width), (int)Math.Ceiling(_bar.Bounds.Height)));
        _snapshot.Render(_bar);
        _outgoing = new Image { Source = _snapshot, Width = _bar.Bounds.Width, Height = _bar.Bounds.Height,
            Margin = new Thickness(position.X, position.Y, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Stretch = Stretch.Fill,
            RenderTransformOrigin = RelativePoint.Center, RenderTransform = new ScaleTransform(1, 1), ZIndex = _bar.ZIndex };
        Avalonia.Automation.AutomationProperties.SetAccessibilityView(_outgoing, Avalonia.Automation.AccessibilityView.Raw);
        _host.Children.Add(_outgoing);
        change();
        _enterMs = reduced ? 360 : search ? 400 : 360;
        _exitMs = reduced ? 300 : search ? 300 : 320;
        _fromScale = reduced ? 1 : search ? .94 : .97;
        _toScale = reduced ? 1 : search ? .97 : .94;
        _bar.Opacity = 0; _scale.ScaleX = _scale.ScaleY = _fromScale;
        _started = Stopwatch.GetTimestamp(); _clock.Start();
    }

    private void Tick()
    {
        double age = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
        double incoming = _ease.Ease(Math.Clamp(age / _enterMs, 0, 1));
        double outgoing = _ease.Ease(Math.Clamp(age / _exitMs, 0, 1));
        _bar.Opacity = incoming; _scale.ScaleX = _scale.ScaleY = _fromScale + (1 - _fromScale) * incoming;
        if (_outgoing is { RenderTransform: ScaleTransform scale } picture)
        {
            picture.Opacity = 1 - outgoing; scale.ScaleX = scale.ScaleY = 1 + (_toScale - 1) * outgoing;
        }
        if (age >= _enterMs) Clear();
    }

    private void Clear()
    {
        _clock.Stop(); _bar.Opacity = 1; _scale.ScaleX = _scale.ScaleY = 1;
        if (_outgoing is { } picture) { _host.Children.Remove(picture); picture.Source = null; _outgoing = null; }
        _snapshot?.Dispose(); _snapshot = null;
    }

    public void Dispose() => Clear();
}
