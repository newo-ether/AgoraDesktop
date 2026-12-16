using System;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// shell.js retains the outgoing payload until the 200ms replacement handoff.
public sealed class WebSnackbar : Border
{
    public Border Surface { get; }
    public SelectableTextBlock Message { get; }
    public Button CloseButton { get; }
    public bool IsShowing { get; private set; }
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly SplineEasing _easing = MotionClock.Standard;
    private readonly FrameTimer _clock;
    private string? _next;
    private bool _reduced;
    private double _fromAlpha, _fromScale = 1;
    private long _motionStart, _handoff, _expires;

    public WebSnackbar()
    {
        MaxWidth = 656;
        Padding = new Thickness(12, 10);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Bottom;
        IsVisible = false;
        Message = new SelectableTextBlock { Name = "SnackbarText", FontSize = 13, LineHeight = 19,
            FontWeight = FontWeight.Normal, LetterSpacing = .25, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 8, 6), VerticalAlignment = VerticalAlignment.Center };
        Message.Bind(TemplatedControl.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        var icon = new WebIcon { Width = 18, Height = 18,
            Data = StreamGeometry.Parse("M18.3 5.71 C17.91 5.32 17.28 5.32 16.89 5.71 L12 10.59 L7.11 5.7 C6.72 5.31 6.09 5.31 5.7 5.7 C5.31 6.09 5.31 6.72 5.7 7.11 L10.59 12 L5.7 16.89 C5.31 17.28 5.31 17.91 5.7 18.3 C6.09 18.69 6.72 18.69 7.11 18.3 L12 13.41 L16.89 18.3 C17.28 18.69 17.91 18.69 18.3 18.3 C18.69 17.91 18.69 17.28 18.3 16.89 L13.41 12 L18.3 7.11 C18.68 6.73 18.68 6.09 18.3 5.71 z") };
        CloseButton = new Button { Name = "SnackbarClose", Classes = { "preview" }, Width = 28, Height = 28,
            CornerRadius = new CornerRadius(14), Content = icon, VerticalAlignment = VerticalAlignment.Center };
        CloseButton.Bind(TemplatedControl.ForegroundProperty, this.GetResourceObservable("Muted"));
        Avalonia.Automation.AutomationProperties.SetName(CloseButton, "Cancel");
        ToolTip.SetTip(CloseButton, "Cancel");
        CloseButton.Click += (_, e) => { e.Handled = true; Dismiss(); };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,28"), Children = { Message, CloseButton } };
        Grid.SetColumn(CloseButton, 1);
        Surface = new Border { Name = "SnackbarSurface", MinHeight = 48, Padding = new Thickness(16, 0, 8, 0),
            CornerRadius = new CornerRadius(12), BoxShadow = BoxShadows.Parse("0 3 8 0 #40000000"),
            RenderTransform = _scale, RenderTransformOrigin = RelativePoint.Center, Child = row };
        Surface.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceHigh"));
        Child = Surface;
        _clock = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    public void Show(string text, bool reduced)
    {
        _reduced = reduced;
        _next = text;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (IsVisible && IsShowing)
        {
            BeginMotion(false, now);
            _handoff = now + Ticks(200);
        }
        else Install(text, now);
        _clock.Start();
    }

    public void Dismiss()
    {
        if (!IsVisible) return;
        _next = null;
        _handoff = _expires = 0;
        BeginMotion(false, System.Diagnostics.Stopwatch.GetTimestamp());
        _clock.Start();
    }

    private void Install(string text, long now)
    {
        Message.Text = text;
        IsVisible = true;
        Surface.Opacity = 0;
        _scale.ScaleX = _scale.ScaleY = _reduced ? 1 : .8;
        _handoff = 0;
        _expires = now + Ticks(4000);
        BeginMotion(true, now);
    }

    private void BeginMotion(bool visible, long now)
    {
        IsShowing = visible;
        Surface.IsHitTestVisible = visible;
        CloseButton.Focusable = visible;
        Message.Focusable = visible;
        Avalonia.Automation.AutomationProperties.SetAccessibilityView(Surface, visible
            ? Avalonia.Automation.AccessibilityView.Default : Avalonia.Automation.AccessibilityView.Raw);
        _fromAlpha = Surface.Opacity;
        _fromScale = _scale.ScaleX;
        _motionStart = now;
    }

    private void Tick()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_handoff != 0 && now >= _handoff && _next is { } pending) Install(pending, now);
        if (_expires != 0 && now >= _expires) { Dismiss(); return; }
        double elapsed = (double)(now - _motionStart) / Ticks(400);
        double progress = _easing.Ease(Math.Clamp(elapsed, 0, 1));
        Surface.Opacity = _fromAlpha + ((IsShowing ? 1 : 0) - _fromAlpha) * progress;
        double targetScale = _reduced || IsShowing ? 1 : .8;
        _scale.ScaleX = _scale.ScaleY = _reduced ? 1 : _fromScale + (targetScale - _fromScale) * progress;
        if (elapsed >= 1 && !IsShowing && _handoff == 0 && _next is null)
        {
            IsVisible = false;
            _clock.Stop();
        }
    }

    private static long Ticks(int milliseconds) => System.Diagnostics.Stopwatch.Frequency * milliseconds / 1000;
}
