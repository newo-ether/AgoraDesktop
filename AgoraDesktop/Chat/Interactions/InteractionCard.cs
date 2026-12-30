using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed record InteractionHeader(string Title, string Geometry, string? Server, string Position);

internal static class InteractionCard
{
    internal static Control Create(InteractionHeader headerText, Control body, Grid actions,
        bool busy, bool folded, bool reducedMotion, System.Action<bool> setFolded)
    {
        var (title, geometry, server, position) = headerText;
        var full = new StackPanel { Margin = new Thickness(16, 14), IsEnabled = !busy };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("18,8,Auto,8,*,Auto"), MinHeight = 20,
            Margin = new Thickness(0, 0, 40, 0) };
        var icon = MaterialIcon.Create(geometry, 18);
        icon.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, icon.GetResourceObservable("Primary"));
        header.Children.Add(icon);
        var label = new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Bold, LetterSpacing = .1,
            VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 2); header.Children.Add(label);
        var host = new TextBlock { Text = server, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 14,
            LineHeight = 20, IsVisible = server is not null, VerticalAlignment = VerticalAlignment.Center };
        host.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, host.GetResourceObservable("Muted"));
        Grid.SetColumn(host, 4); header.Children.Add(host);
        var counter = new TextBlock { Text = position, FontSize = 12, LineHeight = 16, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        counter.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, counter.GetResourceObservable("Muted"));
        Grid.SetColumn(counter, 5); header.Children.Add(counter);
        var minimize = new MaterialButton { Name = "CollapseInteraction", Width = 48, Height = 48,
            Content = MaterialIcon.Create(CollapseGeometry, 20), IsEnabled = !busy };
        minimize.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, minimize.GetResourceObservable("Muted"));
        Avalonia.Automation.AutomationProperties.SetName(minimize, UiText.Get("Collapse interaction"));
        full.Children.Add(header);
        body.Margin = new Thickness(0, 10, 0, 0);
        full.Children.Add(body); full.Children.Add(actions);
        var capsuleBody = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var capsuleIcon = MaterialIcon.Create(geometry, 18);
        capsuleIcon.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, capsuleIcon.GetResourceObservable("Primary"));
        capsuleBody.Children.Add(capsuleIcon);
        capsuleBody.Children.Add(new TextBlock { Text = title,
            FontSize = 14, LineHeight = 20, LetterSpacing = .1, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
        var expand = MaterialIcon.Create(ExpandGeometry, 18);
        expand.Margin = new Thickness(2, 0, 0, 0);
        expand.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, expand.GetResourceObservable("Muted"));
        capsuleBody.Children.Add(expand);
        var capsule = new MaterialButton { Name = "ExpandInteraction", Content = capsuleBody,
            Height = 48, Padding = new Thickness(16, 0), IsEnabled = !busy };
        Avalonia.Automation.AutomationProperties.SetName(capsule, UiText.Get("Expand interaction"));
        var card = new InteractionCardPanel(full, capsule, minimize, folded, reducedMotion);
        minimize.Click += (_, e) =>
        {
            e.Handled = true; setFolded(true);
            card.SetFolded(true); capsule.Focus();
        };
        capsule.Click += (_, e) =>
        {
            e.Handled = true; setFolded(false);
            card.SetFolded(false); minimize.Focus();
        };
        return card;
    }

    internal static Button Action(string label, string name, bool filled = false)
    {
        var button = new MaterialButton { Name = name, Content = new TextBlock { Text = UiText.Get(label), FontSize = 14,
            LineHeight = 20, FontWeight = FontWeight.Medium, LetterSpacing = .1 },
            Classes = { "textAction", "interactionAction" } };
        if (filled) button.Classes.Add("filledAction");
        return button;
    }

    internal const string TerminalGeometry = "M20 4 H4 C2.89 4 2 4.9 2 6 V18 C2 19.1 2.89 20 4 20 H20 C21.1 20 22 19.1 22 18 V6 C22 4.9 21.11 4 20 4 z M20 18 H4 V8 H20 V18 z M12 16 C12 15.45 12.45 15 13 15 H17 C17.55 15 18 15.45 18 16 C18 16.55 17.55 17 17 17 H13 C12.45 17 12 16.55 12 16 z M6.79 9.71 C7.18 9.32 7.81 9.32 8.2 9.71 L10.79 12.3 C11.18 12.69 11.18 13.32 10.79 13.71 L8.2 16.3 C7.81 16.69 7.18 16.69 6.79 16.3 C6.4 15.91 6.4 15.28 6.79 14.89 L8.67 13 L6.79 11.12 C6.4 10.73 6.4 10.1 6.79 9.71 z";
    internal const string HelpGeometry = "M11 18h2v-2h-2v2zm1-16a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16zm0-14a4 4 0 0 0-4 4h2a2 2 0 1 1 4 0c0 2-3 1.75-3 5h2c0-2.25 3-2.5 3-5a4 4 0 0 0-4-4z";
    private const string CollapseGeometry = "M11 13v6H9v-4H5v-2h6zM15 5v4h4v2h-6V5h2z";
    private const string ExpandGeometry = "M5 19v-6h2v4h4v2H5zM17 11V7h-4V5h6v6h-2z";
}
