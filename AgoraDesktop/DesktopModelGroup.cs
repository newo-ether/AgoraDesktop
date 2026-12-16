using System;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

// The provider header and its model rows form one continuous card. Only the
// last visible edge gets the section's bottom corners.
internal sealed class DesktopModelGroup : StackPanel
{
    private readonly Button header;
    private readonly Func<StackPanel> buildRows;
    private readonly bool reduced;
    private DesktopSettingsReveal? reveal;
    private CornerRadius corners;

    public DesktopModelGroup(Button header, Func<StackPanel> buildRows, bool reduced)
    {
        this.header = header;
        this.buildRows = buildRows;
        this.reduced = reduced;
        Children.Add(header);
    }

    public void SetCorners(CornerRadius value)
    {
        corners = value;
        header.CornerRadius = corners;
        UpdateLastRow();
    }

    public void SetExpanded(string name, bool expanded, bool animate)
    {
        if (reveal is null && expanded)
        {
            reveal = new DesktopSettingsReveal(buildRows(), !animate, reduced, vertical: true) { Name = name };
            Children.Add(reveal);
            UpdateLastRow();
        }
        reveal?.SetExpanded(expanded);
    }

    private void UpdateLastRow()
    {
        if (reveal?.Child is StackPanel rows && rows.Children.Count > 0 && rows.Children[^1] is Button last)
            last.CornerRadius = new CornerRadius(0, 0, corners.BottomRight, corners.BottomLeft);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        // SettingsModelProviderGroups.kt subtracts the currently revealed height,
        // including during reversal and when reduced motion uses a fade.
        double height = reveal is { IsVisible: true } ? reveal.Bounds.Height : 0;
        header.CornerRadius = new CornerRadius(corners.TopLeft, corners.TopRight,
            Math.Max(0, corners.BottomRight - height), Math.Max(0, corners.BottomLeft - height));
        return result;
    }
}
