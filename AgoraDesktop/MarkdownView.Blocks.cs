using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig.Extensions.Tables;
using Markdig.Syntax;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private Control CodeControl(CodeBlock code)
    {
        string value = code.Lines.ToString();
        string language = code is FencedCodeBlock fenced ? (fenced.Info ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "" : "";
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,24"), Margin = new Thickness(8, 4) };
        var label = new TextBlock { Text = language.ToUpperInvariant(), FontFamily = new FontFamily("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono"), FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ActionInk")); header.Children.Add(label);
        var copy = new Button { Name = "CopyCode", Classes = { "preview" }, Width = 24, Height = 24,
            Content = new WebIcon { Width = 14, Height = 14, Data = StreamGeometry.Parse("M15 20 H5 V7 C5 6.45 4.55 6 4 6 H4 C3.45 6 3 6.45 3 7 V20 C3 21.1 3.9 22 5 22 H15 C15.55 22 16 21.55 16 21 V21 C16 20.45 15.55 20 15 20 z M20 16 V4 C20 2.9 19.1 2 18 2 H9 C7.9 2 7 2.9 7 4 V16 C7 17.1 7.9 18 9 18 H18 C19.1 18 20 17.1 20 16 z M18 16 H9 V4 H18 V16 z") } };
        ToolTip.SetTip(copy, "Copy code"); Avalonia.Automation.AutomationProperties.SetName(copy, "Copy code");
        copy.Click += async (_, e) =>
        {
            e.Handled = true;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(value);
        };
        Grid.SetColumn(copy, 1); header.Children.Add(copy);
        var body = PlainText(value);
        body.Name = "MarkdownCode"; body.FontFamily = new FontFamily("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono");
        body.FontSize = _thought ? 12 : 14; body.LineHeight = _thought ? 18.7 : 22;
        body.TextWrapping = _wrapCode ? TextWrapping.Wrap : TextWrapping.NoWrap;
        var scroll = new ScrollViewer { Content = body, Padding = new Thickness(8),
            HorizontalScrollBarVisibility = _wrapCode ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var stack = new StackPanel { Children = { header, scroll } };
        var surface = new Border { Name = "MarkdownCodeBlock", CornerRadius = new CornerRadius(8), Child = stack,
            Margin = new Thickness(0, 8) };
        surface.Bind(BackgroundProperty, this.GetResourceObservable("CodeSurface"));
        return surface;
    }

    private Control ListControl(ListBlock list, string source)
    {
        var panel = new StackPanel { Name = "MarkdownList", Margin = new Thickness(list.Parent is ListItemBlock ? 8 : 0, 4, 0, 4) };
        int number = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 4) };
            var marker = PlainText(list.IsOrdered ? (number++).ToString(CultureInfo.InvariantCulture) + ". " : "\u2022 ");
            if (!list.IsOrdered) marker.Margin = new Thickness(0, 0, 0, 4);
            row.Children.Add(marker);
            var content = ContainerControl(item, source);
            Grid.SetColumn(content, 1); row.Children.Add(content); panel.Children.Add(row);
        }
        return panel;
    }

    private Control TableControl(Table table, string source)
    {
        int columns = table.OfType<TableRow>().Select(row => row.Count).DefaultIfEmpty(0).Max();
        var grid = new Grid { Name = "MarkdownTable", ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("Auto", columns))) };
        int rowIndex = 0;
        foreach (var row in table.OfType<TableRow>())
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            int column = 0;
            foreach (var cell in row.OfType<TableCell>())
            {
                var content = ContainerControl(cell, source);
                if (row.IsHeader) content.SetValue(TextBlock.FontWeightProperty, FontWeight.Bold);
                var surface = new Border { MinWidth = 160, MaxWidth = 360, Padding = new Thickness(16), Child = content,
                    VerticalAlignment = VerticalAlignment.Stretch };
                Grid.SetColumn(surface, column++); Grid.SetRow(surface, rowIndex); grid.Children.Add(surface);
            }
            rowIndex++;
        }
        var viewport = new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var border = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = viewport };
        border.Bind(BackgroundProperty, this.GetResourceObservable("TableSurface"));
        return border;
    }
}
