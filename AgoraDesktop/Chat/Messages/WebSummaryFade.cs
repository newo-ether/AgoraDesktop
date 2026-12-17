using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Avalonia.Controls;

namespace AgoraDesktop;

// detail-sheet.js gives only the last 42 code points a six-band gradient.
public sealed class WebSummaryFade
{
    private readonly TextBlock _text;
    private readonly Dictionary<int, long> _births = new();
    private readonly StreamingTextFade _fade = new();
    private readonly FrameTimer _clock;

    public WebSummaryFade(TextBlock text)
    {
        _text = text;
        _clock = new FrameTimer(text, Paint);
    }

    public void Stop()
    {
        _clock.Stop();
        _text.LayoutUpdated -= FirstPaint;
        _text.OpacityMask = null;
        _fade.Clear();
        _births.Clear();
    }

    public void Update(string value, bool streaming, bool reduced, int sourceStart = 0)
    {
        _text.Text = value;
        if (!streaming || reduced) { Stop(); return; }

        _fade.Clear();
        int count = 0;
        foreach (var _ in value.EnumerateRunes()) count++;
        int faded = Math.Min(42, count), prefix = count - faded, bands = Math.Min(6, faded);
        long now = Stopwatch.GetTimestamp();
        int index = 0, offset = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            int key = sourceStart + index;
            if (!_births.TryGetValue(key, out var born)) _births[key] = born = now;
            if (index >= prefix)
            {
                double initial = 1 - (Math.Floor((double)(index - prefix) * bands / faded) + 1) / bands * .62;
                if (initial + StreamingTextFade.Progress(born, now) < 1)
                    _fade.Add(offset, rune.Utf16SequenceLength, born, initial);
            }
            index++;
            offset += rune.Utf16SequenceLength;
        }
        _text.LayoutUpdated -= FirstPaint;
        if (_text.IsArrangeValid) Paint();
        else _text.LayoutUpdated += FirstPaint;
    }

    private void FirstPaint(object? sender, EventArgs args)
    {
        _text.LayoutUpdated -= FirstPaint;
        Paint();
    }

    private void Paint()
    {
        if (_fade.Paint(_text, Stopwatch.GetTimestamp())) _clock.Start();
        else _clock.Stop();
    }
}
