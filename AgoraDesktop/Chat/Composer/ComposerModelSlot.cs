using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;

namespace AgoraDesktop;

// composer.js keeps the two labels at their own width. Only the clip moves.
public sealed class ComposerModelSlot : Panel
{
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly FrameTimer _clock;
    private long _start;
    private double _from, _progress = 1;
    private bool _snap;

    public ComposerModelSlot()
    {
        _clock = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => Finish();
    }

    public void ShowLabel(string text, bool reduced)
    {
        var label = (TextBlock)Children[0];
        if (label.Text == text) return;
        if (Bounds.Width <= 0 || TopLevel.GetTopLevel(this) is null)
        {
            label.Text = text;
            return;
        }
        var previous = new TextBlock
        {
            Text = label.Text, FontSize = label.FontSize, FontWeight = label.FontWeight,
            LineHeight = label.LineHeight, LetterSpacing = label.LetterSpacing,
            TextTrimming = label.TextTrimming, IsHitTestVisible = false, Opacity = label.Opacity
        };
        AutomationProperties.SetAccessibilityView(previous, AccessibilityView.Raw);
        Children.Add(previous);
        for (int i = 1; i < Children.Count; i++) Children[i].Tag = Children[i].Opacity;
        label.Text = text;
        label.Opacity = 0;
        _from = Bounds.Width;
        _start = Stopwatch.GetTimestamp();
        _snap = reduced;
        _clock.Start();
        Tick();
    }

    private void Tick()
    {
        double ms = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        _progress = _snap ? 1 : _ease.Ease(Math.Min(1, ms / 400));
        double alpha = _ease.Ease(Math.Min(1, ms / 200));
        Children[0].Opacity = alpha;
        for (int i = 1; i < Children.Count; i++)
            Children[i].Opacity = (double)Children[i].Tag! * (1 - alpha);
        if (ms >= (_snap ? 200 : 400)) Finish();
        else InvalidateMeasure();
    }

    private void Finish()
    {
        _clock.Stop();
        _progress = 1;
        if (Children.Count > 0) Children[0].Opacity = 1;
        while (Children.Count > 1) Children.RemoveAt(Children.Count - 1);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(availableSize);
        if (Children.Count == 0) return default;
        var target = Children[0].DesiredSize;
        return new Size(_from + (target.Width - _from) * _progress, target.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
            child.Arrange(new Rect(0, 0, _clock.IsEnabled ? child.DesiredSize.Width : finalSize.Width, finalSize.Height));
        return finalSize;
    }
}
