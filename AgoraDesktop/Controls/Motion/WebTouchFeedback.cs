using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// material.css/ripple.js: feedback overlays the component fill, never replaces it.
public sealed class WebTouchFeedback : Control
{
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<WebTouchFeedback, CornerRadius>(nameof(CornerRadius));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<WebTouchFeedback>();
    public CornerRadius CornerRadius { get => GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public double StateAlpha => _state;
    public double WaveProgress => _waves.Count > 0 ? _waves[^1].Progress : 0;
    private readonly FrameTimer _clock;
    private readonly SplineEasing _ease = MotionClock.Standard;
    // Avalonia 12 has no common ButtonBase, so host lookup accepts either
    // concrete type. Binding to one alone drops the other family: ordinary
    // buttons lost their ripple and hover state layer, and toggles lost
    // theirs before this was widened.
    private Control? _owner;
    private bool _focusVisible;
    private double _state, _from, _target;
    private long _stateStart;
    private sealed class Wave(Point origin)
    {
        public readonly Point Origin = origin;
        public readonly long Started = Stopwatch.GetTimestamp();
        public long Exit;
        public double Progress;
    }
    private readonly List<Wave> _waves = new();
    private Wave? _held;
    private bool Reduced => (TopLevel.GetTopLevel(this) as MainWindow)?.FeedbackReducedMotion == true;

    static WebTouchFeedback() => AffectsRender<WebTouchFeedback>(ForegroundProperty, CornerRadiusProperty);

    public WebTouchFeedback()
    {
        IsHitTestVisible = false;
        _clock = new FrameTimer(this, Tick);
        SizeChanged += (_, _) => InvalidateVisual();
        AttachedToVisualTree += (_, _) => Attach();
        DetachedFromVisualTree += (_, _) => Detach();
    }

    private void Attach()
    {
        _owner = this.GetVisualAncestors().OfType<Control>().FirstOrDefault(IsHost);
        if (_owner is null) return;
        _focusVisible = _focusVisible && _owner.IsFocused;
        _owner.PointerEntered += PointerChanged;
        _owner.PointerExited += PointerChanged;
        _owner.GotFocus += Focused;
        _owner.LostFocus += Blurred;
        _owner.AddHandler(PointerPressedEvent, Pressed, RoutingStrategies.Tunnel, true);
        _owner.AddHandler(PointerReleasedEvent, Released, RoutingStrategies.Tunnel, true);
        _owner.AddHandler(PointerCaptureLostEvent, CaptureLost, RoutingStrategies.Bubble, true);
        _owner.AddHandler(KeyDownEvent, KeyPressed, RoutingStrategies.Tunnel, true);
        _owner.AddHandler(KeyUpEvent, KeyReleased, RoutingStrategies.Tunnel, true);
        _owner.PropertyChanged += OwnerChanged;
        UpdateState();
        if (_waves.Count != 0) { Tick(); if (_waves.Count != 0) _clock.Start(); }
    }

    private void Detach()
    {
        Release();
        _clock.Stop();
        if (_owner is null) return;
        _owner.PointerEntered -= PointerChanged;
        _owner.PointerExited -= PointerChanged;
        _owner.GotFocus -= Focused;
        _owner.LostFocus -= Blurred;
        _owner.RemoveHandler(PointerPressedEvent, Pressed);
        _owner.RemoveHandler(PointerReleasedEvent, Released);
        _owner.RemoveHandler(PointerCaptureLostEvent, CaptureLost);
        _owner.RemoveHandler(KeyDownEvent, KeyPressed);
        _owner.RemoveHandler(KeyUpEvent, KeyReleased);
        _owner.PropertyChanged -= OwnerChanged;
        _owner = null;
    }

    private void PointerChanged(object? sender, PointerEventArgs e) { if (e.Pointer.Type == PointerType.Mouse) UpdateState(); }
    private void Focused(object? sender, FocusChangedEventArgs e)
    {
        if (!ReferenceEquals(e.NewFocusedElement, _owner)) return;
        _focusVisible = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
        UpdateState();
    }
    private void Blurred(object? sender, FocusChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OldFocusedElement, _owner)) return;
        _focusVisible = false; Release(); UpdateState();
    }
    private void OwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsEffectivelyEnabledProperty) return;
        UpdateState();
        if (_owner?.IsEffectivelyEnabled != true) { _held = null; _waves.Clear(); InvalidateVisual(); }
    }
    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (Owns(e.Source) && e.GetCurrentPoint(_owner).Properties.IsLeftButtonPressed) Press(e.GetPosition(this));
    }
    private void Released(object? sender, PointerReleasedEventArgs e) => Release();
    private void CaptureLost(object? sender, PointerCaptureLostEventArgs e) => Release();
    private void KeyPressed(object? sender, KeyEventArgs e)
    {
        if (Owns(e.Source) && e.Key is Key.Space or Key.Enter && _held is null) Press(new Point(Bounds.Width / 2, Bounds.Height / 2));
    }
    private void KeyReleased(object? sender, KeyEventArgs e) { if (e.Key is Key.Space or Key.Enter) Release(); }

    private static bool IsHost(Control? control) => control is Button or ToggleButton;

    private bool Owns(object? source) => source is Visual visual && ReferenceEquals(
        IsHost(visual as Control) ? visual as Control :
        visual.GetVisualAncestors().OfType<Control>().FirstOrDefault(IsHost), _owner);

    private void UpdateState()
    {
        double target = _owner?.IsEffectivelyEnabled == true ? _focusVisible ? .1 : _owner.IsPointerOver ? .08 : 0 : 0;
        if (_target == target && _state == target) return;
        _from = _state; _target = target; _stateStart = Stopwatch.GetTimestamp();
        if (Reduced) _state = _target;
        _clock.Start(); InvalidateVisual();
    }

    private void Press(Point origin)
    {
        if (Reduced || _owner?.IsEffectivelyEnabled != true) return;
        // A new press can overlap the previous wave's exit.
        Release();
        _held = new Wave(origin);
        _waves.Add(_held);
        _clock.Start(); InvalidateVisual();
    }

    private void Release()
    {
        if (_held is null) return;
        _held.Exit = Math.Max(Stopwatch.GetTimestamp(), _held.Started + Stopwatch.Frequency * 450 / 1000);
        _held = null;
        _clock.Start();
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double Milliseconds(long start) => Stopwatch.GetElapsedTime(start, now).TotalMilliseconds;
        bool reduced = Reduced;
        double stateTime = reduced ? 1 : Math.Clamp(Milliseconds(_stateStart) / (_focusVisible ? 45 : 50), 0, 1);
        _state = _from + (_target - _from) * stateTime;
        bool moving = stateTime < 1;
        if (reduced) { _held = null; _waves.Clear(); }
        for (int i = _waves.Count - 1; i >= 0; i--)
        {
            var wave = _waves[i];
            double elapsed = Milliseconds(wave.Started);
            wave.Progress = elapsed < 450 ? .5 * _ease.Ease(elapsed / 450) :
                wave.Exit == 0 ? .5 : .5 + .5 * Math.Clamp(Milliseconds(wave.Exit) / 375, 0, 1);
            if (wave.Progress >= 1) _waves.RemoveAt(i);
            else if (elapsed < 450 || wave.Exit != 0) moving = true;
        }
        InvalidateVisual();
        if (!moving) _clock.Stop();
    }

    public override void Render(DrawingContext context)
    {
        if (_owner?.IsEffectivelyEnabled != true || Foreground is not ISolidColorBrush ink) return;
        var bounds = new Rect(Bounds.Size);
        double stateAlpha = _state;
        // A radius larger than half the short side would overlap the corner arcs and cut the
        // state layer into a broken shape; clamp so squares stay circles and wide rows stay pills.
        double maxRadius = Math.Min(bounds.Width, bounds.Height) / 2;
        var clip = new RoundedRect(bounds,
            Math.Min(CornerRadius.TopLeft, maxRadius), Math.Min(CornerRadius.TopRight, maxRadius),
            Math.Min(CornerRadius.BottomRight, maxRadius), Math.Min(CornerRadius.BottomLeft, maxRadius));
        using (context.PushClip(clip))
        {
            if (stateAlpha > 0) context.DrawRectangle(new SolidColorBrush(Color.FromRgb(ink.Color.R, ink.Color.G, ink.Color.B), stateAlpha), null, bounds);
            foreach (var wave in _waves)
                if (wave.Progress > 0) DrawWave(context, bounds, ink.Color, wave.Origin, wave.Progress);
        }
    }

    private static void DrawWave(DrawingContext context, Rect bounds, Color color, Point origin, double progress)
    {
        double radius = (Math.Sqrt(bounds.Width * bounds.Width + bounds.Height * bounds.Height) / 2 + 10) * 2.3 * 1.5 * progress;
        double mix = Math.Min(1, progress * 2);
        var center = new Point(origin.X + (bounds.Width / 2 - origin.X) * mix,
            origin.Y + (bounds.Height / 2 - origin.Y) * mix);
        double alpha = .1 * Math.Min(Math.Clamp(progress / .13, 0, 1), 1 - Math.Clamp((progress - .4) / .6, 0, 1));
        // The gradient spans exactly the wave circle in absolute units: webui's softCircle
        // falloff (plateau to a third of the radius, then out to zero), never stretched by
        // the button shape and never a flat disc.
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(center.X, center.Y, RelativeUnit.Absolute),
            GradientOrigin = new RelativePoint(center.X, center.Y, RelativeUnit.Absolute),
            RadiusX = new RelativeScalar(radius, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(radius, RelativeUnit.Absolute)
        };
        double[] stops = [0, 1d/3, 5d/12, .5, 7d/12, 2d/3, .75, 5d/6, 11d/12, 1];
        double[] weights = [1, 1, .95703, .84375, .68359, .5, .31641, .15625, .04297, 0];
        for (int i = 0; i < stops.Length; i++) brush.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)Math.Round(255 * alpha * weights[i]), color.R, color.G, color.B), stops[i]));
        // Absolute gradient coordinates are relative to the painted box.
        // Keep that box at the host origin, even for a press near an edge.
        context.DrawRectangle(brush, null, bounds);
    }
}
