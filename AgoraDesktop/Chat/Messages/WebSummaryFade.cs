using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace AgoraDesktop;

// fadeStreamingText's 42-codepoint/six-band summary paint, with retained birth identities.
public sealed class WebSummaryFade
{
    private readonly TextBlock _text;
    private readonly Dictionary<int, DateTime> _births = new();
    private readonly List<(Run Run, int Index, double Spatial)> _runs = new();
    private FrameTimer? _clock;
    private IBrush? _ink;

    public WebSummaryFade(TextBlock text) => _text = text;

    public void Stop() => _clock?.Stop();

    public void Update(string value, bool streaming, bool reduced, int sourceStart = 0)
    {
        _clock?.Stop();
        if (!streaming || reduced)
        {
            _text.Inlines = null; _text.Text = value; return;
        }
        _ink = _text.Foreground;
        var glyphs = value.EnumerateRunes().ToArray();
        var now = DateTime.UtcNow;
        var inlines = new InlineCollection();
        _runs.Clear();
        int faded = Math.Min(42, glyphs.Length), prefix = glyphs.Length - faded, bands = Math.Min(6, faded);
        for (int i = 0; i < glyphs.Length; i++)
        {
            int key = sourceStart + i;
            _births.TryAdd(key, now);
            var run = new Run(glyphs[i].ToString());
            inlines.Add(run);
            if (i < prefix || (now - _births[key]).TotalMilliseconds >= 500) continue;
            double spatial = 1 - (Math.Floor((double)(i - prefix) * bands / faded) + 1) / bands * .62;
            _runs.Add((run, key, spatial));
        }
        _text.Text = null; _text.Inlines = inlines;
        if (!Paint()) return;
        _clock = new FrameTimer(_text, () =>
        {
            if (!Paint()) _clock?.Stop();
        });
        _clock.Start();
    }

    private bool Paint()
    {
        _ink = _text.Foreground;
        var color = (_ink as ISolidColorBrush)?.Color ?? Colors.Black;
        bool active = false;
        foreach (var (run, index, spatial) in _runs)
        {
            double alpha = Math.Clamp(spatial + (DateTime.UtcNow - _births[index]).TotalMilliseconds / 500, 0, 1);
            run.Foreground = alpha >= 1 ? _ink : new SolidColorBrush(Color.FromArgb((byte)Math.Round(color.A * alpha), color.R, color.G, color.B));
            active |= alpha < 1;
        }
        return active;
    }
}
