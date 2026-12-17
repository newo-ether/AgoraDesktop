using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// Page bodies retain their measured width while the host interpolates height and horizontal travel.
public sealed class WebInteractionPages : Panel
{
    private Control? _current;
    private Control? _outgoing;
    private FrameTimer? _motion;
    private double _progress = 1;
    private double _fromHeight;
    private int _direction;
    private bool _reduced;

    public WebInteractionPages() => ClipToBounds = true;

    public void Show(Control content, int direction, bool reduced)
    {
        _motion?.Stop();
        if (_outgoing is not null) Children.Remove(_outgoing);
        _outgoing = _current;
        _fromHeight = Bounds.Height;
        _current = content;
        _direction = direction;
        _reduced = reduced;
        Children.Add(content);
        if (_outgoing is null || reduced || direction == 0)
        {
            if (_outgoing is not null) Children.Remove(_outgoing);
            _outgoing = null;
            _progress = 1;
            InvalidateMeasure();
            return;
        }
        _outgoing.IsEnabled = false;
        _outgoing.IsHitTestVisible = false;
        _progress = 0;
        var start = DateTime.UtcNow;
        var easing = MotionClock.Standard;
        _motion = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / 350);
            _progress = easing.Ease(elapsed);
            InvalidateMeasure();
            if (elapsed < 1) return;
            _motion?.Stop();
            if (_outgoing is not null) Children.Remove(_outgoing);
            _outgoing = null;
        });
        _motion.Start();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _current?.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        _outgoing?.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        double height = _current?.DesiredSize.Height ?? 0;
        if (_outgoing is not null && !_reduced) height = _fromHeight + (height - _fromHeight) * _progress;
        return new Size(availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_current is not null)
        {
            _current.RenderTransform = new TranslateTransform(_direction * finalSize.Width * (1 - _progress), 0);
            _current.Arrange(new Rect(0, 0, finalSize.Width, _current.DesiredSize.Height));
        }
        if (_outgoing is not null)
        {
            _outgoing.RenderTransform = new TranslateTransform(-_direction * finalSize.Width * _progress, 0);
            _outgoing.Arrange(new Rect(0, 0, finalSize.Width, _outgoing.DesiredSize.Height));
        }
        return finalSize;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _motion?.Stop();
        base.OnDetachedFromVisualTree(e);
    }
}
