using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed class WebCrossfadeText : CrossfadeSurface
{
    private sealed class Labels : Panel
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            foreach (var child in Children) child.Measure(availableSize);
            return Children[0].DesiredSize;
        }
    }

    private readonly Labels _labels = new();
    private readonly FrameTimer _clock;
    private readonly int _duration;
    private TextBlock? _outgoing;
    private long _start;
    public TextBlock Current { get; }
    public string Text { get; private set; }
    public bool IsTransitioning => _outgoing != null;

    public WebCrossfadeText(string text, double size, double lineHeight, FontWeight weight, string? name = null,
        double letterSpacing = 0, int durationMs = 280)
    {
        ClipToBounds = true;
        Text = text;
        _duration = durationMs;
        Current = new TextBlock { Name = name, Text = text, FontSize = size, LineHeight = lineHeight,
            FontWeight = weight, LetterSpacing = letterSpacing, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        _labels.Children.Add(Current);
        Child = _labels;
        _clock = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => Finish();
    }

    public void Update(string text, bool crossfade = true)
    {
        if (text == Text) return;
        Finish();
        string old = Text;
        Text = text;
        Current.Inlines = null;
        Current.Text = text;
        if (!crossfade || _duration <= 0 || !IsLoaded || old.Length == 0 || text.Length == 0) return;
        _outgoing = new TextBlock { Text = old, FontSize = Current.FontSize, LineHeight = Current.LineHeight,
            FontFamily = Current.FontFamily, FontWeight = Current.FontWeight, FontStyle = Current.FontStyle,
            LetterSpacing = Current.LetterSpacing, Foreground = Current.Foreground,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = Current.VerticalAlignment, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_outgoing, AccessibilityView.Raw);
        Current.Opacity = 0;
        _labels.Children.Add(_outgoing);
        _start = Stopwatch.GetTimestamp();
        _clock.Start();
    }

    private void Tick()
    {
        double t = Stopwatch.GetElapsedTime(_start).TotalMilliseconds / _duration;
        if (t >= 1 || _outgoing == null) { Finish(); return; }
        Current.Opacity = t;
        _outgoing.Opacity = 1 - t;
    }

    private void Finish()
    {
        _clock.Stop();
        if (_outgoing != null) _labels.Children.Remove(_outgoing);
        _outgoing = null;
        Current.Opacity = 1;
    }
}
