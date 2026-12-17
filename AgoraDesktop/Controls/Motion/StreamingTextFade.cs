using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// Match WebUI's draw-only text highlights. Keep the original shaped runs,
// line breaks, selectable ranges and inline math intact.
internal sealed class StreamingTextFade
{
    private readonly record struct Span(int Start, int End, long Born, double Initial);
    private readonly List<Span> _spans = new();

    public static double Progress(long born, long now) =>
        Stopwatch.GetElapsedTime(born, now).TotalMilliseconds / 500;

    public void Clear() => _spans.Clear();

    public void Add(int start, int length, long born, double initial = 0)
    {
        if (_spans.Count > 0)
        {
            var last = _spans[^1];
            if (last.End == start && last.Born == born && last.Initial == initial)
            {
                _spans[^1] = last with { End = start + length };
                return;
            }
        }
        _spans.Add(new(start, start + length, born, initial));
    }

    public bool Paint(TextBlock text, long now)
    {
        for (int i = _spans.Count - 1; i >= 0; i--)
            if (Alpha(_spans[i], now) >= 1) _spans.RemoveAt(i);
        if (_spans.Count == 0)
        {
            text.OpacityMask = null;
            return false;
        }
        if (!text.IsArrangeValid || text.Bounds.Width <= 0 || text.Bounds.Height <= 0) return true;
        var bounds = new Rect(text.Bounds.Size);
        var opaque = new GeometryGroup { FillRule = FillRule.EvenOdd };
        opaque.Children.Add(new RectangleGeometry(bounds));
        var mask = new DrawingGroup();
        using (var paint = mask.Open())
        {
            foreach (var span in _spans)
            {
                var alpha = new SolidColorBrush(Colors.White, Alpha(span, now));
                foreach (var box in text.TextLayout.HitTestTextRange(span.Start, span.End - span.Start))
                {
                    var rect = bounds.Intersect(box);
                    if (rect.Width <= 0 || rect.Height <= 0) continue;
                    opaque.Children.Add(new RectangleGeometry(rect));
                    paint.DrawRectangle(alpha, null, rect);
                }
            }
            paint.DrawGeometry(Brushes.White, null, opaque);
        }
        // Avalonia applies the mask to the rendered content bounds. Stretching
        // the full layout into a short line moves the fade onto earlier glyphs.
        // Keep the same DIP coordinates as TextLayout.HitTestTextRange.
        text.OpacityMask = new DrawingBrush(mask)
        {
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
        return true;
    }

    private static double Alpha(Span span, long now) => Math.Clamp(span.Initial + Progress(span.Born, now), 0, 1);
}
