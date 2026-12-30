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

namespace AgoraDesktop;

// A Markdig node links to its entire syntax tree. Never retain it on a reused UI control.
internal readonly record struct FormulaReference(int Offset, string Original);

internal sealed class MarkdownFormulaPresenter(MarkdownView owner, bool thought)
{
    internal static bool HasOpenDisplayMath(string text)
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

    // Reuse already-shaped formulas while the surrounding paragraph grows.
    // Scope the lookup to the block being replaced, including nested bold/link spans.
    private readonly Dictionary<FormulaReference, (InlineCollection Owner, InlineUIContainer Inline)> _reusableMath = new();

    internal void CollectFormulaInlines(Control control)
    {
        if (control is SearchableTextBlock { Inlines: { } inlines }) Collect(inlines);
        else foreach (var child in control.GetLogicalChildren().OfType<Control>()) CollectFormulaInlines(child);

        void Collect(InlineCollection items)
        {
            foreach (var item in items)
                if (item is Span span) Collect(span.Inlines);
                else if (item is InlineUIContainer { Child: Control { Tag: FormulaReference key } } container)
                    _reusableMath[key] = (items, container);
        }
    }

    internal InlineUIContainer? FormulaInline(MarkdownMathInline math)
    {
        if (_reusableMath.Remove(new(math.Span.Start, math.Original), out var prior))
        {
            prior.Owner.Remove(prior.Inline);
            return prior.Inline;
        }
        var control = FormulaControl(math);
        return control is null ? null : new InlineUIContainer(control) { BaselineAlignment = BaselineAlignment.Baseline };
    }

    internal void ClearReuse() => _reusableMath.Clear();

    private Control? FormulaControl(MarkdownMathInline math)
    {
        var formula = new DesktopFormula(math.Formula, math.Original, math.Display, thought ? 13 : 16);
        if (formula.HasError) return null;
        Control control = math.Display ? formula : new InlineHost(owner, formula);
        control.Tag = new FormulaReference(math.Span.Start, math.Original);
        return control;
    }

    // Most inline math fits. Avoid constructing a full scroll template and its
    // gesture and fade subscriptions until the message is actually too narrow.
    private sealed class InlineHost : Decorator
    {
        private readonly MarkdownView _owner;
        private readonly DesktopFormula _formula;

        internal InlineHost(MarkdownView owner, DesktopFormula formula)
        {
            _owner = owner;
            _formula = formula;
            Child = formula;
            TextBlock.SetBaselineOffset(this, formula.Baseline);
            AttachedToVisualTree += (_, _) => { owner.SizeChanged += Resize; ResizeToOwner(); };
            DetachedFromVisualTree += (_, _) => owner.SizeChanged -= Resize;
            ResizeToOwner();
        }

        private void Resize(object? sender, SizeChangedEventArgs args) => ResizeToOwner();

        private void ResizeToOwner()
        {
            double limit = Math.Max(1, (_owner.Bounds.Width > 0 ? _owner.Bounds.Width : 840) * .8);
            if (Child is not ScrollViewer viewport)
            {
                if (_formula.NaturalWidth <= limit) return;
                Child = null;
                Child = viewport = Viewport(_owner, _formula, "MarkdownInlineMathViewport");
            }
            viewport.MaxWidth = limit;
        }
    }

    // A display equation must fit its actual container, including nested
    // lists or quotes. Promote only on overflow and keep the same text node
    // for selection, search and horizontal scrolling across later resizes.
    internal sealed class DisplayHost : Decorator
    {
        private readonly MarkdownView _owner;

        internal DisplayHost(MarkdownView owner, SearchableTextBlock text)
        {
            _owner = owner;
            Child = text;
            HorizontalAlignment = HorizontalAlignment.Left;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (Child is SearchableTextBlock text)
            {
                text.Measure(Size.Infinity);
                if (text.DesiredSize.Width <= availableSize.Width) return text.DesiredSize;
                Child = null;
                Child = Viewport(_owner, text, "MarkdownMathViewport");
            }
            return base.MeasureOverride(availableSize);
        }
    }

    private static ScrollViewer Viewport(MarkdownView owner, Control content, string name)
    {
        var viewport = new ScrollViewer
        {
            Name = name, Content = content, HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        HorizontalEdgeFade.Attach(viewport);
        owner.HorizontalGestures.Track(viewport);
        return viewport;
    }
}
