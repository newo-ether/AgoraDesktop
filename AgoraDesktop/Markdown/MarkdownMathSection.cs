using System.Collections.Generic;
using System.Linq;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

// One giant paragraph can otherwise monopolize the UI turn despite block
// batching. Partition only after parsing, where a display equation already
// forces separate text controls. No extra paragraph break is introduced.
internal sealed class MarkdownMathSection : ParagraphBlock
{
    private const int DisplaysPerSection = 8;

    internal static IEnumerable<Block> ForPublication(Block block)
    {
        if (block is not ParagraphBlock { Inline: { } root } || block.Span.Length < 4096 ||
            !root.OfType<MarkdownMathInline>().Where(m => m.Display).Skip(DisplaysPerSection).Any() ||
            root.Descendants<LinkInline>().Any() || root.Descendants<HtmlInline>().Any())
        {
            yield return block;
            yield break;
        }

        // The private AST is still on the parse worker. Reparent whole nodes
        // so emphasis, inline code, delimiters and absolute offsets survive.
        int start = block.Span.Start, displays = 0;
        var group = new ContainerInline();
        while (root.FirstChild is { } item)
        {
            if (displays >= DisplaysPerSection && item is not LineBreakInline &&
                item.Span.Start > start && item.Span.Start <= block.Span.End)
            {
                yield return new MarkdownMathSection { Inline = group, Span = new SourceSpan(start, item.Span.Start - 1) };
                start = item.Span.Start;
                group = new ContainerInline();
                displays = 0;
            }
            item.Remove();
            group.AppendChild(item);
            if (item is MarkdownMathInline { Display: true }) displays++;
        }
        yield return new MarkdownMathSection { Inline = group, Span = new SourceSpan(start, block.Span.End) };
    }
}
