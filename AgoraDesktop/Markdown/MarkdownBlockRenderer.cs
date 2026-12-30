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

internal sealed class MarkdownBlockRenderer(MarkdownView owner, bool thought,
    MarkdownParagraph paragraphs, MarkdownInlines inlines)
{
    internal int CodeSize { get; set; } = 14;
    internal bool WrapCode { get; set; } = true;
    internal LinkReferenceDefinition[] Definitions { get; set; } = [];

    internal Control BlockControl(Block block, string source)
    {
        switch (block)
        {
            case HeadingBlock heading:
                if (heading.IsSetext)
                {
                    // A delta ending just after a line-leading "=" or "-" inside
                    // unfinished display math is not a Markdown heading.
                    string raw = MarkdownDocumentParser.Slice(source, heading.Span.Start, heading.Span.End);
                    if (MarkdownFormulaPresenter.HasOpenDisplayMath(raw))
                        return inlines.PlainText(raw.Replace('\r', ' ').Replace('\n', ' '), heading.Span.Start);
                }
                if (paragraphs.ContainsImages(heading.Inline)) return paragraphs.Render(heading.Inline, source);
                var title = inlines.InlineText(heading.Inline, source);
                int level = Math.Clamp(heading.Level, 1, 6) - 1;
                title.Name = "MarkdownHeading";
                title.FontSize = (thought ? new double[] { 18, 16, 15, 14, 13, 13 } : new double[] { 22, 19, 17, 16, 15, 15 })[level];
                title.LineHeight = (thought ? new double[] { 25.3, 23.1, 22, 20.9, 20.9, 20.9 } : new double[] { 30.8, 27.5, 25.3, 24.2, 24.2, 24.2 })[level];
                title.FontWeight = level < 4 ? FontWeight.Bold : FontWeight.Medium;
                return title;
            case MarkdownMathSection section: return paragraphs.Render(section.Inline, source);
            case ParagraphBlock { Inline.FirstChild: Markdig.Syntax.Inlines.LinkInline { IsImage: false, NextSibling: null } link }
                when owner.Media != null && Agora.Execution.MarkdownMedia.IsVideo(link.Url):
                return paragraphs.VideoCard(link.Url!);
            case ParagraphBlock or HtmlBlock when owner.Media != null && block.Span.Start >= 0 &&
                block.Span.End < source.Length && Agora.Execution.MarkdownMedia.VideoBlock(
                    source[block.Span.Start..(block.Span.End + 1)]) is { } video:
                return paragraphs.VideoCard(video);
            case ParagraphBlock paragraph: return paragraphs.Render(paragraph.Inline, source);
            case CodeBlock code: return CodeControl(code);
            case ListBlock list: return ListControl(list, source);
            case QuoteBlock quote:
                var quoted = new Grid { ColumnDefinitions = new ColumnDefinitions("2,11,*"), Margin = new Thickness(3, 2, 0, 2) };
                var rule = new Border(); rule.Bind(Border.BackgroundProperty, owner.GetResourceObservable("OnSurface")); quoted.Children.Add(rule);
                var inside = ContainerControl(quote, source); inside.Margin = new Thickness(0, 4, 16, 4);
                Grid.SetColumn(inside, 2); quoted.Children.Add(inside); return quoted;
            case ThematicBreakBlock:
                var line = new Border { Height = 1 }; line.Bind(Border.BackgroundProperty, owner.GetResourceObservable("OutlineVariant")); return line;
            case Markdig.Extensions.Tables.Table table: return TableControl(table, source);
            case HtmlBlock html: return inlines.PlainText(html.Lines.ToString(), html.Span.Start);
            case ContainerBlock container: return ContainerControl(container, source);
            default: return inlines.PlainText(MarkdownDocumentParser.Slice(source, block.Span.Start, block.Span.End), block.Span.Start);
        }
    }

    private StackPanel ContainerControl(ContainerBlock container, string source)
    {
        var panel = new StackPanel { Spacing = thought ? 5 : 8 };
        foreach (var child in container)
            if (!MarkdownDocumentParser.MetadataOnly(child, Definitions)) panel.Children.Add(BlockControl(child, source));
        return panel;
    }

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
        label.Bind(TextBlock.ForegroundProperty, owner.GetResourceObservable("Muted")); header.Children.Add(label);
        var copy = new MaterialButton { Name = "CopyCode", Width = 40, Height = 40, Padding = default, CornerRadius = new CornerRadius(20),
            Content = new MaterialIcon { Width = 16, Height = 16, Data = StreamGeometry.Parse("M15 20 H5 V7 C5 6.45 4.55 6 4 6 H4 C3.45 6 3 6.45 3 7 V20 C3 21.1 3.9 22 5 22 H15 C15.55 22 16 21.55 16 21 V21 C16 20.45 15.55 20 15 20 z M20 16 V4 C20 2.9 19.1 2 18 2 H9 C7.9 2 7 2.9 7 4 V16 C7 17.1 7.9 18 9 18 H18 C19.1 18 20 17.1 20 16 z M18 16 H9 V4 H18 V16 z") } };
        copy.Bind(Button.ForegroundProperty, owner.GetResourceObservable("Muted"));
        Avalonia.Automation.AutomationProperties.SetName(copy, UiText.Get("Copy code"));
        copy.Click += async (_, e) =>
        {
            e.Handled = true;
            var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(value);
        };
        Grid.SetColumn(copy, 1); header.Children.Add(copy);
        var body = inlines.PlainText(value);
        body.Bind(TextBlock.ForegroundProperty, owner.GetResourceObservable("OnSurface"));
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
        body.Name = "MarkdownCode"; body.FontFamily = AgoraFontCollection.Code;
        (body.FontSize, body.LineHeight) = CodeMetrics(CodeSize, thought);
        body.TextWrapping = WrapCode ? TextWrapping.Wrap : TextWrapping.NoWrap;
        var scroll = new ScrollViewer { Content = body, Padding = new Thickness(8),
            HorizontalScrollBarVisibility = WrapCode ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (!WrapCode) owner.HorizontalGestures.Track(scroll);
        if (owner.AllowHtmlPreview && language is "HTML" or "HTML-PREVIEW" &&
            code is FencedCodeBlock { ClosingFencedCharCount: > 0 } complete &&
            complete.ClosingFencedCharCount >= complete.OpeningFencedCharCount)
        {
            header.Children.Clear();
            return new HtmlCodeCard(owner, complete.Span.End, language == "HTML-PREVIEW", value, label, copy, scroll);
        }
        var stack = new StackPanel { Children = { header, scroll } };
        var surface = new Border { Name = "MarkdownCodeBlock", CornerRadius = new CornerRadius(24), Child = stack,
            Margin = new Thickness(0, 8) };
        surface.Bind(Border.BackgroundProperty, owner.GetResourceObservable("SurfaceContainerLow"));
        return surface;
    }

    private Control ListControl(ListBlock list, string source)
    {
        var panel = new StackPanel { Name = "MarkdownList", Margin = new Thickness(list.Parent is ListItemBlock ? 8 : 0, 4, 0, 4) };
        int number = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            if (MarkdownDocumentParser.MetadataOnly(item, Definitions)) continue;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 4) };
            var marker = inlines.PlainText(list.IsOrdered ? (number++).ToString(CultureInfo.InvariantCulture) + ". " : "\u2022 ");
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
        owner.HorizontalGestures.Track(viewport);
        var border = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = viewport };
        border.Bind(Border.BackgroundProperty, owner.GetResourceObservable("TableSurface"));
        return border;
    }
}
