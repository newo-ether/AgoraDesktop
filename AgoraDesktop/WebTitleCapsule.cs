using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// shell.js title-canvas: text has final constraints; only the shared draw boundary changes width.
public sealed class WebTitleCapsule : Panel
{
    private readonly Border _surface = new() { Height = 52, CornerRadius = new CornerRadius(26), IsHitTestVisible = false,
        BoxShadow = BoxShadows.Parse("0 1 3 0 #40000000, 0 4 8 3 #18000000") };
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly List<(Control View, double From)> _outgoing = new();
    private readonly FrameTimer _clock;
    private Grid? _content, _labels;
    private StackPanel? _current;
    private TextBlock? _title, _subtitle;
    private string? _identity;
    private bool _initialized, _reduced, _newChat;
    private double _drawWidth = 52, _widthFrom = 52, _target = 52, _currentFrom = 1;
    private long _deadline, _widthStarted, _fadeStarted;
    public double DrawWidth => _drawWidth;
    public bool IsTitleFading => _fadeStarted != 0;

    public WebTitleCapsule()
    {
        Height = 52; MaxWidth = 260; HorizontalAlignment = HorizontalAlignment.Left;
        _surface.Bind(BackgroundProperty, this.GetResourceObservable("Tonal4"));
        Children.Add(_surface);
        _clock = new FrameTimer(this, Tick);
        AttachedToVisualTree += (_, _) => { if (_deadline != 0 || _fadeStarted != 0) _clock.Start(); };
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    public void Initialize(Grid content, Grid labels, StackPanel current, TextBlock title, TextBlock subtitle)
    {
        _content = content; _labels = labels; _current = current; _title = title; _subtitle = subtitle;
        _labels.HorizontalAlignment = HorizontalAlignment.Stretch;
        _labels.ClipToBounds = false;
        _title.MaxLines = _subtitle.MaxLines = 1;
        _title.TextWrapping = _subtitle.TextWrapping = TextWrapping.NoWrap;
    }

    public void Update(string? conversationId, string title, string? subtitle, bool reduced)
    {
        if (_current is null || _title is null || _subtitle is null || _labels is null) return;
        string identity = conversationId is null ? "new-chat" : string.IsNullOrEmpty(title) ? "brand" :
            System.Text.Json.JsonSerializer.Serialize(new[] { conversationId, title });
        bool changed = _initialized && identity != _identity;
        _reduced = reduced; _newChat = conversationId is null && string.IsNullOrEmpty(subtitle);
        if (changed)
        {
            var previous = new StackPanel { VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
                Opacity = _current.Opacity };
            previous.Children.Add(Clone(_title));
            if (_subtitle.IsVisible) previous.Children.Add(Clone(_subtitle));
            AutomationProperties.SetAccessibilityView(previous, AccessibilityView.Raw);
            _labels.Children.Add(previous);
            _outgoing.Add((previous, previous.Opacity));
            for (int index = 0; index < _outgoing.Count; index++)
                _outgoing[index] = (_outgoing[index].View, _outgoing[index].View.Opacity);
            _current.Opacity = 0; _currentFrom = 0;
            _fadeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            _widthFrom = _drawWidth; _widthStarted = _fadeStarted;
            _deadline = _fadeStarted + (long)(System.Diagnostics.Stopwatch.Frequency * .4);
        }
        bool hasSubtitle = !_newChat && !string.IsNullOrEmpty(subtitle);
        _title.Text = _newChat ? "" : string.IsNullOrEmpty(title) ? "Agora" : SingleLine(title);
        _title.IsVisible = !_newChat;
        _title.FontSize = hasSubtitle ? 15 : string.IsNullOrEmpty(title) ? 20 : 17;
        _title.LineHeight = hasSubtitle ? 20 : string.IsNullOrEmpty(title) ? 26 : 22;
        _subtitle.Text = subtitle is null ? null : SingleLine(subtitle); _subtitle.IsVisible = hasSubtitle;
        _identity = identity; _initialized = true;
        InvalidateMeasure();
        if (changed) _clock.Start();
    }

    private static string SingleLine(string value) => System.Text.RegularExpressions.Regex.Replace(value, "[\\t\\n\\f\\r ]+", " ").Trim(' ');

    private static TextBlock Clone(TextBlock source) => new() { Text = source.Text, FontFamily = source.FontFamily,
        FontSize = source.FontSize, FontWeight = source.FontWeight, LineHeight = source.LineHeight,
        Foreground = source.Foreground, IsVisible = source.IsVisible, MaxLines = 1, TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis };

    private void SetTarget(double target)
    {
        if (Math.Abs(target - _target) < .001) return;
        _target = target; _widthFrom = _drawWidth; _widthStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_reduced || _deadline <= _widthStarted) { _drawWidth = target; _deadline = 0; }
        else _clock.Start();
    }

    private void Tick()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_deadline != 0)
        {
            double ratio = _reduced ? 1 : Math.Clamp((double)(now - _widthStarted) / Math.Max(1, _deadline - _widthStarted), 0, 1);
            _drawWidth = _widthFrom + (_target - _widthFrom) * _ease.Ease(ratio);
            if (ratio >= 1) { _drawWidth = _target; _deadline = 0; }
        }
        if (_fadeStarted != 0 && _current is not null && _labels is not null)
        {
            double ratio = Math.Clamp((double)(now - _fadeStarted) / System.Diagnostics.Stopwatch.Frequency / .2, 0, 1);
            double progress = _ease.Ease(ratio);
            _current.Opacity = _currentFrom + (1 - _currentFrom) * progress;
            foreach (var frame in _outgoing) frame.View.Opacity = frame.From * (1 - progress);
            if (ratio >= 1)
            {
                foreach (var frame in _outgoing) _labels.Children.Remove(frame.View);
                _outgoing.Clear(); _fadeStarted = 0;
            }
        }
        InvalidateArrange();
        if (_deadline == 0 && _fadeStarted == 0) _clock.Stop();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = Math.Min(260, availableSize.Width);
        _content?.Measure(new Size(width, 52));
        double Natural(TextBlock? text)
        {
            if (text is null || !text.IsVisible) return 0;
            var measure = Clone(text); measure.TextTrimming = TextTrimming.None;
            measure.Measure(Size.Infinity); return measure.DesiredSize.Width;
        }
        SetTarget(Math.Min(width, _newChat ? 52 : 74 + Math.Min(180, Math.Ceiling(Math.Max(Natural(_title), Natural(_subtitle))))));
        _surface.Measure(new Size(_drawWidth, 52));
        return new Size(width, 52);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = Math.Min(finalSize.Width, _drawWidth);
        _surface.Arrange(new Rect(0, 0, width, 52));
        if (_content is not null)
        {
            _content.Arrange(new Rect(finalSize));
            _content.Clip = new RectangleGeometry(new Rect(0, 0, width, 52), 26, 26);
        }
        return finalSize;
    }
}
