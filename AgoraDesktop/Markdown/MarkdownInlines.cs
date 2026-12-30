using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

internal sealed class MarkdownInlines(bool thought, MarkdownFormulaPresenter formulas,
    MarkdownCitations citations, MarkdownLinks navigation)
{
    internal SearchableTextBlock PlainText(string text, int sourceStart = -1)
    {
        var body = new SearchableTextBlock { Text = text, FontSize = thought ? 13 : 16,
            LineHeight = thought ? 20.9 : 26.4, TextWrapping = TextWrapping.Wrap, Classes = { "body" } };
        if (sourceStart >= 0) body.SetSourcePositions(Enumerable.Range(sourceStart, text.Length).ToArray());
        return body;
    }

    internal SearchableTextBlock InlineText(IEnumerable<Markdig.Syntax.Inlines.Inline>? inline, string source, bool restoreParents = false)
    {
        var text = PlainText("");
        var links = new List<MarkdownLink>();
        int position = 0;
        text.Inlines = new InlineCollection();
        if (inline != null && restoreParents)
        {
            // Block images can split a link or bold span. Keep the surrounding
            // text's ancestors and source indices without mutating Markdig's AST.
            foreach (var leaf in inline)
            {
                var section = new Span();
                int start = position;
                AddInlines([leaf], section.Inlines, source, links, ref position);
                for (var ancestor = leaf.Parent; ancestor != null; ancestor = ancestor.Parent)
                {
                    if (ancestor is EmphasisInline emphasis) ApplyEmphasis(section, emphasis);
                    if (ancestor is LinkInline { IsImage: false } link)
                        navigation.AddLink(links, section, start, position, link.GetDynamicUrl?.Invoke() ?? link.Url);
                }
                text.Inlines.Add(section);
            }
        }
        else if (inline != null) AddInlines(inline, text.Inlines, source, links, ref position);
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
                else if (item is InlineUIContainer { Child: Control { Tag: FormulaReference math } })
                { hasFormula = true; formulaSources.Add((formulaPosition++, math.Original)); }
                else if (item is InlineUIContainer { Child: Control { Tag: MarkdownCitations.CitationTag alt } })
                { formulaSources.Add((formulaPosition++, alt.Text)); }
                else formulaPosition++;
        }
        FormulaSources(text.Inlines);
        text.SetFormulaSources(formulaSources);
        // Fixed prose line heights clip embedded formulas and their shared text baseline.
        if (hasFormula) text.LineHeight = double.NaN;
        navigation.BindLinks(text, links);
        return text;
    }

    private void AddInlines(IEnumerable<Markdig.Syntax.Inlines.Inline> container, InlineCollection target, string source,
        List<MarkdownLink> links, ref int position)
    {
        foreach (var item in container)
        {
            switch (item)
            {
                case MarkdownMathInline math:
                    var formula = formulas.FormulaInline(math);
                    math.Rendered = formula is not null;
                    if (formula is null) MarkdownLinks.AppendRun(target, math.Original, ref position);
                    else { target.Add(formula); position++; }
                    break;
                case LiteralInline literal:
                    foreach (var part in citations.LiteralParts(literal))
                        if (part.Chip is { } chip) citations.InsertCitation(target, chip, ref position);
                        else navigation.AppendLiteral(target, literal, part.Text, links, ref position);
                    break;
                case HtmlEntityInline entity: MarkdownLinks.AppendRun(target, entity.Transcoded.ToString(), ref position); break;
                case HtmlInline html: MarkdownLinks.AppendRun(target, html.Tag, ref position); break;
                case LineBreakInline line: MarkdownLinks.AppendRun(target, line.IsHard ? "\n" : " ", ref position); break;
                case CodeInline code:
                    var run = new Run(code.Content) { FontFamily = AgoraFontCollection.Code, FontSize = thought ? 12 : 14 };
                    target.Add(run); position += code.Content.Length; break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    ApplyEmphasis(span, emphasis);
                    AddInlines(emphasis, span.Inlines, source, links, ref position); target.Add(span); break;
                case LinkInline link when citations.TryGetWrapper(link.Span.Start, out var group):
                    citations.InsertCitation(target, group, ref position); break;
                case LinkInline link:
                    int start = position;
                    var label = new Span();
                    AddInlines(link, label.Inlines, source, links, ref position);
                    if (!link.IsImage) navigation.AddLink(links, label, start, position, link.GetDynamicUrl?.Invoke() ?? link.Url);
                    target.Add(label); break;
                case AutolinkInline auto:
                    var autoRun = new Run(auto.Url);
                    navigation.AddLink(links, autoRun, position, position + auto.Url.Length, auto.IsEmail ? "mailto:" + auto.Url : auto.Url);
                    target.Add(autoRun); position += auto.Url.Length; break;
                case TaskList task: MarkdownLinks.AppendRun(target, task.Checked ? "[x] " : "[ ] ", ref position); break;
                case ContainerInline nested: AddInlines(nested, target, source, links, ref position); break;
                default: MarkdownLinks.AppendRun(target, MarkdownDocumentParser.Slice(source, item.Span.Start, item.Span.End), ref position); break;
            }
        }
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
                case LinkInline link when citations.TryGetWrapper(link.Span.Start, out var group):
                    if (group.Length > 0) positions.Add(-1);
                    break;
                case LinkInline { IsImage: true } image:
                    int before = positions.Count; MapInlineSource(image, positions);
                    for (int index = before; index < positions.Count; index++) positions[index] = -1;
                    break;
                case ContainerInline nested: MapInlineSource(nested, positions); break;
                case LiteralInline literal:
                    foreach (var part in citations.LiteralParts(literal))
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

    private static void ApplyEmphasis(Span span, EmphasisInline emphasis)
    {
        if (emphasis.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
        else if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeight.Bold;
        else span.FontStyle = FontStyle.Italic;
    }
}
