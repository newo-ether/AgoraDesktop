using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;

namespace AgoraDesktop;

// A single MarkdownView parse loop calls this sequentially on background threads.
// Cache only the preceding document. A growing paragraph has a new end on every delta.
internal sealed class MarkdownDocumentParser
{
    private static readonly MarkdownPipeline Pipeline = CreatePipeline(false);
    private static readonly MarkdownPipeline DollarPipeline = CreatePipeline(true);

    private static MarkdownPipeline CreatePipeline(bool dollar)
    {
        var builder = new MarkdownPipelineBuilder().UsePreciseSourceLocation().UsePipeTables().UseEmphasisExtras().UseTaskLists();
        builder.InlineParsers.Add(new MarkdownUrlParser());
        builder.Extensions.Add(new MarkdownMathExtension(dollar));
        return builder.Build();
    }

    private Dictionary<(int Start, int End), string> _signatures = [];
    private (string? Label, string? Url, string? Title)[] _definitions = [];
    private string _source = "";
    private int _citationRevision = -1;
    private bool _wrapCode;
    private bool _inlineDollar;

    internal int CachedBlockCount => _signatures.Count;

    internal ((Block Block, string Signature)[] Blocks, LinkReferenceDefinition[] Metadata)
        Parse(string source, bool inlineDollar, bool wrapCode, int citationRevision)
    {
        var pipeline = inlineDollar ? DollarPipeline : Pipeline;
        var document = Markdown.Parse(source, pipeline);
        var metadata = document.OfType<LinkReferenceDefinitionGroup>()
            .SelectMany(group => group.OfType<LinkReferenceDefinition>()).OrderBy(d => d.Span.Start).ToArray();
        var definitions = metadata.Select(d => (d.Label, d.Url, d.Title)).ToArray();
        // A later definition can turn plain text in an unchanged earlier span into a link.
        bool reuse = source.StartsWith(_source, StringComparison.Ordinal) && _inlineDollar == inlineDollar &&
            _wrapCode == wrapCode && _citationRevision == citationRevision && definitions.SequenceEqual(_definitions);
        var next = new Dictionary<(int Start, int End), string>(document.Count);
        var blocks = document.Where(block => !MetadataOnly(block, metadata))
            .SelectMany(MarkdownMathSection.ForPublication).Select(block =>
        {
            // An unfinished fence may only span its opener. Include its body and never cache it.
            bool openFence = block is FencedCodeBlock { ClosingFencedCharCount: 0 };
            if (openFence && block == document[document.Count - 1])
                block.Span = new SourceSpan(block.Span.Start, source.Length - 1);
            var key = (block.Span.Start, block.Span.End);
            if (openFence || !reuse || !_signatures.TryGetValue(key, out var signature))
            {
                using var writer = new StringWriter();
                var renderer = new HtmlRenderer(writer);
                pipeline.Setup(renderer);
                renderer.Render(block);
                signature = $"{block.Span.Start}:{block.Span.End}:{Slice(source, block.Span.Start, block.Span.End)}:{writer}";
            }
            if (!openFence) next[key] = signature;
            return (block, signature);
        }).ToArray();

        _signatures = next;
        _source = source;
        _definitions = definitions;
        _inlineDollar = inlineDollar;
        _wrapCode = wrapCode;
        _citationRevision = citationRevision;
        return (blocks, metadata);
    }

    internal static bool MetadataOnly(Block block, LinkReferenceDefinition[] metadata)
    {
        if (block is LinkReferenceDefinitionGroup or LinkReferenceDefinition) return true;
        if (metadata.Length == 0 || block is not (QuoteBlock or ListBlock or ListItemBlock)) return false;
        if (block is ContainerBlock { Count: > 0 } container)
            return container.All(child => MetadataOnly(child, metadata));
        return metadata.Any(d => d.Span.Start >= block.Span.Start && d.Span.End <= block.Span.End);
    }

    internal static string Slice(string source, int start, int end) => start >= 0 && end >= start && start < source.Length
        ? source.Substring(start, Math.Min(end + 1, source.Length) - start) : "";
}
