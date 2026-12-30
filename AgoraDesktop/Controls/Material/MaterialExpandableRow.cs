using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// A single focus target owns the disclosure, including when the row enters multi-select.
internal sealed class MaterialExpandableRow : MaterialButton
{
    private readonly RotateTransform rotation = new();
    private readonly Border selection = new() { Width = 0, Opacity = 0, ClipToBounds = true };
    private bool selecting;
    private readonly MaterialCheckBox check = new()
    {
        IsHitTestVisible = false, Focusable = false, Width = 24, MinWidth = 24, Height = 24, MinHeight = 24,
        Padding = default, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly MaterialIcon arrow = SettingsControls.Glyph(RoundedIcons.KeyboardArrowDown, 20);
    private readonly DesktopSettingsReveal reveal;
    private readonly Decorator body = new();
    private readonly Func<Control> build;
    private bool expanded;

    public MaterialExpandableRow(string name, Control label, Control trailing, Func<Control> build,
        bool reduced, Action toggleSelection)
    {
        this.build = build;
        ClipToBounds = true;
        Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));
        arrow.RenderTransform = rotation;
        arrow.Margin = new Thickness(4, 0, 0, 0);
        if (!reduced) rotation.Transitions = new Transitions
        {
            new DoubleTransition { Property = RotateTransform.AngleProperty, Duration = TimeSpan.FromMilliseconds(200) }
        };
        var header = new DockPanel();
        DockPanel.SetDock(arrow, Dock.Right);
        DockPanel.SetDock(trailing, Dock.Right);
        selection.Child = check;
        if (!reduced) selection.Transitions = new Transitions
        {
            new DoubleTransition { Property = WidthProperty, Easing = MotionClock.Standard },
            new DoubleTransition { Property = OpacityProperty, Easing = MotionClock.Standard }
        };
        header.Children.Add(selection);
        header.Children.Add(arrow);
        header.Children.Add(trailing);
        header.Children.Add(label);
        Name = name;
        Padding = default;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        reveal = new DesktopSettingsReveal(body, false, reduced);
        Content = new StackPanel { Children = { new Border { Child = header, Padding = new Thickness(16) }, reveal } };
        bool held = false;
        SetValue(InputElement.IsHoldingEnabledProperty, true);
        SetValue(InputElement.IsHoldWithMouseEnabledProperty, true);
        AddHandler(PointerPressedEvent, (_, _) => held = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Holding += (_, e) =>
        {
            if (e.HoldingState != HoldingState.Started) return;
            held = e.Handled = true;
            toggleSelection();
        };
        ContextRequested += (_, e) =>
        {
            if (!held) toggleSelection();
            e.Handled = true;
        };
        Click += (_, _) =>
        {
            if (held) { held = false; return; }
            if (selecting) { toggleSelection(); return; }
            expanded = !expanded;
            if (expanded) body.Child ??= this.build();
            rotation.Angle = expanded ? 180 : 0;
            reveal.SetExpanded(expanded);
        };
    }

    public void SetSelection(bool selecting, bool selected)
    {
        if (this.selecting != selecting)
        {
            this.selecting = selecting;
            if (selection.Transitions is { } transitions)
                foreach (var transition in transitions.OfType<DoubleTransition>())
                    transition.Duration = TimeSpan.FromMilliseconds(selecting ? 200 : 150);
            selection.Width = selecting ? 40 : 0;
            selection.Opacity = selecting ? 1 : 0;
        }
        check.IsChecked = selected;
        arrow.IsVisible = !selecting;
        reveal.SetExpanded(expanded && !selecting);
    }
}
