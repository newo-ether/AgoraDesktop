using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// composer.js context-menu and style.css context-* metrics.
public sealed class WebContextMenu : Border
{
    public TextBlock Usage { get; } = Label("", true);
    public TextBlock Percent { get; } = Label("", true);
    public WebContextBar Bar { get; } = new();
    public StackPanel Legend { get; } = new() { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };

    public WebContextMenu(ContextUsage usage, bool reduced)
    {
        Name = "ContextMenu"; Width = 240; Padding = new Thickness(16, 12);
        var body = new StackPanel { Spacing = 10 };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,Auto") };
        Grid.SetColumn(Percent, 2); head.Children.Add(Usage); head.Children.Add(Percent);
        body.Children.Add(head); body.Children.Add(Bar); body.Children.Add(Legend); Child = body;
        Update(usage, reduced, false);
    }

    public void Update(ContextUsage usage, bool reduced, bool animate = true)
    {
        Usage.Text = UiText.ContextLabel(usage); Percent.Text = usage.PercentLabel;
        Bar.Update(usage, reduced, animate);
        Legend.Children.Clear();
        foreach (var part in usage.Parts)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("10,8,Auto,*,Auto"), Height = 20 };
            var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center };
            dot.Bind(BackgroundProperty, this.GetResourceObservable(Role(part.Key, usage.OverCompactThreshold)));
            var title = Label(part.Key switch { "system" => "System prompt", "tools" => "Tools", "messages" => "Messages", "free" => "Free", _ => "Reserved" });
            var count = Label(part.Label); count.Margin = new Thickness(12, 0, 0, 0);
            count.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
            Grid.SetColumn(title, 2); Grid.SetColumn(count, 4);
            row.Children.Add(dot); row.Children.Add(title); row.Children.Add(count); Legend.Children.Add(row);
        }
    }

    internal static string Role(string key, bool over) => key switch
    { "system" => "Primary", "tools" => "Secondary", "messages" => over ? "Error" : "Tertiary", "reserved" => "Outline", _ => "SurfaceVariant" };
    private static TextBlock Label(string text, bool medium = false) => new()
    { Text = text, FontSize = 14, LineHeight = 20, FontWeight = medium ? FontWeight.Medium : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center };
}

public sealed class WebContextBar : Panel
{
    private readonly Border _reserve = Segment("reserved");
    private readonly Border[] _segments = [Segment("system"), Segment("tools"), Segment("messages")];
    private readonly FrameTimer _clock;
    private readonly double[] _from = new double[4], _widths = new double[4], _targets = new double[4];
    private DateTime _started;
    private bool _initialized;
    private static readonly Avalonia.Animation.Easings.SplineEasing Curve = MotionClock.Standard;
    public IReadOnlyList<Border> Segments => _segments;
    public Border Reserved => _reserve;

    public WebContextBar()
    {
        Height = 12;
        Bind(BackgroundProperty, this.GetResourceObservable("SurfaceVariant"));
        Children.Add(_reserve); foreach (var segment in _segments) Children.Add(segment);
        _clock = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    public void Update(ContextUsage usage, bool reduced, bool animate)
    {
        Tick();
        var parts = usage.Parts;
        bool changed = !_initialized;
        for (int i = 0; i < 4; i++)
        {
            var key = i == 3 ? "reserved" : new[] { "system", "tools", "messages" }[i];
            int tokens = parts.FirstOrDefault(part => part.Key == key)?.Tokens ?? 0;
            double target = Math.Min(1, (double)tokens / usage.TokenBudget);
            changed |= _targets[i] != target;
            _targets[i] = target;
            var segment = i == 3 ? _reserve : _segments[i];
            segment.MinWidth = tokens == 0 ? 0 : 4;
            segment.Bind(Border.BackgroundProperty, this.GetResourceObservable(WebContextMenu.Role(key, usage.OverCompactThreshold)));
        }
        if (!changed) return;
        Array.Copy(_widths, _from, 4);
        bool tween = _initialized && animate && !reduced; _initialized = true;
        _started = DateTime.UtcNow;
        if (tween) _clock.Start();
        else { _clock.Stop(); Array.Copy(_targets, _widths, 4); InvalidateArrange(); }
    }

    private void Tick()
    {
        if (!_clock.IsEnabled) return;
        double progress = Math.Clamp((DateTime.UtcNow - _started).TotalMilliseconds / 400, 0, 1), t = Curve.Ease(progress);
        for (int i = 0; i < 4; i++) _widths[i] = _from[i] + (_targets[i] - _from[i]) * t;
        InvalidateArrange();
        if (progress >= 1) _clock.Stop();
    }

    private static Border Segment(string name) => new() { Name = "ContextPart_" + name };
    protected override Size MeasureOverride(Size availableSize)
    { foreach (var child in Children) child.Measure(new Size(availableSize.Width, 12)); return new Size(0, 12); }
    protected override Size ArrangeOverride(Size finalSize)
    {
        Clip = new RectangleGeometry(new Rect(finalSize), 6, 6);
        double reserved = Math.Max(_reserve.MinWidth, _widths[3] * finalSize.Width);
        _reserve.Arrange(new Rect(finalSize.Width - reserved, 0, reserved, 12));
        var widths = Enumerable.Range(0, 3).Select(i => _widths[i] * finalSize.Width).ToArray();
        double overflow = Math.Max(0, widths.Sum() + 4 - finalSize.Width);
        var flexible = Enumerable.Range(0, 3).ToList();
        while (overflow > .001 && flexible.Count > 0)
        {
            double weight = flexible.Sum(i => widths[i]), removed = 0;
            foreach (int i in flexible.ToArray())
            {
                double shrink = weight == 0 ? 0 : overflow * widths[i] / weight;
                double next = Math.Max(_segments[i].MinWidth, widths[i] - shrink);
                removed += widths[i] - next; widths[i] = next;
                if (next <= _segments[i].MinWidth) flexible.Remove(i);
            }
            if (removed <= .001) break;
            overflow -= removed;
        }
        double x = 0;
        for (int i = 0; i < 3; i++)
        {
            double width = Math.Max(_segments[i].MinWidth, widths[i]);
            _segments[i].Arrange(new Rect(x, 0, width, 12)); x += width + 2;
        }
        return finalSize;
    }
}
