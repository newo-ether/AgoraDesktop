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
    private static (int Size, double Height) CodeMetrics(int size, bool thought)
    {
        if (thought) size = Math.Max(9, size - 2);
        double height = thought ? size * 17.0 / 12 : size * 20.0 / 14;
        return (size, Math.Round(height, MidpointRounding.AwayFromZero) * 1.1);
    }

    internal static string CodeCss(int size)
    {
        var normal = CodeMetrics(size, false);
        var thought = CodeMetrics(size, true);
        return FormattableString.Invariant($".markdown .code-block pre code{{font-size:{normal.Size}px;line-height:{normal.Height:0.#}px}}.markdown.thought .code-block pre code{{font-size:{thought.Size}px;line-height:{thought.Height:0.#}px}}");
    }

    private Control CodeControl(CodeBlock code)
    {
        string value = code.Lines.ToString();
        string language = code is FencedCodeBlock fenced
            ? fenced.Info?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? "CODE"
            : "CODE";
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,40"), Margin = new Thickness(8, 0) };
        var label = new TextBlock { Text = language, FontSize = 12, LineHeight = 16, FontWeight = FontWeight.Medium, LetterSpacing = .5,
            Margin = new Thickness(8, 0, 4, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted")); header.Children.Add(label);
        var copy = new MaterialButton { Name = "CopyCode", Width = 40, Height = 40, Padding = default, CornerRadius = new CornerRadius(20),
            Content = new WebIcon { Width = 16, Height = 16, Data = StreamGeometry.Parse("M15 20 H5 V7 C5 6.45 4.55 6 4 6 H4 C3.45 6 3 6.45 3 7 V20 C3 21.1 3.9 22 5 22 H15 C15.55 22 16 21.55 16 21 V21 C16 20.45 15.55 20 15 20 z M20 16 V4 C20 2.9 19.1 2 18 2 H9 C7.9 2 7 2.9 7 4 V16 C7 17.1 7.9 18 9 18 H18 C19.1 18 20 17.1 20 16 z M18 16 H9 V4 H18 V16 z") } };
        copy.Bind(Button.ForegroundProperty, this.GetResourceObservable("Primary"));
        Avalonia.Automation.AutomationProperties.SetName(copy, "Copy code");
        copy.Click += async (_, e) =>
        {
            e.Handled = true;
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(value);
        };
        Grid.SetColumn(copy, 1); header.Children.Add(copy);
        var body = PlainText(value);
        body.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSurface"));
        // Indentation and fences are absent from the displayed code.
        var positions = new int[value.Length];
        int at = 0;
        for (int i = 0; i < code.Lines.Count; i++)
        {
            var slice = code.Lines.Lines[i].Slice;
            for (int j = 0; j < slice.Length && at < value.Length; j++) positions[at++] = slice.Start + j;
            if (at < value.Length && value[at] == '\r') positions[at++] = slice.End + 1;
            if (at < value.Length && value[at] == '\n') positions[at++] = slice.End + 1;
        }
        body.SetSourcePositions(positions);
        body.Name = "MarkdownCode"; body.FontFamily = new FontFamily("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono");
        (body.FontSize, body.LineHeight) = CodeMetrics(_codeSize, _thought);
        body.TextWrapping = _wrapCode ? TextWrapping.Wrap : TextWrapping.NoWrap;
        var scroll = new ScrollViewer { Content = body, Padding = new Thickness(8),
            HorizontalScrollBarVisibility = _wrapCode ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (!_wrapCode) TrackHorizontalInteraction(scroll);
        if (AllowHtmlPreview && language is "HTML" or "HTML-PREVIEW" &&
            code is FencedCodeBlock { ClosingFencedCharCount: > 0 } complete &&
            complete.ClosingFencedCharCount >= complete.OpeningFencedCharCount)
        {
            header.Children.Clear();
            return new HtmlCodeCard(this, complete.Span.End, language == "HTML-PREVIEW", value, label, copy, scroll);
        }
        var stack = new StackPanel { Children = { header, scroll } };
        var surface = new Border { Name = "MarkdownCodeBlock", CornerRadius = new CornerRadius(24), Child = stack,
            Margin = new Thickness(0, 8) };
        surface.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainerLow"));
        return surface;
    }

    private Control ListControl(ListBlock list, string source)
    {
        var panel = new StackPanel { Name = "MarkdownList", Margin = new Thickness(list.Parent is ListItemBlock ? 8 : 0, 4, 0, 4) };
        int number = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            if (MetadataOnly(item, _publishedDefinitions)) continue;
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
        TrackHorizontalInteraction(viewport);
        var border = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = viewport };
        border.Bind(BackgroundProperty, this.GetResourceObservable("TableSurface"));
        return border;
    }
}
