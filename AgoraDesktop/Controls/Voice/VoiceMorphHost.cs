using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Keep the editor at its natural width while the call surface contracts. Reflowing the
// textbox every frame would wrap the draft and push the conversation up during entry.
public sealed class VoiceMorphHost : Panel
{
    private readonly FrameTimer _clock;
    private Border? _surface;
    private Control? _left, _right, _spectrum;
    private ScrollViewer? _attachments;
    private Control Composer => Children[0];
    private double _width, _height, _fade, _slide, _buttons;
    private (double Width, double Height, double Fade, double Slide, double Buttons) _from;
    private long _started;
    internal bool Active { get; private set; }

    public VoiceMorphHost()
    {
        _clock = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    internal void Initialize(Control left, Control right, Control spectrum)
    {
        _surface = new Border
        {
            IsVisible = false, IsHitTestVisible = false,
            BoxShadow = BoxShadows.Parse("0 2 3 0 #4D000000, 0 6 10 4 #26000000")
        };
        _surface.Bind(Border.BackgroundProperty, this.GetResourceObservable("Tonal2"));
        Children.Add(_surface);
        _surface.ZIndex = -1;
        _left = left;
        _right = right;
        _spectrum = spectrum;
        foreach (var item in new[] { left, right, spectrum })
        {
            item.IsVisible = false;
            Children.Add(item);
        }
    }

    internal void SetCall(bool active, bool reduced, Grid field, ScrollViewer attachments)
    {
        if (Active == active) return;
        Active = active;
        if (active)
        {
            field.Children.Remove(attachments);
            _attachments = attachments;
            Children.Add(attachments);
        }
        else
        {
            Children.Remove(attachments);
            field.Children.Insert(0, attachments);
            _attachments = null;
        }
        Composer.IsVisible = true;
        Composer.IsHitTestVisible = !active;
        _left!.IsHitTestVisible = _right!.IsHitTestVisible = active;
        _surface!.IsVisible = _left.IsVisible = _right.IsVisible = _spectrum!.IsVisible = true;
        _from = (_width, _height, _fade, _slide, _buttons);
        _started = Stopwatch.GetTimestamp();
        if (reduced) Finish();
        else { Tick(); _clock.Start(); }
    }

    private static double Spring(double ms, double damping)
    {
        double t = ms * Math.Sqrt(400) / 1000;
        double f = Math.Sqrt(1 - damping * damping);
        return 1 - Math.Exp(-damping * t) * (f == 0 ? 1 + t : Math.Cos(f * t) + damping / f * Math.Sin(f * t));
    }

    private void Tick()
    {
        double ms = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
        if (ms >= 480) { Finish(); return; }
        double Lerp(double from, double progress) => from + ((Active ? 1 : 0) - from) * progress;
        double Ease(int duration) => MotionClock.Standard.Ease(Math.Clamp(ms / duration, 0, 1));
        _width = Lerp(_from.Width, Spring(ms, .84));
        _height = Lerp(_from.Height, Spring(ms, 1));
        _slide = Lerp(_from.Slide, Active ? Spring(ms, .82) : Ease(200));
        _fade = Lerp(_from.Fade, Ease(220));
        _buttons = Lerp(_from.Buttons, Ease(Active ? 220 : 160));
        Apply();
    }

    private void Finish()
    {
        _clock.Stop();
        _width = _height = _slide = _fade = _buttons = Active ? 1 : 0;
        Apply();
        Composer.IsVisible = !Active;
        Composer.Clip = null;
        _surface!.IsVisible = _left!.IsVisible = _right!.IsVisible = _spectrum!.IsVisible = Active;
    }

    private void Apply()
    {
        Composer.Opacity = 1 - _fade;
        _spectrum!.Opacity = _fade;
        _left!.Opacity = _right!.Opacity = _buttons;
        InvalidateMeasure();
        InvalidateArrange();
    }

    private static bool Compact(double width) => width < 360;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_surface is not { IsVisible: true }) return base.MeasureOverride(availableSize);
        Composer.Measure(availableSize);
        _attachments?.Measure(availableSize);
        double h = Compact(availableSize.Width) ? 48 : 52;
        foreach (var item in new[] { _surface, _left!, _right!, _spectrum! }) item.Measure(new Size(availableSize.Width, h));
        double natural = Composer.DesiredSize.Height;
        double target = h + (_attachments?.DesiredSize.Height ?? 0);
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : Composer.DesiredSize.Width,
            natural + (target - natural) * _height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (_surface is not { IsVisible: true }) return base.ArrangeOverride(size);
        double width = size.Width;
        double h = Compact(width) ? 48 : 52;
        double slot = Math.Min(h - 4, Math.Max(0, (width - 108 - 36) / 4));
        double center = Math.Min(width, Compact(width) ? 108 : 116);
        double w = Math.Max(0, width + (center - width) * _width);
        double height = Math.Max(h, size.Height - (_attachments?.DesiredSize.Height ?? 0) * _height);
        double x = (width - w) / 2;
        _surface.CornerRadius = new CornerRadius(Math.Min(28, height / 2));
        _surface.Arrange(new Rect(x, size.Height - height, w, height));
        if (Composer.IsVisible)
        {
            var natural = Composer.DesiredSize.Height;
            Composer.Arrange(new Rect(0, size.Height - natural, width, natural));
            Composer.Clip = new RectangleGeometry(new Rect(x, natural - height, w, height), 26, 26);
        }
        _attachments?.Arrange(new Rect(0, 0, width, _attachments.DesiredSize.Height));
        _spectrum!.Arrange(new Rect((width - 72) / 2, size.Height - (h + 26) / 2, 72, 26));
        double side = slot * 2 + 8, gap = 10 + (side + 24) * (1 - _slide);
        double top = size.Height - (h + slot) / 2;
        _left!.Arrange(new Rect((width - center) / 2 - side - gap, top, side, slot));
        _right!.Arrange(new Rect((width + center) / 2 + gap, top, side, slot));
        return size;
    }
}
