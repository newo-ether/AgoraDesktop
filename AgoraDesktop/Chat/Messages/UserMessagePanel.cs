using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

// Measure the bubble first. Keep actions inside the hover region, wrapping below only if needed.
public sealed class UserMessagePanel : Panel
{
    private readonly Control _bubble;
    private readonly Control _actions;

    public UserMessagePanel(Control bubble, Control actions)
    {
        _bubble = bubble;
        _actions = actions;
        Classes.Add("userMessage");
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        Children.Add(bubble);
        Children.Add(actions);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _bubble.Measure(availableSize);
        _actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var bubble = _bubble.DesiredSize;
        var actions = _actions.DesiredSize;
        return bubble.Width + actions.Width <= availableSize.Width
            ? new Size(bubble.Width + actions.Width, System.Math.Max(bubble.Height, actions.Height))
            : new Size(System.Math.Max(bubble.Width, actions.Width), bubble.Height + actions.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var bubble = _bubble.DesiredSize;
        var actions = _actions.DesiredSize;
        bool wrap = bubble.Width + actions.Width > finalSize.Width;
        _bubble.Arrange(new Rect(finalSize.Width - bubble.Width, 0, bubble.Width, bubble.Height));
        _actions.Arrange(new Rect(finalSize.Width - actions.Width - (wrap ? 0 : bubble.Width),
            wrap ? bubble.Height : 0, actions.Width, actions.Height));
        return finalSize;
    }
}
