using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed class WebCrossfadeText : Panel
{
    public TextBlock Current { get; }
    private TextBlock? _outgoing;
    private FrameTimer? _clock;
    private string _text;
    // The group animates its width as tool results arrive. Keep raster pixels
    // at their original DPI and clip the edge instead of scaling the glyphs.
    private readonly Image _blend = new()
    {
        IsHitTestVisible = false, Stretch = Stretch.None,
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
    };
    private WriteableBitmap? _frame;
    private byte[]? _from, _to, _pixels;
    private long _start;

    // Crossfade premultiplied channels exactly once. Painting two translucent
    // children source-over leaks 25% of the background at the midpoint.
    internal static void Mix(ReadOnlySpan<byte> from, ReadOnlySpan<byte> to, Span<byte> result, double t)
    {
        int weight = double.IsFinite(t) ? (int)Math.Round(256 * Math.Clamp(t, 0, 1)) : 256;
        for (int i = 0; i < result.Length; i++)
            result[i] = (byte)((from[i] * (256 - weight) + to[i] * weight + 128) >> 8);
    }

    private void Finish()
    {
        _clock?.Stop();
        if (_outgoing != null) Children.Remove(_outgoing);
        _outgoing = null;
        Current.Opacity = 1;
        _blend.Source = null;
        _frame?.Dispose();
        _frame = null;
        _from = _to = _pixels = null;
    }

    private void Tick()
    {
        if (_outgoing == null) return;
        if (_frame == null)
        {
            if (!IsArrangeValid) return;
            if (Bounds.Width <= 0 || Bounds.Height <= 0) { Finish(); return; }
            double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            var size = PixelSize.FromSize(Bounds.Size, scale);
            if (size.Width * (long)size.Height > 512000) { Finish(); return; }
            var dpi = new Vector(96 * scale, 96 * scale);
            byte[] Raster(TextBlock label)
            {
                using var layer = new RenderTargetBitmap(size, dpi);
                using (var dc = layer.CreateDrawingContext())
                    label.TextLayout.Draw(dc, new Point(0, label.Bounds.Y));
                int stride = size.Width * 4;
                var bytes = new byte[stride * size.Height];
                var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try { layer.CopyPixels(new PixelRect(size), pin.AddrOfPinnedObject(), bytes.Length, stride); }
                finally { pin.Free(); }
                if (layer.Format == PixelFormat.Rgba8888)
                    for (int i = 0; i < bytes.Length; i += 4) (bytes[i], bytes[i + 2]) = (bytes[i + 2], bytes[i]);
                return bytes;
            }
            try { _from = Raster(_outgoing); _to = Raster(Current); }
            catch (NotSupportedException) { Finish(); return; }
            _pixels = new byte[_from.Length];
            _frame = new WriteableBitmap(size, dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
            _blend.Source = _frame;
            _outgoing.Opacity = 0;
            _start = Stopwatch.GetTimestamp();
        }
        double t = Stopwatch.GetElapsedTime(_start).TotalMilliseconds / _duration;
        if (t >= 1) { Finish(); return; }
        Mix(_from, _to, _pixels, t);
        using (var buffer = _frame.Lock()) Marshal.Copy(_pixels!, 0, buffer.Address, _pixels!.Length);
        _blend.InvalidateVisual();
    }
    private readonly int _duration;
    public string Text => _text;
    public bool IsTransitioning => _outgoing is not null;

    public WebCrossfadeText(string text, double size, double lineHeight, FontWeight weight, string? name = null,
        double letterSpacing = 0, int durationMs = 280)
    {
        ClipToBounds = true;
        _text = text;
        _duration = durationMs;
        Current = new TextBlock { Name = name, Text = text, FontSize = size, LineHeight = lineHeight,
            FontWeight = weight, LetterSpacing = letterSpacing, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        Children.Add(Current);
        Children.Add(_blend);
        DetachedFromVisualTree += (_, _) => Finish();
    }

    public void Update(string text, bool crossfade = true)
    {
        if (text == Text) return;
        Finish();
        string old = _text;
        _text = text;
        _outgoing = null;
        Current.Inlines = null;
        Current.Text = text;
        Current.Opacity = 1;
        if (!crossfade || _duration <= 0 || !IsLoaded || old.Length == 0 || text.Length == 0) return;
        _outgoing = new TextBlock { Text = old, FontSize = Current.FontSize, LineHeight = Current.LineHeight,
            FontWeight = Current.FontWeight, LetterSpacing = Current.LetterSpacing, Foreground = Current.Foreground,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = Current.VerticalAlignment, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_outgoing, AccessibilityView.Raw);
        Children.Add(_outgoing);
        Current.Opacity = 0;
        _clock ??= new FrameTimer(this, Tick);
        _clock.Start();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _blend.Measure(Size.Infinity);
        Current.Measure(availableSize); _outgoing?.Measure(availableSize);
        return Current.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children) child.Arrange(new Rect(child == _blend ? _blend.DesiredSize : finalSize));
        return finalSize;
    }
}
