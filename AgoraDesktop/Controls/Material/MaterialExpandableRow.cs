using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// A single focus target owns the disclosure, including when the row enters multi-select.
internal sealed class MaterialExpandableRow : Border
{
    private readonly RotateTransform rotation = new();
    private readonly MaterialCheckBox check = new()
    {
        IsHitTestVisible = false, Focusable = false, Width = 24, MinWidth = 24, Margin = new Thickness(0, 0, 16, 0)
    };
    private readonly WebIcon arrow = SettingsControls.Glyph(RoundedIcons.KeyboardArrowDown, 20);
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
        header.Children.Add(check);
        header.Children.Add(arrow);
        header.Children.Add(trailing);
        header.Children.Add(label);
        var button = new MaterialButton { Name = name, Content = header, MinHeight = 72, Padding = new Thickness(16, 12),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        reveal = new DesktopSettingsReveal(body, false, reduced);
        Child = new StackPanel { Children = { button, reveal } };
        SetSelection(false, false);
        bool held = false;
        button.SetValue(InputElement.IsHoldingEnabledProperty, true);
        button.SetValue(InputElement.IsHoldWithMouseEnabledProperty, true);
        button.AddHandler(PointerPressedEvent, (_, _) => held = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        button.Holding += (_, e) =>
        {
            if (e.HoldingState != HoldingState.Started) return;
            held = e.Handled = true;
            toggleSelection();
        };
        button.ContextRequested += (_, e) =>
        {
            if (!held) toggleSelection();
            e.Handled = true;
        };
        button.Click += (_, _) =>
        {
            if (held) { held = false; return; }
            if (check.IsVisible) { toggleSelection(); return; }
            expanded = !expanded;
            if (expanded) body.Child ??= this.build();
            rotation.Angle = expanded ? 180 : 0;
            reveal.SetExpanded(expanded);
        };
    }

    public void SetSelection(bool selecting, bool selected)
    {
        check.IsVisible = selecting;
        check.IsChecked = selected;
        arrow.IsVisible = !selecting;
        reveal.SetExpanded(expanded && !selecting);
    }
}
