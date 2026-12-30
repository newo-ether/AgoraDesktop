using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

internal sealed class MarkdownStreamFade
{
    // A source position acquires a timestamp only when a glyph is actually
    // published. A raw Markdown prefix also includes invisible syntax.
    private long[] _births = [];
    private bool _pendingStream;
    private readonly Dictionary<SearchableTextBlock, StreamingTextFade> _fading = new();
    private readonly FrameTimer _fadeClock;
    private Rect? _visible;
    private long _lastPublish;

    private readonly MarkdownView _owner;

    internal MarkdownStreamFade(MarkdownView owner)
    {
        _owner = owner;
        _fadeClock = new FrameTimer(owner, PaintStream);
        owner.EffectiveViewportChanged += (_, e) => _visible = e.EffectiveViewport;
        owner.DetachedFromVisualTree += (_, _) =>
        {
            _visible = null;
            _fadeClock.Stop();
            owner.LayoutUpdated -= FirstPaint;
        };
        owner.AttachedToVisualTree += (_, _) =>
        {
            if (_fading.Count > 0) _fadeClock.Start();
        };
    }

    internal void SourceChanged(bool streaming, bool append)
    {
        if (!append) _births = [];
        _pendingStream = streaming;
    }

    // Retained masks finish on their original timestamps after settlement.
    internal void Settle() => _births = [];

    internal void Publish(string source, IReadOnlyList<SelectableTextBlock> blocks)
    {
        bool publish = _owner.IsStreaming || _pendingStream;
        _pendingStream = false;
        if ((TopLevel.GetTopLevel(_owner) as MainWindow)?.FeedbackReducedMotion == true)
        {
            _births = [];
            publish = false;
        }
        if (publish && source.Length > _births.Length)
            Array.Resize(ref _births, Math.Max(source.Length, _births.Length * 2));

        long now = _lastPublish = Stopwatch.GetTimestamp();
        var expired = new HashSet<SearchableTextBlock>(_fading.Keys);
        foreach (var block in blocks)
        {
            if (block is not SearchableTextBlock text || _births.Length == 0) continue;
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
        if (!_owner.IsStreaming) _births = [];
        foreach (var text in expired)
        {
            text.OpacityMask = null;
            _fading.Remove(text);
        }
        _owner.LayoutUpdated -= FirstPaint;
        if (_fading.Count == 0 || TopLevel.GetTopLevel(_owner) == null) { _fadeClock.Stop(); return; }
        // Preserve retained masks until the new line metrics are ready.
        _owner.LayoutUpdated += FirstPaint;
        _fadeClock.Start();
    }

    private void FirstPaint(object? sender, EventArgs args)
    {
        _owner.LayoutUpdated -= FirstPaint;
        PaintStream();
    }

    private void PaintStream()
    {
        long now = Stopwatch.GetTimestamp();
        // Building text-range geometry for every offscreen line every frame
        // dominates long streams. Timestamps still advance while clipped. Give
        // every mask a final pass at expiry, even if it never scrolled into view.
        bool clipping = StreamingTextFade.Progress(_lastPublish, now) < 1;
        foreach (var (text, fade) in _fading)
        {
            if (clipping && _visible is Rect visible && text.IsArrangeValid &&
                text.TranslatePoint(default, _owner) is Point origin && !visible.Intersects(new Rect(origin, text.Bounds.Size)))
                continue;
            if (!fade.Paint(text, now)) _fading.Remove(text);
        }
        if (_fading.Count == 0) _fadeClock.Stop();
    }
}
