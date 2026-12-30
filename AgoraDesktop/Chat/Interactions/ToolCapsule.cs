using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.SettingsIcons;

namespace AgoraDesktop;

internal sealed class ToolCapsule : Border
{
    private readonly Grid _layers = new();
    private readonly Button _button;
    private Action _click;
    private FrameTimer? _fade;
    internal ToolCapsule(string name, string title, bool selected, Control icon, Control text, Action click)
    {
        _click = click;
        Height = 48;
        CornerRadius = new CornerRadius(24);
        BoxShadow = BoxShadows.Parse("0 2 3 0 #4D000000, 0 6 10 4 #26000000");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon); content.Children.Add(text);
        _layers.Children.Add(content);
        _button = new MaterialButton { Name = name, Content = new CrossfadeSurface(_layers), CornerRadius = CornerRadius,
            Height = 48, Padding = new Thickness(16, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(_button, title);
        _button.Click += (_, e) => { e.Handled = true; _click(); };
        ApplyColors(selected);
        Transitions = [new BrushTransition { Property = BackgroundProperty, Duration = TimeSpan.FromMilliseconds(250) }];
        _button.Transitions = [new BrushTransition { Property = Button.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(250) }];
        Child = _button;
        DetachedFromVisualTree += (_, _) => _fade?.Stop();
    }

    private bool _selected;
    private IDisposable? _ink, _fill;
    private void ApplyColors(bool active)
    {
        _selected = active;
        _ink?.Dispose(); _fill?.Dispose();
        _ink = _button.Bind(Button.ForegroundProperty, this.GetResourceObservable(active ? "OnSelection" : "OnSurface"));
        _fill = this.Bind(BackgroundProperty, this.GetResourceObservable(active ? "Selection" : "SurfaceHigh"));
    }

    internal void ChangeTo(ToolCapsule next)
    {
        _fade?.Stop();
        _click = next._click;
        if (_selected != next._selected) ApplyColors(next._selected);
        var layer = next._layers.Children[0];
        next._layers.Children.RemoveAt(0);
        var old = _layers.Children.Select(v => (Visual: v, v.Opacity)).ToArray();
        layer.Opacity = 0;
        _layers.Children.Add(layer);
        Avalonia.Automation.AutomationProperties.SetName(_button, Avalonia.Automation.AutomationProperties.GetName(next._button));
        var start = Stopwatch.GetTimestamp();
        _fade = new FrameTimer(this, () =>
        {
            var t = Math.Min(1, Stopwatch.GetElapsedTime(start).TotalMilliseconds / 250);
            var fraction = MotionClock.Standard.Ease(t);
            layer.Opacity = fraction;
            foreach (var pair in old) pair.Visual.Opacity = pair.Opacity * (1 - fraction);
            if (t < 1) return;
            _fade!.Stop();
            foreach (var pair in old) _layers.Children.Remove(pair.Visual);
        });
        _fade.Start();
    }
}
