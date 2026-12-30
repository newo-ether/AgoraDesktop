using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

// Long client lists and smaller windows keep their title and actions in reach.
internal sealed class FiloSettingsDialog : MaterialPageDialog
{
    internal static TextBlock Description(string message) => new()
    {
        Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 20,
        Margin = new Thickness(0, 0, 0, 8)
    };

    internal FiloSettingsDialog(string title, bool reduced, double width) : base(title, reduced)
    {
        PreferredWidth = width;
        Heading.TextWrapping = TextWrapping.Wrap;
        Heading.MaxLines = 2;
        Heading.TextTrimming = TextTrimming.CharacterEllipsis;
        var scroll = (ScrollViewer)Surface.Child!;
        Surface.Child = null;
        Section.Children.Remove(Heading);
        Section.Margin = new Thickness(0, 0, 8, 0);
        Footer.Margin = new Thickness(0, 16, 8, 0);
        Grid.SetRow(scroll, 1);
        Grid.SetRow(Footer, 2);
        Surface.Child = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(24, 22, 16, 16),
            Children = { Heading, scroll, Footer }
        };
    }
}
