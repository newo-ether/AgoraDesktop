using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// Shared by settings rows, compact menus and the ToggleSwitch template.
public sealed class MaterialSwitch : Control
{
    // A save can replace the whole settings group. Continue from the painted position
    // of the same row on the same page, without animating the initial page load.
    private readonly record struct Pose(double Travel, double Size, long At);
    private static readonly ConditionalWeakTable<DesktopSettingsPage, Dictionary<(string, string?), Pose>> Poses = new();
    private DesktopSettingsPage? _page;
    private (string, string?) _key;
    private ToggleButton? _owner;
    private readonly FrameTimer _clock;
    private readonly double _scale;
    private bool _pressed;
    private double _travel, _velocity, _size = 16, _sizeVelocity;
    private long _last;
    public bool IsChecked { get; private set; }
    public double ThumbSize => _size * _scale;

    public MaterialSwitch() : this(true) { }

    public MaterialSwitch(bool fullSize)
    {
        _scale = fullSize ? 1 : .7;
        Width = 52 * _scale; Height = 32 * _scale; IsHitTestVisible = false;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        _clock = new FrameTimer(this, Tick);
        AttachedToVisualTree += (_, _) =>
        {
            _owner = this.FindAncestorOfType<ToggleButton>();
            if (_owner is null) return;
            _owner.PropertyChanged += OwnerChanged;
            IsChecked = _owner.IsChecked == true;
            _pressed = _owner.IsPressed && _owner.IsEffectivelyEnabled;
            Snap();
            if (_owner.Name is { Length: > 0 } name && this.FindAncestorOfType<DesktopSettingsPage>() is { } page)
            {
                _page = page;
                _key = (name, AutomationProperties.GetName(_owner));
                if (Poses.GetOrCreateValue(page).Remove(_key, out var pose) &&
                    Stopwatch.GetElapsedTime(pose.At).TotalMilliseconds < 350 && !Reduced &&
                    (pose.Travel != _travel || pose.Size != _size))
                {
                    _travel = pose.Travel; _size = pose.Size;
                    Animate();
                }
            }
            InvalidateVisual();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_page is not null)
                Poses.GetOrCreateValue(_page)[_key] = new(_travel, _size, Stopwatch.GetTimestamp());
            _page = null;
            _clock.Stop();
            if (_owner is not null) _owner.PropertyChanged -= OwnerChanged;
            _owner = null;
        };
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private bool Reduced => (TopLevel.GetTopLevel(this) as MainWindow)?.FeedbackReducedMotion == true;
    private double TravelTarget => IsChecked ? 1 : 0;
    private double SizeTarget => _pressed ? 28 : IsChecked ? 24 : 16;

    private void OwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (_owner is null || (change.Property != ToggleButton.IsCheckedProperty &&
            change.Property != Button.IsPressedProperty && change.Property != IsEffectivelyEnabledProperty)) return;
        bool next = _owner.IsChecked == true;
        bool down = _owner.IsPressed && _owner.IsEffectivelyEnabled;
        if (IsChecked == next && _pressed == down)
        {
            if (change.Property == IsEffectivelyEnabledProperty) InvalidateVisual();
            return;
        }
        // IsChecked can change before the pointer releases. Press affects only the
        // diameter, never the thumb's current position or its direction of travel.
        IsChecked = next;
        _pressed = down;
        if (Reduced) Snap();
        else Animate();
        InvalidateVisual();
    }

    private void Snap()
    {
        _travel = TravelTarget; _size = SizeTarget;
        _velocity = _sizeVelocity = 0;
        _clock.Stop();
    }

    private void Animate()
    {
        if (_clock.IsEnabled) return;
        _last = Stopwatch.GetTimestamp();
        _clock.Start();
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Min(Stopwatch.GetElapsedTime(_last, now).TotalSeconds, .05);
        _last = now;
        int steps = Math.Max(1, (int)Math.Ceiling(dt / .002));
        void Step(ref double value, ref double velocity, double target)
        {
            for (int i = 0; i < steps; i++)
            {
                velocity += (1000 * (target - value) - 2 * .9 * Math.Sqrt(1000) * velocity) * dt / steps;
                value += velocity * dt / steps;
            }
        }
        Step(ref _travel, ref _velocity, TravelTarget);
        Step(ref _size, ref _sizeVelocity, SizeTarget);
        if (Math.Abs(_travel - TravelTarget) < .001 && Math.Abs(_size - SizeTarget) < .01 &&
            Math.Abs(_velocity) < .01 && Math.Abs(_sizeVelocity) < .1) Snap();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double progress = Math.Clamp(_travel, 0, 1);
        IBrush? Blend(string off, string on)
        {
            this.TryFindResource(off, ActualThemeVariant, out var from);
            this.TryFindResource(on, ActualThemeVariant, out var to);
            if (progress <= 0 || from is not ISolidColorBrush a) return from as IBrush;
            if (progress >= 1 || to is not ISolidColorBrush b) return to as IBrush;
            byte Mix(byte x, byte y) => (byte)Math.Round(x + (y - x) * progress);
            return new SolidColorBrush(Color.FromArgb(Mix(a.Color.A, b.Color.A), Mix(a.Color.R, b.Color.R),
                Mix(a.Color.G, b.Color.G), Mix(a.Color.B, b.Color.B)));
        }
        var track = new Rect(_scale, _scale, 50 * _scale, 30 * _scale);
        double corner = 16 * _scale;
        IBrush? thumb;
        if (IsEffectivelyEnabled)
        {
            context.DrawRectangle(Blend("SurfaceHighest", "Primary"), new Pen(Blend("Outline", "Primary"), 2 * _scale),
                track, corner, corner);
            thumb = Blend("Outline", "OnPrimary");
        }
        else
        {
            // Material disabled colors are surface-based, independent of the accent.
            this.TryFindResource("Surface", ActualThemeVariant, out var surface);
            this.TryFindResource("DisabledFill", ActualThemeVariant, out var fill);
            var bounds = track.Inflate(_scale);
            context.DrawRectangle(surface as IBrush, null, bounds, corner, corner);
            if (IsChecked)
                context.DrawRectangle(fill as IBrush, null, bounds, corner, corner);
            else
                context.DrawRectangle(null, new Pen(fill as IBrush, 2 * _scale), track, corner, corner);
            thumb = Blend("DisabledInk", "Surface");
        }
        double radius = ThumbSize / 2;
        context.DrawEllipse(thumb, null,
            new Point(Bounds.Width / 2 + (progress * 20 - 10) * _scale, Bounds.Height / 2), radius, radius);
    }
}
