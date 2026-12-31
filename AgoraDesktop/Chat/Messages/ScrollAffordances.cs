using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class ScrollAffordances(
    Visual clock, ScrollViewer MessageScroll, Border BottomSurface, Grid ScrollBottomSlot, MaterialButton ScrollBottomButton,
    Func<bool> reduced, Func<(double Height, double Lift, bool Expanded)> insets, Func<ScrollAffordances.ScrollContext> current)
{
    internal readonly record struct ScrollContext(string? Conversation, bool Blocked, bool HasNewer, bool OwnsMotion, bool PinnedLive);

    private bool ReducedMotion => reduced();
    private readonly ScaleTransform _bottomScale = new(.6, .6);
    private FrameTimer? _bottomAppearance;
    private bool _bottomShown;
    private string? _bottomConversation;
    private double _bottomTop, _bottomTravel;
    private bool _bottomHeading, _bottomNear = true;

    internal void Track()
    {
        var context = current();
        if (_bottomConversation != context.Conversation)
        {
            _bottomConversation = context.Conversation;
            _bottomTop = MessageScroll.Offset.Y; _bottomTravel = 0; _bottomHeading = false; _bottomNear = true;
        }
        double delta = MessageScroll.Offset.Y - _bottomTop;
        if (delta != 0 && !context.OwnsMotion)
        {
            _bottomTravel = Math.Sign(delta) == Math.Sign(_bottomTravel) ? _bottomTravel + delta : delta;
            if (Math.Abs(_bottomTravel) >= 32) { _bottomHeading = _bottomTravel > 0; _bottomTravel = 0; }
        }
        _bottomTop = MessageScroll.Offset.Y;
        Update();
    }

    internal void Stop() => _bottomAppearance?.Stop();

    internal void Initialize()
    {
        BottomSurface.Opacity = 0;
        BottomSurface.RenderTransform = _bottomScale;
        BottomSurface.RenderTransformOrigin = RelativePoint.Center;
    }

    private void SetScrollBottomVisible(bool visible)
    {
        if (_bottomShown == visible) return;
        _bottomShown = visible;
        if (visible && !ScrollBottomSlot.IsVisible) _bottomScale.ScaleX = _bottomScale.ScaleY = ReducedMotion ? 1 : .6;
        ScrollBottomSlot.IsVisible = true;
        ScrollBottomSlot.IsHitTestVisible = visible;
        ScrollBottomButton.Focusable = visible;
        AutomationProperties.SetAccessibilityView(ScrollBottomSlot, visible ? AccessibilityView.Default : AccessibilityView.Raw);
        _bottomAppearance?.Stop();
        double fromAlpha = BottomSurface.Opacity, fromScale = _bottomScale.ScaleX;
        double toScale = ReducedMotion || visible ? 1 : .6;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var ease = MotionClock.Standard;
        _bottomAppearance = new FrameTimer(clock, () =>
        {
            double elapsed = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / 400);
            double progress = ease.Ease(elapsed);
            BottomSurface.Opacity = fromAlpha + ((visible ? 1 : 0) - fromAlpha) * progress;
            _bottomScale.ScaleX = _bottomScale.ScaleY = ReducedMotion ? 1 : fromScale + (toScale - fromScale) * progress;
            double a = BottomSurface.Opacity;
            BottomSurface.BoxShadow = new BoxShadows(
                new BoxShadow { OffsetY = a, Blur = 3 * a, Color = Color.FromArgb((byte)Math.Round(85 * a), 0, 0, 0) },
                [new BoxShadow { OffsetY = 4 * a, Blur = 8 * a, Spread = 3 * a, Color = Color.FromArgb((byte)Math.Round(34 * a), 0, 0, 0) }]);
            if (elapsed < 1) return;
            _bottomAppearance?.Stop(); ScrollBottomSlot.IsVisible = visible;
        });
        _bottomAppearance.Start();
    }

    private (double Start, double End)? _maskStops;

    internal void UpdateMessageMask()
    {
        if (MessageScroll is null || MessageScroll.Bounds.Height <= 0) return;
        double height = MessageScroll.Bounds.Height;
        var layout = insets();
        double bottom = layout.Expanded ? 0 : layout.Height;
        double start = Math.Clamp((height - bottom) / height, 0, 1);
        double end = Math.Clamp((height - bottom + 40) / height, start, 1);
        // Scroll position and drawer travel do not change the vertical fade.
        if (_maskStops == (start, end)) return;
        _maskStops = (start, end);
        MessageScroll.OpacityMask = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative), GradientStops = new GradientStops
            { new GradientStop(Colors.Black, 0), new GradientStop(Colors.Black, start),
                new GradientStop(Colors.Transparent, end), new GradientStop(Colors.Transparent, 1) } };
    }

    internal void Update()
    {
        var context = current();
        double remaining = MessageScroll.Extent.Height - MessageScroll.Viewport.Height - MessageScroll.Offset.Y;
        _bottomNear = !context.HasNewer && remaining <= (_bottomNear ? 96 : 48);
        SetScrollBottomVisible(!context.Blocked && _bottomHeading && !_bottomNear && !context.OwnsMotion && !context.PinnedLive);
        var layout = insets();
        ScrollBottomSlot.Margin = new Thickness(0, 0, 0, layout.Height + layout.Lift + 8);
        UpdateMessageMask();
    }
}
