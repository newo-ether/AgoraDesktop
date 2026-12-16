using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AgoraDesktop;

// The information row keeps one opacity clock across streaming checkpoints.
public sealed class WebAssistantActions : Grid
{
    public StackPanel Information { get; } = new() { Name = "AssistantInformation" };
    private readonly Grid _tail = new() { Height = 32, Margin = new Thickness(0, 12, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Left, Width = 11 };
    private bool? _visible;
    private bool? _reduced;
    private FrameTimer? _motion;

    public WebAssistantActions()
    {
        Name = "AssistantActions";
        MinHeight = 44;
        Children.Add(Information);
        Children.Add(_tail);
    }

    public void Update(Control? actions, bool visible, bool answerTail, bool reduced)
    {
        Information.Children.Clear();
        if (actions is not null) Information.Children.Add(actions);
        Information.IsHitTestVisible = visible;
        Information.IsEnabled = visible;
        AutomationProperties.SetAccessibilityView(Information, visible ? AccessibilityView.Default : AccessibilityView.Raw);
        if (_visible != visible || _reduced != reduced)
        {
            _motion?.Stop();
            double target = visible ? 1 : 0;
            if (_visible is null || reduced) Information.Opacity = target;
            else
            {
                double from = Information.Opacity;
                var started = DateTime.UtcNow;
                _motion = new FrameTimer(this, () =>
                {
                    double progress = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / (visible ? 320 : 220));
                    Information.Opacity = from + (target - from) * progress;
                    if (progress >= 1) _motion?.Stop();
                });
                _motion.Start();
            }
            _visible = visible;
        }
        _tail.IsVisible = answerTail;
        if (answerTail && (_tail.Children.Count == 0 || _reduced != reduced))
        {
            _tail.Children.Clear();
            _tail.Children.Add(new GenerationDot(reduced));
        }
        _reduced = reduced;
    }
}
