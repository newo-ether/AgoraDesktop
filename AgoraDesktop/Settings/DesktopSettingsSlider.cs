using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

// Settings sliders show gesture feedback immediately and persist once the gesture finishes.
internal sealed class DesktopSettingsSlider : Border
{
    public WebRangeSlider Input { get; }
    private bool pending;

    public DesktopSettingsSlider(string name, string title, string? description, string iconPath,
        double minimum, double maximum, double value, bool discrete, bool reduced, Func<double, string> format, Action<double> commit,
        Func<double, bool>? specified = null, Action? reset = null, bool composer = false)
    {
        title = UiText.Get(title);
        if (description is not null) description = UiText.Get(description);
        Padding = composer ? default : new Thickness(16);
        if (!composer) this.Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));
        var icon = new WebIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(iconPath), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        icon.Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("Primary"));
        var heading = new TextBlock { Text = title, FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap };
        var label = new TextBlock { Name = name + "Value", FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary"));
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(reset is null ? "*,12,Auto" : "*,12,Auto,8,Auto") };
        header.Children.Add(heading); Grid.SetColumn(label, 2); header.Children.Add(label);
        Button? resetButton = null;
        if (reset is not null)
        {
            resetButton = new Button { Name = name + "Reset", Classes = { "preview", "textAction" }, Padding = new Thickness(0),
                MinHeight = 0, VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = "Reset", FontSize = 12, LineHeight = 20 } };
            resetButton.Bind(Button.ForegroundProperty, this.GetResourceObservable("CardInk"));
            AutomationProperties.SetName(resetButton, "Reset " + title);
            resetButton.Click += (_, _) => { pending = false; reset(); };
            Grid.SetColumn(resetButton, 4); header.Children.Add(resetButton);
        }
        var summary = new TextBlock { Text = description, FontSize = 14, LineHeight = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, composer ? 4 : 0, 0, 0),
            IsVisible = description is not null };
        summary.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        Input = new WebRangeSlider(discrete, reduced) { Name = name, Minimum = minimum, Maximum = maximum, Value = value, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetName(Input, title);
        void Feedback()
        {
            bool explicitValue = specified?.Invoke(Input.Value) ?? true;
            label.Text = explicitValue ? format(Input.Value) : "Not specified";
            label.FontSize = explicitValue ? (composer ? 13 : 14) : 12;
            label.FontWeight = explicitValue ? FontWeight.Bold : FontWeight.Normal;
            label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(explicitValue ? "Primary" : "PlaceholderInk"));
            if (resetButton is not null) resetButton.IsVisible = explicitValue;
        }
        if (composer)
        {
            header.ColumnDefinitions = new ColumnDefinitions("*,0,Auto,0,Auto");
            heading.LineHeight = 23; heading.LetterSpacing = .5;
            label.LineHeight = 18; label.LetterSpacing = .1;
            summary.FontSize = 13; summary.LineHeight = 19; summary.LetterSpacing = .25;
            Input.Height = 48;
        }
        Feedback();
        Input.ValueChanged += (_, _) => { pending = true; Feedback(); };
        void Finish()
        {
            if (!pending) return;
            pending = false; commit(Input.Value);
        }
        Input.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Finish(), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        Input.KeyUp += (_, _) => Finish();
        Input.LostFocus += (_, _) => Finish();
        var body = new StackPanel(); body.Children.Add(header); body.Children.Add(summary); body.Children.Add(Input);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*") };
        layout.Children.Add(icon); Grid.SetColumn(body, 2); layout.Children.Add(body); Child = layout;
    }
}
