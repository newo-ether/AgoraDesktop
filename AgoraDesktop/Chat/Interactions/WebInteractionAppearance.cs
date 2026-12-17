using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// InteractionBar retains its card while height, opacity and bottom-centred scale leave together.
public sealed class WebInteractionAppearance : Decorator
{
    private readonly bool _reduced;
    private readonly ScaleTransform _scale = new(1, 1);
    private FrameTimer? _motion;
    private double _progress;
    private double _height;
    private bool _visible;
    internal double FullHeight => _height;
    internal double Spatial => _reduced ? _visible ? 1 : 0 : _progress;

    public WebInteractionAppearance(bool reduced)
    {
        _reduced = reduced;
        DetachedFromVisualTree += (_, _) => _motion?.Stop();
    }

    public void Show(Control card)
    {
        Child = card;
        card.RenderTransformOrigin = new RelativePoint(.5, 1, RelativeUnit.Relative);
        card.RenderTransform = _scale;
        Draw();
        if (_visible) return;
        _visible = true;
        Animate(1, null);
    }

    public void Hide(Action completed)
    {
        if (!_visible) return;
        _visible = false;
        if (Child is { } card) card.IsEnabled = card.IsHitTestVisible = false;
        Animate(0, completed);
    }

    private void Animate(double target, Action? completed)
    {
        _motion?.Stop();
        double from = _progress;
        Draw();
        var started = DateTime.UtcNow;
        var easing = MotionClock.Standard;
        _motion = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / 180);
            _progress = from + (target - from) * easing.Ease(elapsed);
            Draw();
            if (elapsed < 1) return;
            _motion?.Stop();
            completed?.Invoke();
        });
        _motion.Start();
    }

    private void Draw()
    {
        if (Child is { } card) card.Opacity = _progress;
        _scale.ScaleX = _scale.ScaleY = _reduced ? 1 : .96 + .04 * _progress;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Child?.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        _height = Child?.DesiredSize.Height ?? 0;
        return new Size(Child?.DesiredSize.Width ?? 0, _height * Spatial);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(0, finalSize.Height - _height, finalSize.Width, _height));
        return finalSize;
    }
}
