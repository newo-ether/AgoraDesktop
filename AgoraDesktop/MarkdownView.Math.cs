using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private Control MathParagraph(ContainerInline? inline, string source)
    {
        if (inline is null || !inline.OfType<MarkdownMathInline>().Any(math => math.Display)) return InlineText(inline, source);
        var panel = new StackPanel { Spacing = _thought ? 5 : 8 };
        var pending = new List<Markdig.Syntax.Inlines.Inline>();
        foreach (var item in inline)
        {
            if (item is not MarkdownMathInline { Display: true } math) { pending.Add(item); continue; }
            Flush();
            var text = InlineText([math], source);
            text.Name = "MarkdownDisplayFormula";
            text.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
            text.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(new ScrollViewer { Name = "MarkdownMathViewport", Content = text,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        }
        Flush();
        return panel;
        void Flush()
        {
            if (pending.Count == 0) return;
            panel.Children.Add(InlineText(pending.ToArray(), source)); pending.Clear();
        }
    }

    private Control? FormulaControl(MarkdownMathInline math)
    {
        var formula = new DesktopFormula(math.Formula, math.Original, math.Display);
        if (formula.HasError) return null;
        if (math.Display) { formula.Tag = math; return formula; }
        var viewport = new ScrollViewer { Name = "MarkdownInlineMathViewport", Content = formula, Tag = math,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 672 };
        void Resize() => viewport.MaxWidth = Math.Max(1, (Bounds.Width > 0 ? Bounds.Width : 840) * .8);
        EventHandler<SizeChangedEventArgs> resize = (_, _) => Resize();
        viewport.AttachedToVisualTree += (_, _) => { SizeChanged += resize; Resize(); };
        viewport.DetachedFromVisualTree += (_, _) => SizeChanged -= resize;
        Resize();
        return viewport;
    }
}
