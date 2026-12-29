using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia.Controls;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    // A source position acquires a timestamp only when a glyph is actually
    // published. A raw Markdown prefix also includes invisible syntax.
    private long[] _births = [];
    private bool _pendingStream;
    private readonly Dictionary<WebSearchText, StreamingTextFade> _fading = new();
    private readonly FrameTimer _fadeClock;

    private void UpdateStream(string source)
    {
        bool publish = _streaming || _pendingStream;
        _pendingStream = false;
        if ((TopLevel.GetTopLevel(this) as MainWindow)?.FeedbackReducedMotion == true)
        {
            _births = [];
            publish = false;
        }
        if (publish && source.Length > _births.Length)
            Array.Resize(ref _births, Math.Max(source.Length, _births.Length * 2));

        long now = Stopwatch.GetTimestamp();
        var expired = new HashSet<WebSearchText>(_fading.Keys);
        foreach (var block in _text)
        {
            if (block is not WebSearchText text || _births.Length == 0) continue;
            var map = text.SourcePositions;
            StreamingTextFade? fade = null;
            for (int i = 0; i < map.Length; i++)
            {
                int key = map[i];
                // Negative positions are embedded math or non-text markers.
                if ((uint)key >= (uint)_births.Length) continue;
                ref long born = ref _births[key];
                if (born == 0 && publish) born = now;
                if (born == 0 || StreamingTextFade.Progress(born, now) >= 1) continue;
                if (fade is null)
                {
                    if (_fading.TryGetValue(text, out fade)) fade.Clear();
                    else _fading.Add(text, fade = new());
                    expired.Remove(text);
                }
                fade.Add(i, 1, born);
            }
        }
        if (!_streaming) _births = [];
        foreach (var text in expired)
        {
            text.OpacityMask = null;
            _fading.Remove(text);
        }
        LayoutUpdated -= FirstPaint;
        if (_fading.Count == 0 || TopLevel.GetTopLevel(this) == null) { _fadeClock.Stop(); return; }
        // Preserve retained masks until the new line metrics are ready.
        LayoutUpdated += FirstPaint;
        _fadeClock.Start();
    }

    private void FirstPaint(object? sender, EventArgs args)
    {
        LayoutUpdated -= FirstPaint;
        PaintStream();
    }

    private void PaintStream()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var (text, fade) in _fading)
            if (!fade.Paint(text, now)) _fading.Remove(text);
        if (_fading.Count == 0) _fadeClock.Stop();
    }
}
