using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class ReadingControlsTests
{
    internal static async Task CheckReadingControlsAsync()
    {
        Check(MessageViewport.AutoScrollSpeed(8) == 0 &&
            MessageViewport.AutoScrollSpeed(90) > MessageViewport.AutoScrollSpeed(20) &&
            MessageViewport.AutoScrollSpeed(-90) == -MessageViewport.AutoScrollSpeed(90) &&
            MessageViewport.AutoScrollSpeed(10000) == 4400, "Auto-scroll dead zone, acceleration and cap");
        var source = new string('a', 479) + "😀" + new string('b', 8200);
        Check(UserDisclosure.Block(source, null).Text.Length == 481 &&
            UserDisclosure.Block(source, new("row", 477, 488)).Start == 477 &&
            UserDisclosure.Block(string.Concat(Enumerable.Repeat("a\n", 40)), null).Text.Length == 28,
            "Reader preserves emoji, newline limits and search boundaries");
        var rail = new MessageRail(_ => { }, id => id);
        rail.Update(Enumerable.Range(0, 2000).Select(i => i.ToString()).ToArray(), true);
        var text = new SearchableTextBlock { Text = string.Join("\n", Enumerable.Repeat("text", 20)), LineHeight = 24 };
        bool expanded = false, read = false;
        var disclosure = new UserDisclosure(text, text.Text!, false, () => true, () => { }, on => expanded = on);
        var longBody = new SearchableTextBlock { LineHeight = 24, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var reader = new UserDisclosure(longBody, source, false, () => true, () => read = true, _ => { });
        var stack = new StackPanel { Width = 270, Children = { disclosure, reader } };
        var host = new Window { Width = 480, Height = 760, ShowInTaskbar = false,
            Content = new Grid { Children = { stack, rail } } };
        host.Show();
        try
        {
            await Task.Delay(140);
            host.UpdateLayout();
            Check(rail.Bounds.Height == 288 && rail.FadeTop && !rail.FadeBottom, "Rail opens at the latest turn");
            rail.SetOffset(200);
            Check(rail.FadeTop && rail.FadeBottom, "Rail fades both scrollable edges");
            rail.SetOffset(0);
            Check(!rail.FadeTop && rail.FadeBottom, "Rail first item is not faded");
            Check(disclosure.Bounds.Height == 320 && !disclosure.Reader, "Medium user message is folded");
            ((Button)disclosure.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            host.UpdateLayout();
            Check(expanded && disclosure.Bounds.Height > 320, "Expand reveals the full medium message");
            disclosure.Search(true, [], null);
            host.UpdateLayout();
            Check(!disclosure.Children[1].IsVisible, "Search temporarily removes folding controls");
            Check(reader.Reader && reader.Bounds.Height <= 320 && longBody.Text?.Length == 481,
                "Oversize rows retain only a bounded excerpt");
            reader.Search(true, [new("row", 1440, 1444)], "row:1440:1444");
            Check(reader.SourceOffset > 0 && reader.SourceOffset <= 1440, "Search selects the reader block");
            ((Button)reader.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(read, "Read Full Message opens the reader");
        }
        finally { host.Close(); }
    }
}
