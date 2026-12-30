using System.Collections.Generic;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

// Splits a paragraph at block media and display math while preserving inline ancestry.
internal sealed class MarkdownParagraph(MarkdownView owner, bool thought, MarkdownParagraph.InlineBuilder renderText)
{
    internal delegate SearchableTextBlock InlineBuilder(IEnumerable<Inline>? inline, string source, bool restoreParents = false);

    internal Control Render(ContainerInline? inline, string source)
    {
        bool images = ContainsImages(inline);
        if (inline is null || !images && !inline.OfType<MarkdownMathInline>().Any(math => math.Display)) return renderText(inline, source);
        double gap = thought ? 5 : 8;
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
                if (item is LineBreakInline && pending.Count == 0 && panel.Children.LastOrDefault() is MarkdownFormulaPresenter.DisplayHost previous)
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
            var text = renderText([math], source);
            text.Name = "MarkdownDisplayFormula";
            text.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
            text.HorizontalAlignment = HorizontalAlignment.Left;
            var viewport = new MarkdownFormulaPresenter.DisplayHost(owner, text);
            viewport.Margin = new Thickness(0, before, 0, 2 * gap);
            panel.Children.Add(viewport);
        }
        Flush();
        return panel;
        void Flush()
        {
            if (pending.Count == 0) return;
            if (!images || pending.Any(item => item is not LiteralInline literal || !string.IsNullOrWhiteSpace(literal.Content.ToString())))
                panel.Children.Add(renderText(pending.ToArray(), source, images));
            pending.Clear();
        }
    }

    private readonly Dictionary<LinkInline, int> _imageOrdinals = new();

    internal void ClearImages() => _imageOrdinals.Clear();

    internal int PlanImages(Block block, int ordinal)
    {
        _imageOrdinals.Clear();
        if (owner.Media == null) return ordinal;
        foreach (var leaf in block is LeafBlock single ? [single] : block.Descendants<LeafBlock>())
        {
            if (leaf.Inline == null) continue;
            foreach (var item in leaf.Inline.Descendants<LinkInline>())
            {
                var link = item.GetDynamicUrl?.Invoke() ?? item.Url;
                if (item.IsImage && MarkdownMedia.IsVideo(link))
                {
                    _imageOrdinals[item] = -1;
                    continue;
                }
                if (!item.IsImage || !MarkdownMedia.IsImage(link)) continue;
                _imageOrdinals[item] = ordinal++;
            }
        }
        return ordinal;
    }

    private static IEnumerable<Inline> Leaves(ContainerInline node)
    {
        foreach (var item in node)
        {
            if (item is ContainerInline child && item is not LinkInline { IsImage: true })
            {
                foreach (var leaf in Leaves(child)) yield return leaf;
            }
            else yield return item;
        }
    }

    internal bool ContainsImages(ContainerInline? inline) =>
        inline != null && _imageOrdinals.Count > 0 && inline.Descendants<LinkInline>().Any(_imageOrdinals.ContainsKey);

    private Control ImageBlock(LinkInline item)
    {
        var media = owner.Media!;
        var destination = (item.GetDynamicUrl?.Invoke() ?? item.Url)!;
        int ordinal = _imageOrdinals[item];
        if (ordinal < 0) return VideoCard(destination);
        var name = string.Concat(item.Descendants<LiteralInline>().Select(alt => alt.Content.ToString()));
        return new MarkdownImageSlot(media, destination, ordinal, name.Length > 0 ? name : UiText.Get("Attachments"));
    }

    internal Control VideoCard(string link) => new MarkdownVideoCard(owner, owner.Media!, link);
}
