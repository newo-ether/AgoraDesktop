using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// A single bounded drawing surface, including for conversations with thousands of turns.
internal sealed class MessageRail : Control
{
    internal const int Pitch = 16;
    private const int LaneWidth = 32, ScrollBarGutter = 14;
    internal const int Inset = LaneWidth + ScrollBarGutter + 4;
    private readonly Action<string> _jump;
    private readonly Func<string, string> _label;
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
    private string[] _ids = [];
    private int _active = -1, _hover = -1;
    private double _offset;
    private Point? _pointer;

    public MessageRail(Action<string> jump, Func<string, string> label)
    {
        Name = "UserMessageRail";
        _jump = jump;
        _label = label;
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
        if (!reset && ids.AsSpan().SequenceEqual(_ids)) return;
        string? selected = !reset && _active >= 0 ? _ids[_active] : null;
        _ids = ids;
        _index.Clear();
        for (int i = 0; i < Count; i++) _index[ids[i]] = i;
        _active = selected != null && _index.TryGetValue(selected, out int index) ? index : Count - 1;
        IsVisible = Count > 0;
        Height = Math.Min(288, Count * Pitch);
        _hover = -1;
        ToolTip.SetTip(this, null);
        Reveal();
    }

    public void Mark(string? id)
    {
        if (id == null || !_index.TryGetValue(id, out int slot) || _active == slot) return;
        _active = slot;
        if (_pointer == null) Reveal();
        else InvalidateVisual();
    }

    private void Reveal()
    {
        double y = _active * Pitch;
        double pad = Math.Min(24, Math.Max(0, (Bounds.Height - Pitch) / 2));
        double offset = Math.Clamp(_offset, y + Pitch + pad - Bounds.Height, Math.Max(y - pad, y + Pitch + pad - Bounds.Height));
        SetOffset(offset);
    }

    internal void SetOffset(double offset)
    {
        _offset = Math.Clamp(offset, 0, Maximum);
        UpdateHover();
        InvalidateVisual();
    }

    private void UpdateHover()
    {
        int next = _pointer is { } p ? (int)Math.Floor((p.Y + _offset) / Pitch) : -1;
        if (next < 0 || next >= Count) next = -1;
        if (next == _hover) return;
        _hover = next;
        ToolTip.SetTip(this, next < 0 ? null : _label(_ids[next]));
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        _pointer = e.GetPosition(this);
        UpdateHover();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        _pointer = null;
        UpdateHover();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        _pointer = e.GetPosition(this);
        SetOffset(_offset - e.Delta.Y * Pitch * 3);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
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
        var highlight = Ink("Primary");
        double fade = Math.Min(36, area.Height / 3);
        for (int i = (int)(_offset / Pitch); i < Count; i++)
        {
            double y = (i + .5) * Pitch - _offset;
            if (y > area.Height + 2) break;
            bool aimed = i == _hover, current = i == _active;
            double length = aimed ? 24 : current ? 19 : 11;
            double alpha = aimed ? 1 : current ? .98 : .45;
            if (fade > 0 && !aimed)
            {
                if (FadeTop) alpha *= Math.Clamp(y / fade, 0, 1);
                if (FadeBottom) alpha *= Math.Clamp((area.Height - y) / fade, 0, 1);
            }
            using (dc.PushOpacity(alpha))
                dc.DrawRectangle(current ? highlight : ink, null,
                    new Rect(area.Width - length - 4, y - 1.5, length, 3), 1.5, 1.5);
        }
    }
}
