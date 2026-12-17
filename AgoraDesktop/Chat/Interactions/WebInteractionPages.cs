using System;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

// Page bodies retain their measured width while the host interpolates height.
public sealed class WebInteractionPages : Panel
{
    private Control? _current;
    private Control? _outgoing;
    private readonly MaterialPageFade fade;
    private double _progress = 1;
    private double _fromHeight;

    public WebInteractionPages()
    {
        ClipToBounds = true;
        fade = new MaterialPageFade(this);
        DetachedFromVisualTree += (_, _) => fade.Finish();
    }

    public void Show(Control content, bool changed, bool reduced)
    {
        fade.Finish();
        var old = _current;
        _fromHeight = Bounds.Height;
        _current = content;
        Children.Add(content);
        if (old is null) return;
        if (!changed || reduced) { Children.Remove(old); return; }
        _outgoing = old;
        fade.Start(old, content, () =>
        {
            Children.Remove(old);
            _outgoing = null;
        }, progress =>
        {
            _progress = progress;
            InvalidateMeasure();
        });
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _current?.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        _outgoing?.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        double height = _current?.DesiredSize.Height ?? 0;
        if (_outgoing is not null) height = _fromHeight + (height - _fromHeight) * _progress;
        return new Size(availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_current is not null)
        {
            _current.Arrange(new Rect(0, 0, finalSize.Width, _current.DesiredSize.Height));
        }
        if (_outgoing is not null)
        {
            _outgoing.Arrange(new Rect(0, 0, finalSize.Width, _outgoing.DesiredSize.Height));
        }
        return finalSize;
    }
}
