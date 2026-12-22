using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed class WebConversationSearchBar : Border
{
    public TextBox Field { get; } = new MaterialPlainTextField() { Name = "ThreadSearchField", Padding = default,
        FontSize = 16, LineHeight = 23, LetterSpacing = .5, PlaceholderText = UiText.Get("Search…"), VerticalAlignment = VerticalAlignment.Center };
    public TextBlock Count { get; } = new() { Name = "ThreadSearchCount", Text = "0/0", FontSize = 11, LineHeight = 15,
        FontWeight = FontWeight.Medium, LetterSpacing = .5, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
    public Button Previous { get; }
    public Button Next { get; }
    public event Action? Dismissed;
    public event Action<int>? Move;

    public WebConversationSearchBar()
    {
        Name = "ThreadSearchBar"; Height = 52; CornerRadius = new CornerRadius(26); Padding = new Thickness(5, 0);
        Classes.Add("capsule");
        this.Bind(BackgroundProperty, this.GetResourceObservable("Tonal4"));
        BoxShadow = BoxShadows.Parse("0 1 3 0 #40000000, 0 4 8 3 #18000000");
        Count.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        Field.Bind(TextBox.PlaceholderForegroundProperty, this.GetResourceObservable("ActionInk"));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("44,*,Auto,38,38") };
        var back = Button("ThreadSearchBack", UiText.Get("Close"), "M20 11H7.83l5.59-5.59L12 4l-8 8 8 8 1.42-1.41L7.83 13H20v-2z", 44);
        Previous = Button("ThreadSearchPrevious", UiText.Get("Previous match"), "M7.41 15.41 12 10.83l4.59 4.58L18 14l-6-6-6 6z", 38);
        Next = Button("ThreadSearchNext", UiText.Get("Next match"), "M7.41 8.59 12 13.17l4.59-4.58L18 10l-6 6-6-6z", 38);
        grid.Children.Add(back); grid.Children.Add(Field); Grid.SetColumn(Field, 1);
        grid.Children.Add(Count); Grid.SetColumn(Count, 2);
        grid.Children.Add(Previous); Grid.SetColumn(Previous, 3); grid.Children.Add(Next); Grid.SetColumn(Next, 4);
        Child = grid;
        AutomationProperties.SetName(Field, UiText.Get("Search"));
        back.Click += (_, _) => Dismissed?.Invoke();
        Previous.Click += (_, _) => Move?.Invoke(-1); Next.Click += (_, _) => Move?.Invoke(1);
        Field.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Dismissed?.Invoke(); } };
    }

    public void SetCount(int index, int count, bool searching = false, bool failed = false)
    {
        Count.Text = failed ? UiText.Get("Search failed") : $"{index + 1}/{count}";
        Previous.IsEnabled = !searching && index > 0;
        Next.IsEnabled = !searching && index >= 0 && index < count - 1;
    }
    private static Button Button(string name, string label, string geometry, int size)
    {
        var button = new MaterialButton { Name = name, Width = size, Height = size, Content = new WebIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(geometry) } };
        AutomationProperties.SetName(button, label); return button;
    }
}
