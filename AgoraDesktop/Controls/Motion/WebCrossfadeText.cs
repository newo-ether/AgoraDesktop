using System;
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
    private readonly int _duration;
    public string Text => _text;
    public bool IsTransitioning => _outgoing is not null;

    public WebCrossfadeText(string text, double size, double lineHeight, FontWeight weight, string? name = null,
        double letterSpacing = 0, int durationMs = 280)
    {
        _text = text;
        _duration = durationMs;
        Current = new TextBlock { Name = name, Text = text, FontSize = size, LineHeight = lineHeight,
            FontWeight = weight, LetterSpacing = letterSpacing, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        Children.Add(Current);
    }

    public void Update(string text, bool crossfade = true)
    {
        if (text == Text) return;
        _clock?.Stop();
        if (_outgoing is not null) Children.Remove(_outgoing);
        string old = _text;
        _text = text;
        _outgoing = null;
        Current.Inlines = null;
        Current.Text = text;
        Current.Opacity = 1;
        if (!crossfade || old.Length == 0 || text.Length == 0) return;
        _outgoing = new TextBlock { Text = old, FontSize = Current.FontSize, LineHeight = Current.LineHeight,
            FontWeight = Current.FontWeight, LetterSpacing = Current.LetterSpacing, Foreground = Current.Foreground,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = Current.VerticalAlignment, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_outgoing, AccessibilityView.Raw);
        Children.Add(_outgoing);
        Current.Opacity = 0;
        var started = DateTime.UtcNow;
        _clock = new FrameTimer(this, () =>
        {
            double progress = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / _duration);
            Current.Opacity = progress;
            if (_outgoing is not null) _outgoing.Opacity = 1 - progress;
            if (progress < 1) return;
            _clock?.Stop();
            if (_outgoing is not null) Children.Remove(_outgoing);
            _outgoing = null;
        });
        _clock.Start();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Current.Measure(availableSize); _outgoing?.Measure(availableSize);
        return Current.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children) child.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
