using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Layout;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private static bool HasOpenDisplayMath(string text)
    {
        string? close = null;
        for (int i = 0; i + 1 < text.Length; i++)
        {
            if (text[i] is not ('\\' or '$')) continue;
            var pair = text.AsSpan(i, 2);
            if (close != null && pair.SequenceEqual(close)) close = null;
            else if (close == null && pair.SequenceEqual(@"\[")) close = @"\]";
            else if (close == null && pair.SequenceEqual("$$")) close = "$$";
            else if (text[i] != '\\') continue;
            i++;
        }
        return close != null;
    }

    private Control MathParagraph(ContainerInline? inline, string source)
    {
        bool images = ContainsImages(inline);
        if (inline is null || !images && !inline.OfType<MarkdownMathInline>().Any(math => math.Display)) return InlineText(inline, source);
        double gap = _thought ? 5 : 8;
        var panel = new StackPanel { Spacing = gap };
        var pending = new List<Markdig.Syntax.Inlines.Inline>();
        foreach (var item in images ? Leaves(inline) : inline)
        {
            if (item is LinkInline picture && _imageOrdinals.ContainsKey(picture))
            {
                if (pending.LastOrDefault() is LineBreakInline) pending.RemoveAt(pending.Count - 1);
                Flush();
                panel.Children.Add(ImageBlock(picture));
                continue;
            }
            if (item is not MarkdownMathInline { Display: true } math)
            {
                if (item is LineBreakInline && pending.Count == 0 && panel.Children.LastOrDefault() is MarkdownImageSlot) continue;
                if (item is LineBreakInline && pending.Count == 0 && panel.Children.LastOrDefault() is ScrollViewer previous)
                {
                    previous.Margin += new Thickness(0, 0, 0, gap);
                    continue;
                }
                pending.Add(item);
                continue;
            }
            // WebUI inserts two line breaks on both sides of display math.
            // An adjacent source break adds one spacer, never an empty text row.
            double before = 2 * gap;
            if (pending.LastOrDefault() is LineBreakInline)
            {
                pending.RemoveAt(pending.Count - 1);
                before += gap;
            }
            Flush();
            var text = InlineText([math], source);
            text.Name = "MarkdownDisplayFormula";
            text.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
            text.HorizontalAlignment = HorizontalAlignment.Left;
            var viewport = MathViewport(text, "MarkdownMathViewport");
            viewport.Margin = new Thickness(0, before, 0, 2 * gap);
            panel.Children.Add(viewport);
        }
        Flush();
        return panel;
        void Flush()
        {
            if (pending.Count == 0) return;
            if (!images || pending.Any(item => item is not LiteralInline literal || !string.IsNullOrWhiteSpace(literal.Content.ToString())))
                panel.Children.Add(InlineText(pending.ToArray(), source, images));
            pending.Clear();
        }
    }

    // Reuse already-shaped formulas while the surrounding paragraph grows.
    // Scope the lookup to the block being replaced, including nested bold/link spans.
    private readonly Dictionary<(int Offset, string Source), (InlineCollection Owner, InlineUIContainer Inline)> _reusableMath = new();

    private void CollectFormulaInlines(Control control)
    {
        if (control is SearchableTextBlock { Inlines: { } inlines }) Collect(inlines);
        else foreach (var child in control.GetLogicalChildren().OfType<Control>()) CollectFormulaInlines(child);

        void Collect(InlineCollection items)
        {
            foreach (var item in items)
                if (item is Span span) Collect(span.Inlines);
                else if (item is InlineUIContainer { Child: Control { Tag: MarkdownMathInline math } } container)
                    _reusableMath[(math.Span.Start, math.Original)] = (items, container);
        }
    }

    private InlineUIContainer? FormulaInline(MarkdownMathInline math)
    {
        if (_reusableMath.Remove((math.Span.Start, math.Original), out var prior))
        {
            prior.Owner.Remove(prior.Inline);
            return prior.Inline;
        }
        var control = FormulaControl(math);
        return control is null ? null : new InlineUIContainer(control) { BaselineAlignment = BaselineAlignment.Baseline };
    }

    private Control? FormulaControl(MarkdownMathInline math)
    {
        var formula = new DesktopFormula(math.Formula, math.Original, math.Display, _thought ? 13 : 16);
        if (formula.HasError) return null;
        if (math.Display) { formula.Tag = math; return formula; }
        var viewport = MathViewport(formula, "MarkdownInlineMathViewport");
        viewport.Tag = math;
        viewport.MaxWidth = 672;
        TextBlock.SetBaselineOffset(viewport, formula.Baseline);
        void Resize() => viewport.MaxWidth = Math.Max(1, (Bounds.Width > 0 ? Bounds.Width : 840) * .8);
        EventHandler<SizeChangedEventArgs> resize = (_, _) => Resize();
        viewport.AttachedToVisualTree += (_, _) => { SizeChanged += resize; Resize(); };
        viewport.DetachedFromVisualTree += (_, _) => SizeChanged -= resize;
        Resize();
        return viewport;
    }

    private ScrollViewer MathViewport(Control content, string name)
    {
        var viewport = new ScrollViewer
        {
            Name = name, Content = content, HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        HorizontalEdgeFade.Attach(viewport);
        HorizontalGestures.Track(viewport);
        return viewport;
    }
}
