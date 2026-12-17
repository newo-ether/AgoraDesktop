using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    // Each published delta has one birth time. Re-parsing the open paragraph
    // must not restart the fade of text the reader has already seen.
    private const double FadeMilliseconds = 500;
    private readonly record struct FadeRange(int Start, int End, long Born);
    private readonly List<FadeRange> _births = new();
    private readonly Dictionary<WebSearchText, List<FadeRange>> _fading = new();
    private readonly FrameTimer _fadeClock;
    private string _published = "";

    private void UpdateStream(string source)
    {
        int prefix = 0;
        while (prefix < source.Length && prefix < _published.Length && source[prefix] == _published[prefix]) prefix++;
        _published = source;
        long now = Stopwatch.GetTimestamp();
        _births.RemoveAll(range => range.Start >= prefix || Elapsed(range, now) >= 1);
        if (_births.Count > 0 && _births[^1].End > prefix)
            _births[^1] = _births[^1] with { End = prefix };
        if ((TopLevel.GetTopLevel(this) as MainWindow)?.FeedbackReducedMotion == true)
            _births.Clear();
        else if (_streaming && source.Length > prefix)
            _births.Add(new FadeRange(prefix, source.Length, now));

        if (_births.Count == 0)
        {
            foreach (var text in _fading.Keys) text.OpacityMask = null;
            _fading.Clear();
            _fadeClock.Stop();
            return;
        }
        // Retained paragraphs keep their current alpha until the next paint.
        // Clearing every mask here can expose one fully opaque frame per delta.
        var expired = new HashSet<WebSearchText>(_fading.Keys);
        foreach (var block in _text)
        {
            if (block is not WebSearchText text) continue;
            if (_fading.TryGetValue(text, out var previous)) previous.Clear();
            var map = text.SourcePositions;
            int birth = 0;
            for (int i = 0; i < map.Length; i++)
            {
                if (map[i] < 0) continue;
                while (birth < _births.Count && map[i] >= _births[birth].End) birth++;
                if (birth == _births.Count) break;
                if (map[i] < _births[birth].Start) continue;
                int first = i;
                var range = _births[birth];
                while (i + 1 < map.Length && map[i + 1] >= range.Start && map[i + 1] < range.End) i++;
                if (!_fading.TryGetValue(text, out var spans)) _fading.Add(text, spans = new());
                expired.Remove(text);
                spans.Add(new FadeRange(first, i + 1, range.Born));
            }
        }
        foreach (var text in expired)
        {
            text.OpacityMask = null;
            _fading.Remove(text);
        }
        if (_fading.Count > 0)
        {
            // The first frame needs fresh line metrics before the compositor sees it.
            LayoutUpdated -= FirstPaint;
            LayoutUpdated += FirstPaint;
            _fadeClock.Start();
        }
    }

    private void FirstPaint(object? sender, EventArgs args)
    {
        LayoutUpdated -= FirstPaint;
        PaintStream();
    }

    private static double Elapsed(FadeRange range, long now) =>
        Stopwatch.GetElapsedTime(range.Born, now).TotalMilliseconds / FadeMilliseconds;

    private void PaintStream()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var (text, spans) in _fading)
        {
            spans.RemoveAll(range => Elapsed(range, now) >= 1);
            if (spans.Count == 0)
            {
                text.OpacityMask = null;
                _fading.Remove(text);
                continue;
            }
            if (text.Bounds.Width <= 0 || text.Bounds.Height <= 0) continue;

            // Paint a mask over shaped glyph ranges. Splitting the runs here would
            // change ligatures, wrapping, link hit areas and selection geometry.
            var bounds = new Rect(text.Bounds.Size);
            var opaque = new GeometryGroup { FillRule = FillRule.EvenOdd };
            opaque.Children.Add(new RectangleGeometry(bounds));
            var mask = new DrawingGroup();
            using (var paint = mask.Open())
            {
                foreach (var span in spans)
                {
                    var alpha = new SolidColorBrush(Colors.White, Elapsed(span, now));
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
            text.OpacityMask = new DrawingBrush(mask) { Stretch = Stretch.Fill };
        }
        if (_fading.Count == 0) _fadeClock.Stop();
    }
}
