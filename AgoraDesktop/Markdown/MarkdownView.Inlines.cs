using System;
using System.Collections.Generic;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private WebSearchText InlineText(IEnumerable<Markdig.Syntax.Inlines.Inline>? inline, string source)
    {
        var text = PlainText("");
        var links = new List<(int Start, int End, Uri Uri)>();
        int position = 0;
        text.Inlines = new InlineCollection();
        if (inline is not null) AddInlines(inline, text.Inlines, source, links, ref position);
        var sourcePositions = new List<int>();
        if (inline is not null) MapInlineSource(inline, sourcePositions);
        text.SetSourcePositions(sourcePositions.ToArray());
        var formulaSources = new List<(int Position, string Source)>();
        int formulaPosition = 0;
        bool hasFormula = false;
        void FormulaSources(InlineCollection collection)
        {
            foreach (var item in collection)
                if (item is Run run) formulaPosition += run.Text?.Length ?? 0;
                else if (item is Span span) FormulaSources(span.Inlines);
                else if (item is InlineUIContainer { Child: Control { Tag: MarkdownMathInline math } })
                { hasFormula = true; formulaSources.Add((formulaPosition++, math.Original)); }
                else if (item is InlineUIContainer { Child: Control { Tag: CitationTag alt } })
                { formulaSources.Add((formulaPosition++, alt.Text)); }
                else formulaPosition++;
        }
        FormulaSources(text.Inlines);
        text.SetFormulaSources(formulaSources);
        // Fixed prose line heights clip embedded formulas and their shared text baseline.
        if (hasFormula) text.LineHeight = double.NaN;
        Point? pressed = null;
        text.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(text).Properties.IsLeftButtonPressed) pressed = e.GetPosition(text);
        };
        text.PointerReleased += async (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            var point = e.GetPosition(text);
            if (pressed is not { } start || Math.Abs(point.X - start.X) + Math.Abs(point.Y - start.Y) > 4 || text.SelectionStart != text.SelectionEnd) return;
            pressed = null;
            int index = text.TextLayout.HitTestPoint(point).TextPosition;
            foreach (var link in links)
                if (index >= link.Start && index < link.End)
                {
                    var launcher = TopLevel.GetTopLevel(this)?.Launcher;
                    if (launcher is not null) await launcher.LaunchUriAsync(link.Uri);
                    e.Handled = true; return;
                }
        };
        return text;
    }

    private void AddInlines(IEnumerable<Markdig.Syntax.Inlines.Inline> container, InlineCollection target, string source,
        List<(int Start, int End, Uri Uri)> links, ref int position)
    {
        foreach (var item in container)
        {
            switch (item)
            {
                case MarkdownMathInline math:
                    var formula = FormulaInline(math);
                    math.Rendered = formula is not null;
                    if (formula is null) AppendRun(target, math.Original, ref position);
                    else { target.Add(formula); position++; }
                    break;
                case LiteralInline literal:
                    foreach (var part in LiteralParts(literal))
                        if (part.Chip is { } chip) InsertCitation(target, chip, ref position);
                        else AppendRun(target, part.Text, ref position);
                    break;
                case HtmlEntityInline entity: AppendRun(target, entity.Transcoded.ToString(), ref position); break;
                case HtmlInline html: AppendRun(target, html.Tag, ref position); break;
                case LineBreakInline line: AppendRun(target, line.IsHard ? "\n" : " ", ref position); break;
                case CodeInline code:
                    var run = new Run(code.Content) { FontFamily = new FontFamily("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono"), FontSize = _thought ? 12 : 14 };
                    target.Add(run); position += code.Content.Length; break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                    else if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeight.Bold;
                    else span.FontStyle = FontStyle.Italic;
                    AddInlines(emphasis, span.Inlines, source, links, ref position); target.Add(span); break;
                case LinkInline link when _wrappers.TryGetValue(link.Span.Start, out var group):
                    InsertCitation(target, group, ref position); break;
                case LinkInline link:
                    int start = position;
                    var label = new Span();
                    AddInlines(link, label.Inlines, source, links, ref position);
                    if (!link.IsImage && SafeLink(link.GetDynamicUrl?.Invoke() ?? link.Url) is { } uri)
                    {
                        label.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("Primary"));
                        links.Add((start, position, uri));
                    }
                    target.Add(label); break;
                case AutolinkInline auto:
                    var url = SafeLink(auto.IsEmail ? "mailto:" + auto.Url : auto.Url);
                    var autoRun = new Run(auto.Url);
                    if (url is not null)
                    {
                        autoRun.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("Primary"));
                        links.Add((position, position + auto.Url.Length, url));
                    }
                    target.Add(autoRun); position += auto.Url.Length; break;
                case TaskList task: AppendRun(target, task.Checked ? "[x] " : "[ ] ", ref position); break;
                case ContainerInline nested: AddInlines(nested, target, source, links, ref position); break;
                default: AppendRun(target, Slice(source, item.Span.Start, item.Span.End), ref position); break;
            }
        }
    }

    private static void AppendRun(InlineCollection target, string value, ref int position)
    {
        target.Add(new Run(value));
        position += value.Length;
    }

    private void MapInlineSource(IEnumerable<Markdig.Syntax.Inlines.Inline> container, List<int> positions)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case MarkdownMathInline math:
                    if (!math.Rendered) Map(math.Original, math.Span.Start, true);
                    else positions.Add(-1);
                    break;
                case LinkInline link when _wrappers.TryGetValue(link.Span.Start, out var group):
                    if (group.Length > 0) positions.Add(-1);
                    break;
                case LinkInline { IsImage: true } image:
                    int before = positions.Count; MapInlineSource(image, positions);
                    for (int index = before; index < positions.Count; index++) positions[index] = -1;
                    break;
                case ContainerInline nested: MapInlineSource(nested, positions); break;
                case LiteralInline literal:
                    foreach (var part in LiteralParts(literal))
                        if (part.Chip is not null) positions.Add(-1);
                        else Map(part.Text, part.Start, true);
                    break;
                case HtmlEntityInline entity: Map(entity.Transcoded.ToString(), entity.Span.Start, false); break;
                case HtmlInline html: Map(html.Tag, html.Span.Start, true); break;
                case LineBreakInline line: Map(line.IsHard ? "\n" : " ", line.Span.Start, false); break;
                case CodeInline code: Map(code.Content, code.Span.Start + code.DelimiterCount, true); break;
                case AutolinkInline auto: Map(auto.Url, auto.Span.Start + 1, true); break;
                case TaskList task: Map(task.Checked ? "[x] " : "[ ] ", -1, false); break;
                default: Map(new string(' ', Math.Max(0, inline.Span.End - inline.Span.Start + 1)), inline.Span.Start, true); break;
            }
        }
        void Map(string value, int start, bool consecutive)
        {
            for (int index = 0; index < value.Length; index++) positions.Add(start < 0 ? -1 : start + (consecutive ? index : 0));
        }
    }

    private static Uri? SafeLink(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" or "mailto" ? uri : null;
}
