using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// SettingsTwoPane.kt uses the same destinations on either side of the 840 dp breakpoint.
public sealed class DesktopSettingsShell : Grid
{
    public DesktopSettingsNavigation Navigation { get; }
    internal MaterialSnackbar NoticeBar { get; } = new() { Name = "SettingsSnackbar", ZIndex = 1 };
    public Button BackButton { get; private set; } = null!;
    public bool IsWide { get; private set; }
    public DesktopSettingsPage Overview { get; }
    private readonly Border pane;
    private readonly Dictionary<string, Button> items = new();
    private readonly Func<bool> reduced;
    private readonly Action<string> navigate;
    private string selected = "";
    internal double ContentWidth => selected == "remote" ? 1000 : 840;

    internal DesktopSettingsShell(Func<bool> reduced, Action close, Action<string> navigate, bool tasks,
        double width, Action<bool> layoutChanged)
    {
        this.reduced = reduced;
        this.navigate = navigate;
        DesktopSettingsCategory[] categories = tasks ? [] :
            DesktopSettingsCategory.All.Select(item => item.Localize()).ToArray();
        ColumnDefinitions = new ColumnDefinitions("400,*");
        Name = "SettingsShell";
        this.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));

        Navigation = new DesktopSettingsNavigation();
        Grid.SetColumn(Navigation, 1);
        Children.Add(Navigation);
        Grid.SetColumn(NoticeBar, 1);
        Children.Add(NoticeBar);
        pane = new Border
        {
            CornerRadius = new CornerRadius(0, 24, 24, 0),
            ClipToBounds = true,
            Child = BuildNavigation(close, categories)
        };
        pane.Bind(BackgroundProperty, this.GetResourceObservable("Surface"));
        Children.Add(pane);

        Overview = new DesktopSettingsPage(UiText.Get("Settings"), close, reduced);
        Overview.Body.Spacing = 20;
        foreach (var group in categories.GroupBy(category => category.Group))
        {
            var rows = group.Select(category => DesktopSettingsPage.Row("SettingsHome" + category.Key,
                category.Title, category.Description, category.Icon, () =>
                {
                    if (!IsWide && Navigation.IsCurrent(Overview)) navigate(category.Key);
                }));
            Overview.Body.Children.Add(DesktopSettingsPage.Group(group.Key, rows.ToArray()));
        }

        SetLayout(!tasks && width >= 840);
        if (tasks) return;
        SizeChanged += (_, e) =>
        {
            if (Navigation.IsClosing || e.NewSize.Width <= 0 || (e.NewSize.Width >= 840) == IsWide) return;
            SetLayout(e.NewSize.Width >= 840);
            layoutChanged(IsWide);
        };
    }

    private void SetLayout(bool wide)
    {
        IsWide = wide;
        pane.IsVisible = wide;
        ColumnDefinitions[0].Width = new GridLength(wide ? 400 : 0);
        Navigation.Margin = new Thickness(wide ? 16 : 0, 0);
        UpdateContentWidth();
    }

    private void UpdateContentWidth() => Navigation.MaxWidth = IsWide ? ContentWidth : double.PositiveInfinity;

    private Control BuildNavigation(Action close, IReadOnlyList<DesktopSettingsCategory> categories)
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 12, 20, 12)
        };
        BackButton = MaterialControls.BackButton("SettingsNavBack", () =>
        {
            if (IsWide && !Navigation.IsClosing) close();
        });
        header.Children.Add(BackButton);
        var title = new TextBlock { Text = UiText.Get("Settings"), FontSize = 24, LineHeight = 32, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
        title.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        header.Children.Add(title);
        root.Children.Add(header);

        var list = new StackPanel { Spacing = 8, Margin = new Thickness(12, 0, 12, 24) };
        string? group = null;
        foreach (var category in categories)
        {
            if (category.Group != group)
            {
                group = category.Group;
                var label = new TextBlock
                {
                    Text = group, FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium,
                    Margin = new Thickness(12, 18, 12, 6)
                };
                label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary"));
                list.Children.Add(label);
            }
            list.Children.Add(BuildItem(category));
        }
        var navScroll = new ScrollViewer
        {
            Content = list,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        root.Children.Add(navScroll);
        Grid.SetRow(navScroll, 1);
        SmoothScroll.Attach(navScroll, () => reduced());
        OverlayScrollBar.Attach(navScroll, () => reduced());
        return root;
    }

    private Button BuildItem(DesktopSettingsCategory category)
    {
        var icon = new MaterialIcon
        {
            Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center,
            Data = StreamGeometry.Parse(category.Icon)
        };
        var label = new TextBlock
        {
            Text = category.Title, FontSize = 16, LineHeight = 20, LetterSpacing = .5, FontWeight = FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var summary = new TextBlock
        {
            Text = category.Description, FontSize = 13, LineHeight = 17, LetterSpacing = .25, FontWeight = FontWeight.Normal,
            MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "supporting" }
        };
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Children = { label, summary } };
        Grid.SetColumn(labels, 2);
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("22,12,*"), Children = { icon, labels } };
        var button = new MaterialButton
        {
            Name = "SettingsNav" + category.Key,
            Content = content,
            MinHeight = 56,
            Padding = new Thickness(16, 14),
            CornerRadius = new CornerRadius(24),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Classes = { "settingsNav" }
        };
        AutomationProperties.SetName(button, category.Title);
        button.Click += (_, _) =>
        {
            if (IsWide && !Navigation.IsClosing) navigate(category.Key);
        };
        items[category.Key] = button;
        Transitions Fade(AvaloniaProperty property) => reduced() ? new Transitions() :
            new Transitions { new BrushTransition { Property = property, Duration = TimeSpan.FromMilliseconds(250),
                Easing = MotionClock.Standard } };
        button.Transitions = Fade(Button.BackgroundProperty);
        icon.Transitions = Fade(MaterialIcon.ForegroundProperty);
        label.Transitions = Fade(TextBlock.ForegroundProperty);
        summary.Transitions = Fade(TextBlock.ForegroundProperty);
        return button;
    }

    public void Select(string key)
    {
        if (selected == key) return;
        if (items.TryGetValue(selected, out var previous)) previous.Classes.Remove("selected");
        selected = key;
        UpdateContentWidth();
        if (items.TryGetValue(key, out var current))
        {
            current.Classes.Add("selected");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (IsWide && !Navigation.IsClosing && selected == key) current.BringIntoView();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    internal void FocusCategory()
    {
        if (items.TryGetValue(selected, out var current)) current.Focus();
        else BackButton.Focus();
    }
}
