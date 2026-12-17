using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// RetryActivity preserves complete text geometry while glyph paint and the caret dot advance.
public sealed class WebRetryActivity : Panel
{
    private readonly List<TextBlock> _glyphs = new();
    private readonly List<double> _edges = new() { 0 };
    private readonly GenerationDot _dot;
    private readonly SplineEasing _ease = MotionClock.LinearOutSlowIn;
    private readonly bool _reduced;
    private readonly double _duration;
    private DateTime? _started;
    private FrameTimer? _clock;
    private double _progress;
    public string Label { get; }
    public double Progress => _progress;
    public double DotLeft { get; private set; }

    public WebRetryActivity(string label, bool reduced)
    {
        Label = label; _reduced = reduced;
        MinHeight = 24;
        AutomationProperties.SetName(this, label);
        var elements = StringInfo.GetTextElementEnumerator(label);
        while (elements.MoveNext())
        {
            var glyph = new TextBlock { Text = elements.GetTextElement(), FontSize = 16, LineHeight = 24,
                Opacity = reduced ? 1 : 0, IsHitTestVisible = false };
            glyph.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("FaintInk"));
            AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
            _glyphs.Add(glyph); Children.Add(glyph);
        }
        _duration = Math.Clamp(_glyphs.Count * 27, 225, 600);
        _dot = new GenerationDot(reduced) { VerticalAlignment = VerticalAlignment.Top };
        Children.Add(_dot);
        AttachedToVisualTree += (_, _) =>
        {
            _started ??= DateTime.UtcNow;
            _clock?.Stop();
            if (_reduced) { Paint(); return; }
            _clock = new FrameTimer(this, Paint);
            Paint(); _clock.Start();
        };
        DetachedFromVisualTree += (_, _) => _clock?.Stop();
    }

    private void Paint()
    {
        double elapsed = _started is null ? 0 : Math.Min(1, (DateTime.UtcNow - _started.Value).TotalMilliseconds / _duration);
        _progress = _glyphs.Count * (_reduced ? 1 : _ease.Ease(elapsed));
        for (int index = 0; index < _glyphs.Count; index++) _glyphs[index].Opacity = Math.Clamp(_progress - index, 0, 1);
        InvalidateArrange();
        if (_reduced || elapsed >= 1) _clock?.Stop();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _edges.Clear(); _edges.Add(0);
        double width = 0;
        foreach (var glyph in _glyphs)
        {
            glyph.Measure(Size.Infinity); width += glyph.DesiredSize.Width; _edges.Add(width);
        }
        _dot.Measure(Size.Infinity);
        return new Size(Math.Min(availableSize.Width, width), 24);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (int index = 0; index < _glyphs.Count; index++)
            _glyphs[index].Arrange(new Rect(_edges[index], 0, _edges[index + 1] - _edges[index], 24));
        if (_glyphs.Count == 0) DotLeft = 8;
        else
        {
            int low = Math.Min(_glyphs.Count - 1, (int)Math.Floor(_progress));
            DotLeft = _edges[low] + (_edges[low + 1] - _edges[low]) * (_progress - low) + 8;
        }
        _dot.Arrange(new Rect(DotLeft, 6.5, 11, 11));
        return finalSize;
    }
}
