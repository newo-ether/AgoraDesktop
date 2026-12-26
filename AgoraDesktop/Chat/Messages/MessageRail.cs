using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// A single bounded drawing surface, including for conversations with thousands of turns.
internal sealed class MessageRail : Control
{
    internal const int Pitch = 10;
    private const int LaneWidth = 32, ScrollBarGutter = 14;
    internal const int Inset = LaneWidth + ScrollBarGutter + 4;
    private readonly Action<string> _jump;
    private readonly Func<string, string> _label;
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
    private string[] _ids = [];
    private int _active = -1, _hover = -1;
    private double _offset, _target;
    private long _last;
    private readonly FrameTimer _motion;
    private readonly Func<bool>? _reduced;
    private readonly TextBlock _title = new() { FontSize = 13, FontWeight = FontWeight.SemiBold,
        MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _excerpt = new() { FontSize = 12, MaxLines = 2, TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .65 };
    internal Border Preview { get; } = new()
    {
        Name = "UserMessagePreview", IsVisible = false, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        MaxWidth = 320, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 8),
        BoxShadow = BoxShadows.Parse("0 3 12 0 #30000000"),
        Margin = new Thickness(8, 88, Inset + 4, 152)
    };
    private Point? _pointer;

    public MessageRail(Action<string> jump, Func<string, string> label, Func<bool>? reduced = null)
    {
        Name = "UserMessageRail";
        _jump = jump;
        _label = label;
        _reduced = reduced;
        _motion = new FrameTimer(this, Tick);
        Preview.Child = new StackPanel { Spacing = 4, Children = { _title, _excerpt } };
        Preview.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceHigh"));
        _title.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        _excerpt.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        DetachedFromVisualTree += (_, _) => { _motion.Stop(); _pointer = null; UpdateHover(); };
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(0, 88, ScrollBarGutter, 152);
        Width = LaneWidth;
        MaxHeight = 288;
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        IsVisible = false;
        SizeChanged += (_, _) => Reveal();
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal int Count => _ids.Length;
    internal double Offset => _offset;
    private double Maximum => Math.Max(0, Count * Pitch - Bounds.Height);
    internal bool FadeTop => _offset > .01;
    internal bool FadeBottom => _offset < Maximum - .01;
    public bool ContainsId(string id) => _index.ContainsKey(id);
    public bool IsAt(int i, string id) => i < Count && _ids[i] == id;

    public void Update(string[] ids, bool reset)
    {
        string? selected = !reset && _active >= 0 ? _ids[_active] : null;
        _ids = ids;
        _index.Clear();
        for (int i = 0; i < Count; i++) _index[ids[i]] = i;
        _active = selected != null && _index.TryGetValue(selected, out int index) ? index : Count - 1;
        IsVisible = Count > 0;
        Height = Math.Min(288, Count * Pitch);
        _hover = -1;
        Preview.IsVisible = false;
        Reveal();
    }

    public void Mark(string? id)
    {
        if (id == null || !_index.TryGetValue(id, out int slot) || _active == slot) return;
        _active = slot;
        if (_pointer == null) Reveal(animate: true);
        else InvalidateVisual();
    }

    private void Reveal(bool animate = false)
    {
        double y = _active * Pitch;
        double pad = Math.Min(24, Math.Max(0, (Bounds.Height - Pitch) / 2));
        double offset = Math.Clamp(_offset, y + Pitch + pad - Bounds.Height, Math.Max(y - pad, y + Pitch + pad - Bounds.Height));
        if (animate) { Animate(offset); InvalidateVisual(); }
        else SetOffset(offset);
    }

    internal void SetOffset(double offset)
    {
        _motion.Stop();
        _target = _offset = Math.Clamp(offset, 0, Maximum);
        UpdateHover();
        InvalidateVisual();
    }

    private void Animate(double offset)
    {
        _target = Math.Clamp(offset, 0, Maximum);
        if (_reduced?.Invoke() == true || Math.Abs(_target - _offset) < .1) { SetOffset(_target); return; }
        if (_motion.IsEnabled) return;
        _last = Stopwatch.GetTimestamp();
        _motion.Start();
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        _last = now;
        _offset = _target + (_offset - _target) * Math.Exp(-elapsed / .065);
        if (Math.Abs(_target - _offset) < .1) { SetOffset(_target); return; }
        UpdateHover();
        InvalidateVisual();
    }

    private void UpdateHover()
    {
        int next = _pointer is { } p ? (int)Math.Floor((p.Y + _offset) / Pitch) : -1;
        if (next < 0 || next >= Count) next = -1;
        if (next >= 0)
            Preview.RenderTransform = new TranslateTransform(0, (next + .5) * Pitch - _offset - Bounds.Height / 2);
        if (next == _hover) return;
        _hover = next;
        Preview.IsVisible = next >= 0;
        if (next >= 0)
        {
            var text = _label(_ids[next]);
            int length = Math.Min(512, text.Length);
            if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            var sample = text[..length].Trim().ReplaceLineEndings("\n");
            int split = sample.IndexOf('\n');
            _title.Text = split < 0 ? sample : sample[..split];
            _excerpt.Text = split < 0 ? "" : sample[(split + 1)..].Trim().ReplaceLineEndings(" ");
            _excerpt.IsVisible = _excerpt.Text.Length != 0;
            _title.MaxLines = _excerpt.IsVisible ? 1 : 2;
            _title.TextWrapping = TextWrapping.Wrap;
        }
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        _pointer = e.GetPosition(this);
        UpdateHover();
        InvalidateVisual();
    }

    internal void DismissPreview()
    {
        _pointer = null;
        UpdateHover();
    }

    protected override void OnPointerExited(PointerEventArgs e) => DismissPreview();

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        _pointer = e.GetPosition(this);
        Animate(_target - e.Delta.Y * Pitch * 3);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        SetOffset(_offset);
        _pointer = e.GetPosition(this);
        UpdateHover();
        if (_hover >= 0) _jump(_ids[_hover]);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        int next = e.Key switch { Key.Up => _active - 1, Key.Down => _active + 1,
            Key.Home => 0, Key.End => Count - 1, _ => -1 };
        if (next < 0 || next >= Count) return;
        _jump(_ids[next]);
        e.Handled = true;
    }

    public override void Render(DrawingContext dc)
    {
        var area = new Rect(Bounds.Size);
        dc.FillRectangle(Brushes.Transparent, area);
        IBrush Ink(string key) => this.TryFindResource(key, out var brush) && brush is IBrush b ? b : Brushes.Gray;
        var ink = Ink("OnSurface");
        double fade = Math.Min(36, area.Height / 3);
        for (int i = (int)(_offset / Pitch); i < Count; i++)
        {
            double y = (i + .5) * Pitch - _offset;
            if (y > area.Height + 2) break;
            bool aimed = i == _hover, current = i == _active;
            double distance = _pointer is { } p ? Math.Abs(y - p.Y) / Pitch : double.PositiveInfinity;
            double proximity = Math.Max(0, 1 - distance / 3.5);
            double length = aimed ? 27 : Math.Max(current ? 17 : 6, 6 + 20 * proximity);
            double alpha = aimed ? 1 : current ? .85 : .23 + .32 * proximity;
            if (fade > 0 && !aimed)
            {
                if (FadeTop) alpha *= Math.Clamp(y / fade, 0, 1);
                if (FadeBottom) alpha *= Math.Clamp((area.Height - y) / fade, 0, 1);
            }
            using (dc.PushOpacity(alpha))
                dc.FillRectangle(ink, new Rect(area.Width - length - 3, y - 1, length, 2));
        }
    }
}
