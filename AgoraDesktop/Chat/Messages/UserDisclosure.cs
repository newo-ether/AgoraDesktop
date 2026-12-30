using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// One measured body owns the reveal. Only the reader's current excerpt enters the chat layout.
internal sealed class UserDisclosure : Panel
{
    private const double Preview = 320, Fade = 64, Footer = 48;
    private readonly SearchableTextBlock _body;
    private readonly Border _viewport;
    private readonly MaterialButton _action;
    private readonly string _text;
    private readonly FrameTimer _timer;
    private readonly Func<bool> _reduced;
    private readonly Action<bool> _remember;
    private readonly Avalonia.Animation.Easings.SplineEasing _curve = MotionClock.Standard;
    private bool _expanded, _search;
    private double _fraction, _from, _measuredWidth = -1, _measuredHeight;
    private long _start;
    private string? _active;
    private IReadOnlyList<TextSearchMatch> _matches = [];
    private TopLevel? _host;
    public int SourceOffset { get; private set; }
    public bool Reader { get; private set; }

    internal UserDisclosure(SearchableTextBlock body, string text, bool expanded, Func<bool> reduced,
        Action read, Action<bool> remember)
    {
        ClipToBounds = true;
        _text = text;
        _body = body;
        _reduced = reduced;
        _remember = remember;
        _expanded = expanded;
        _fraction = expanded ? 1 : 0;
        _timer = new FrameTimer(this, Animate);
        _viewport = new Border { Child = body, ClipToBounds = true };
        _action = new MaterialButton
        {
            Name = "UserMessageDisclosure", FontSize = 14, FontWeight = FontWeight.Medium,
            Background = Brushes.Transparent, BorderThickness = default, Padding = new Thickness(12, 8),
            Height = Footer, CornerRadius = new CornerRadius(24), HorizontalAlignment = HorizontalAlignment.Left
        };
        _action.Bind(Button.ForegroundProperty, this.GetResourceObservable("Primary"));
        _action.Click += (_, e) =>
        {
            e.Handled = true;
            if (Reader) { read(); return; }
            _remember(_expanded = !_expanded);
            _start = Stopwatch.GetTimestamp();
            _from = _fraction;
            _timer.Start();
            Animate();
        };
        Children.Add(_viewport);
        Children.Add(_action);
        AttachedToVisualTree += (_, _) =>
        {
            _host = TopLevel.GetTopLevel(this);
            if (_host != null) _host.SizeChanged += Resize;
            InvalidateMeasure();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_host != null) _host.SizeChanged -= Resize;
            _host = null;
            _timer.Stop();
            _fraction = _expanded ? 1 : 0;
        };
    }

    private void Resize(object? sender, SizeChangedEventArgs e) => InvalidateMeasure();

    private void Animate()
    {
        double ms = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        double t = _reduced() ? 1 : Math.Min(ms / 400, 1);
        _fraction = _from + ((_expanded ? 1 : 0) - _from) * _curve.Ease(t);
        _action.Opacity = _reduced() ? 1 : Math.Min(1, ms / 180);
        if (t >= 1) { _fraction = _expanded ? 1 : 0; _timer.Stop(); }
        InvalidateMeasure();
    }

    internal static (int Start, string Text) Block(string text, TextSearchMatch? focus)
    {
        for (int start = 0; start < text.Length;)
        {
            int end = start, lines = 0, lastBreak = start;
            while (end < text.Length && end - start < 480 && lines < 14)
                if (text[end++] == '\n') { lines++; lastBreak = end; }
            if (end < text.Length && lastBreak > start + 120) end = lastBreak;
            if (focus != null && focus.Start > start && focus.Start < end && focus.End > end) end = focus.Start;
            if (end < text.Length && (char.IsSurrogatePair(text[end - 1], text[end]) ||
                text[end - 1] == '\r' && text[end] == '\n')) end++;
            if (focus == null || focus.Start < end) return (start, text[start..end]);
            start = end;
        }
        return (0, "");
    }

    internal void Search(bool searching, IReadOnlyList<TextSearchMatch> matches, string? active)
    {
        if (_search == searching && active == _active && _matches.SequenceEqual(matches)) return;
        _search = searching;
        _matches = matches;
        _active = active;
        ShowSource();
        InvalidateMeasure();
    }

    private void ShowSource()
    {
        var (offset, shown) = Reader ? Block(_text, _matches.FirstOrDefault(m => m.Key == _active)) : (0, _text);
        SourceOffset = offset;
        _body.PaintSearch([], null);
        _body.Text = shown;
        _body.PaintSearch(_matches, _active, offset);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = Math.Clamp((_host?.ClientSize.Height ?? 900) * 2, 1, 4096);
        var limit = new Size(availableSize.Width, double.PositiveInfinity);
        if (_measuredWidth != limit.Width || _measuredHeight != height)
        {
            _measuredWidth = limit.Width;
            _measuredHeight = height;
            Reader = _text.Length > 8192;
            if (!Reader)
            {
                ShowSource();
                _body.Measure(limit);
                Reader = _body.DesiredSize.Height > height || _body.TextLayout.TextLines.Count > 100;
            }
            if (Reader) ShowSource();
        }
        _viewport.Measure(limit);
        var size = _viewport.DesiredSize;
        bool controls = Reader || (!_search && size.Height > Preview);
        _action.IsVisible = controls;
        if (!controls) return size;
        _action.Content = UiText.Get(Reader ? "Read Full Message" : _expanded ? "Collapse" : "Expand");
        _action.Measure(limit);
        double h = Reader ? Math.Clamp(size.Height, Footer + Fade + 25, Preview)
            : Preview + (size.Height + Footer - Preview) * _fraction;
        return new Size(Math.Max(size.Width, _action.DesiredSize.Width), h);
    }

    protected override Size ArrangeOverride(Size size)
    {
        double mask = !_action.IsVisible ? 0 : Reader ? 1 : 1 - _fraction;
        _viewport.Arrange(new Rect(0, 0, size.Width, Math.Max(size.Height, _viewport.DesiredSize.Height)));
        _action.Arrange(new Rect(0, Math.Max(0, size.Height - Footer), size.Width, Footer));
        _viewport.OpacityMask = mask <= 0 ? null : new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, Math.Max(0, size.Height - Footer - Fade), RelativeUnit.Absolute),
            EndPoint = new RelativePoint(0, Math.Max(1, size.Height - Footer), RelativeUnit.Absolute),
            GradientStops = [new GradientStop(Colors.Black, 0),
                new GradientStop(Color.FromArgb((byte)(255 * (1 - mask)), 0, 0, 0), 1)]
        };
        return size;
    }
}
