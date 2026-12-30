using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// SettingsScaffold.kt geometry. The title is one glyph run glued to the scroll offset.
public sealed class DesktopSettingsPage : Grid
{
    public StackPanel Body { get; } = new() { Spacing = 24, Margin = new Thickness(24, 154, 24, 32) };
    public ScrollViewer Viewport { get; }
    public TextBlock Heading { get; }
    public Button Back { get; }
    public StackPanel HeaderActions { get; } = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
    private readonly Canvas titleLayer;
    private readonly ScaleTransform titleScale = new(1, 1);
    private bool _twoPane;
    internal string? ScrollKey { get; init; }
    internal SettingsDraft? Draft { get; set; }

    public DesktopSettingsPage(string title, Action back, Func<bool>? reduced = null, double contentWidth = 840)
    {
        ClipToBounds = true;
        this.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
        Viewport = new ScrollViewer { Name = "SettingsViewport", Content = Body, MaxWidth = contentWidth, AllowAutoHide = false,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Children.Add(Viewport);
        var bar = new Border { Height = 64, VerticalAlignment = VerticalAlignment.Top };
        bar.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
        Children.Add(bar);
        titleLayer = new Canvas { MaxWidth = contentWidth, HorizontalAlignment = HorizontalAlignment.Stretch, IsHitTestVisible = false };
        Heading = new TextBlock { Name = "SettingsHeading", Text = title, FontSize = 33, LineHeight = 40,
            FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis,
            RenderTransform = titleScale, RenderTransformOrigin = RelativePoint.TopLeft };
        Heading.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        titleLayer.Children.Add(Heading);
        Children.Add(titleLayer);
        var actions = new Grid { MaxWidth = contentWidth, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 64, VerticalAlignment = VerticalAlignment.Top };
        Back = MaterialControls.BackButton("SettingsBack", () =>
        {
            // Escape also uses this button in wide mode, where it is hidden.
            // An outgoing page stays mounted during the fade but no longer owns Back.
            if (Parent is DesktopSettingsNavigation navigation && navigation.IsCurrent(this) &&
                Draft?.GuardNavigation(back) != true) back();
        });
        Back.Margin = new Thickness(16, 12, 0, 12);
        Back.HorizontalAlignment = HorizontalAlignment.Left;
        actions.Children.Add(Back); actions.Children.Add(HeaderActions); Children.Add(actions);
        SmoothScroll.Attach(Viewport, reduced);
        OverlayScrollBar.Attach(Viewport, reduced);
        Viewport.ScrollChanged += (_, _) => PositionTitle();
        SizeChanged += (_, _) => PositionTitle();
        AttachedToVisualTree += (_, _) => PositionTitle();
    }

    /// <summary>
    /// In the two-pane shell the category is chosen in the navigation pane, so the
    /// page keeps the title but drops its own back button (SettingsTwoPane.kt).
    /// </summary>
    public bool TwoPane
    {
        get => _twoPane;
        set
        {
            _twoPane = value;
            Back.IsVisible = !value;
            HeaderActions.Margin = new Thickness(0, 0, 4, 0);
            PositionTitle();
        }
    }

    private void PositionTitle()
    {
        double width = Math.Max(0, Math.Min(Viewport.MaxWidth, Bounds.Width) - 40);
        double font = 33;
        Heading.MaxWidth = double.PositiveInfinity;
        Heading.FontSize = font;
        Heading.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        while (font > 20 && Heading.DesiredSize.Width > width)
        {
            Heading.FontSize = --font;
            Heading.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
        Heading.MaxWidth = width;
        bool compact = Bounds.Width is > 0 and < 400;
        var margin = Body.Margin;
        Body.Margin = new Thickness(margin.Left, compact ? 136 : 154, margin.Right, margin.Bottom);
        double travel = compact ? 58 : 66;
        double fraction = Math.Clamp(Viewport.Offset.Y / travel, 0, 1);
        double eased = fraction == 0 ? 0 : fraction == 1 ? 1 : Ease(fraction);
        titleScale.ScaleX = titleScale.ScaleY = 1 - (1 - 22 / font) * eased;
        Canvas.SetLeft(Heading, 24 + (_twoPane ? 0 : 46 * eased));
        Canvas.SetTop(Heading, 18 + travel * (1 - fraction));
    }

    private static double Ease(double x)
    {
        double low = 0, high = 1;
        for (int i = 0; i < 16; i++)
        {
            double t = (low + high) / 2, u = 1 - t;
            if (3 * u * u * t * .2 + 3 * u * t * t * .5 + t * t * t < x) low = t; else high = t;
        }
        double value = (low + high) / 2;
        return 3 * (1 - value) * value * value + value * value * value;
    }

    /// <summary>One SettingsIconContent row: a primary leading icon beside a caption and the field below it.</summary>
    public static Control IconFieldRow(string name, string icon, string caption, Control field, double gap = 4)
    {
        var heading = MaterialFields.FieldHeading(caption);
        heading.Bind(TextBlock.ForegroundProperty, heading.GetResourceObservable("OnSurface"));
        field.Margin = new Thickness(0, gap, 0, 0);
        return MaterialFields.FieldGroup(name, icon, new StackPanel { Children = { heading, field } }, 2);
    }

    internal static CornerRadius GroupCorners(int i, int length) =>
        new CornerRadius(i == 0 ? 24 : 5, i == 0 ? 24 : 5, i == length - 1 ? 24 : 5, i == length - 1 ? 24 : 5);

    public static StackPanel Group(string? title, params Control[] rows)
    {
        var group = new StackPanel();
        if (title is not null)
        {
            var label = new TextBlock { Text = UiText.Get(title), FontSize = 13, LineHeight = 18, LetterSpacing = .1,
                FontWeight = FontWeight.Medium, Margin = new Thickness(16, 12) };
            label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("Primary"));
            group.Children.Add(label);
        }
        for (int i = 0; i < rows.Length; i++)
        {
            var corners = GroupCorners(i, rows.Length);
            if (rows[i] is Button button) button.CornerRadius = corners;
            else if (rows[i] is Border border) border.CornerRadius = corners;
            else if (rows[i] is DesktopModelGroup models) models.SetCorners(corners);
            else if (rows[i] is StackPanel { Children.Count: > 0 } groupRows && groupRows.Children[0] is Button header)
                header.CornerRadius = corners;
            rows[i].Margin = new Thickness(0, i == 0 ? 0 : 2, 0, 0);
            group.Children.Add(rows[i]);
        }
        return group;
    }

    /// <summary>The muted "nothing here yet" row: faint icon, muted title, fainter summary.</summary>
    public static Button Empty(string name, string title, string summary, string path, double minHeight = 64,
        bool compactLabels = false, string iconColor = "EmptyIconInk")
    {
        var row = Row(name, title, summary, path, () => { }, compactLabels: compactLabels, iconColor: iconColor);
        row.MinHeight = minHeight;
        row.VerticalContentAlignment = VerticalAlignment.Center;
        var grid = (Grid)row.Content!;
        var labels = (StackPanel)grid.Children[1];
        labels.Children[0].Bind(TextBlock.ForegroundProperty, labels.Children[0].GetResourceObservable("Muted"));
        labels.Children[1].Bind(TextBlock.ForegroundProperty, labels.Children[1].GetResourceObservable("PlaceholderInk"));
        row.IsHitTestVisible = false; row.Focusable = false;
        return row;
    }

    public static Button Add(string name, string label, Action action)
    {
        label = UiText.Get(label);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(new MaterialIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(SettingsControls.AddIcon), VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = label, FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center });
        var button = new MaterialButton { Name = name, MinHeight = 56, Content = content, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Bind(Button.ForegroundProperty, button.GetResourceObservable("Primary"));
        button.Bind(Button.BackgroundProperty, button.GetResourceObservable("Tonal1"));
        button.Click += (_, _) => action();
        AutomationProperties.SetName(button, label);
        return button;
    }

    public static ToggleButton Switch(string name, string title, string summary, string icon, Func<bool> read, Action change,
        bool independentSwitch = false)
    {
        var row = SwitchAsync(name, title, summary, icon, read, () => { change(); return Task.CompletedTask; });
        // Compose reserves a 48 dp touch target when the switch has its own onCheckedChange.
        if (independentSwitch)
        {
            row.MinHeight = 80;
            row.VerticalContentAlignment = VerticalAlignment.Center;
        }
        return row;
    }

    public static ToggleButton SwitchAsync(string name, string title, string summary, string icon, Func<bool> read, Func<Task> change,
        bool translate = true, Button? action = null, string iconColor = "Primary")
    {
        var row = new ToggleButton { Classes = { "desktopSettingsSwitch" } };
        Control trailing = new MaterialSwitch();
        if (action != null)
            trailing = new StackPanel { Orientation = Orientation.Horizontal, Children = { action, trailing } };
        ConfigureRow(row, name, translate ? UiText.Get(title) : title, translate ? UiText.Get(summary) : summary,
            icon, trailing, true, iconColor: iconColor);
        MaterialControls.BindSwitch(row, read, change);
        return row;
    }

    // Compose PromptSettingItem: description, 4dp gap, then two lines of bodySmall.
    public static Button PromptRow(string name, string title, string description, string prompt, Action edit)
    {
        var preview = new TextBlock { Name = name + "Preview", Text = prompt, Margin = new Thickness(0, 4, 0, 0),
            FontSize = 12, FontWeight = FontWeight.Normal, LineHeight = 16, MaxLines = 2, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .72 };
        preview.Bind(TextBlock.ForegroundProperty, preview.GetResourceObservable("Muted"));
        var row = new MaterialButton();
        ConfigureRow(row, name, UiText.Get(title), UiText.Get(description), RoundedIcons.Psychology, null, true, preview);
        row.Click += (_, _) => edit();
        return row;
    }

    public static Button Row(string name, string title, string summary, string? path, Action action, Control? trailing = null,
        bool tonal = true, bool compactLabels = false, string iconColor = "Primary", double headlinePadding = 0)
    {
        var row = new MaterialButton();
        ConfigureRow(row, name, title, summary, path, trailing, tonal, compactLabels: compactLabels,
            iconColor: iconColor, headlinePadding: headlinePadding);
        row.Click += (_, _) => action();
        return row;
    }

    /// <summary>A SettingsItem whose leading glyph and headline are live controls, e.g. the
    /// About update row that swaps its spinner and crossfades its label.</summary>
    public static Button Row(string name, string title, Control leading, Control headline, string summary, Action action, bool tonal = true)
    {
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(headline);
        var description = new TextBlock { Name = name + "Description", Text = summary, FontSize = 13,
            LineHeight = 17, LetterSpacing = .25, FontWeight = FontWeight.Normal, TextWrapping = TextWrapping.Wrap,
            IsVisible = !string.IsNullOrWhiteSpace(summary) };
        description.Bind(TextBlock.ForegroundProperty, description.GetResourceObservable("Muted"));
        labels.Children.Add(description);
        leading.VerticalAlignment = VerticalAlignment.Center;
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,Auto") };
        content.Children.Add(leading);
        Grid.SetColumn(labels, 2); content.Children.Add(labels);
        var row = new MaterialButton { Name = name, Content = content, Padding = new Thickness(16, 16, 16, 16),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        if (tonal) row.Bind(Button.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        AutomationProperties.SetName(row, title);
        row.Click += (_, _) => action();
        return row;
    }

    public static Border Information(string name, string title, string summary, string path, string iconColor = "Muted")
    {
        var row = new Border
        {
            Name = name, Padding = RowPadding(path, summary),
            Child = RowContent(name, title, summary, path, null, null, false, iconColor, 0)
        };
        row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        return row;
    }

    private static void ConfigureRow(Button row, string name, string title, string summary, string? path, Control? trailing, bool tonal,
        Control? preview = null, bool compactLabels = false, string iconColor = "Primary", double headlinePadding = 0)
    {
        row.Name = name;
        row.Content = RowContent(name, title, summary, path, trailing, preview, compactLabels, iconColor, headlinePadding);
        row.Padding = RowPadding(path, summary);
        row.HorizontalAlignment = HorizontalAlignment.Stretch; row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        if (row is ToggleButton) row.Classes.Add("preview");
        if (tonal) row.Bind(Button.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        AutomationProperties.SetName(row, title);
    }

    private static Thickness RowPadding(string? path, string summary)
    {
        // Android's SettingsItem pads 16dp vertically around a headline+supporting pair and 12dp
        // around a single line; the desktop keeps that rule verbatim.
        double vertical = string.IsNullOrWhiteSpace(summary) ? 12 : 16;
        return new Thickness(path is null ? 32 : 16, vertical, 16, vertical);
    }

    private static Grid RowContent(string name, string title, string summary, string? path, Control? trailing,
        Control? preview, bool compactLabels, string iconColor, double headlinePadding)
    {
        // Compose trims leading above the first and below the final baseline.
        // The 16/13 sp Outfit runs occupy 20/17 dp at rest.
        var labels = new StackPanel { Spacing = compactLabels ? 0 : 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = title, FontSize = 16, LineHeight = compactLabels ? 24 : 20,
            Padding = new Thickness(0, headlinePadding),
            LetterSpacing = compactLabels ? 0 : .5, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap });
        var description = new TextBlock { Name = name + "Description", Text = summary, FontSize = compactLabels ? 14 : 13,
            LineHeight = compactLabels ? 16 : 17, LetterSpacing = compactLabels ? 0 : .25, FontWeight = FontWeight.Normal, TextWrapping = TextWrapping.Wrap,
            IsVisible = !string.IsNullOrWhiteSpace(summary) };
        description.Bind(TextBlock.ForegroundProperty, description.GetResourceObservable("Muted")); labels.Children.Add(description);
        if (preview is not null) labels.Children.Add(preview);
        // A null path drops the leading icon and indents the labels to 32, matching the phone's model
        // rows (SettingsItem startPadding 16 plus the row's own 16) which carry no leading icon.
        var content = new Grid { ColumnDefinitions = path is null ? new ColumnDefinitions("*,Auto") : new ColumnDefinitions("24,16,*,Auto") };
        int labelColumn = 0;
        if (path is not null)
        {
            var icon = new MaterialIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(path), VerticalAlignment = VerticalAlignment.Center };
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable(iconColor));
            content.Children.Add(icon); labelColumn = 2;
        }
        Grid.SetColumn(labels, labelColumn); content.Children.Add(labels);
        if (trailing is not null) { trailing.Margin = new Thickness(16, 0, 0, 0); Grid.SetColumn(trailing, path is null ? 1 : 3); content.Children.Add(trailing); }
        return content;
    }
}
