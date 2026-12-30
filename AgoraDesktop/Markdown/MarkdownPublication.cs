using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Markdig.Syntax;

namespace AgoraDesktop;

// The cache describes the controls already mounted, including partial batches.
// A superseded revision never needs to start over or move a formula twice.
internal sealed class MarkdownPublication(MarkdownView owner, MarkdownParagraph paragraph,
    MarkdownFormulaPresenter formulas, Func<Block, string, Control> render, double gap)
{
    private const int BulkPublishCharacters = 24000;
    private const int BulkChunkCharacters = 12000;
    private const int BulkChunkBlocks = 32;
    private readonly record struct Key(string Content, int CitationRevision, int Breaks, int FirstImage);
    private readonly record struct Entry(Key Key, Control Control, int Tail);
    private readonly List<Entry> _mounted = [];

    internal void Invalidate() => _mounted.Clear();

    internal async Task<bool> PublishAsync((Block Block, string Signature)[] parsed, LinkReferenceDefinition[] metadata,
        string source, int citationRevision, Func<bool> canPublish)
    {
        int ordinal = 0, previousEnd = -1, pendingBlocks = 0, pendingCharacters = 0;
        bool bulk = source.Length >= BulkPublishCharacters;
        for (int index = 0; index < parsed.Length; index++)
        {
            var (block, signature) = parsed[index];
            int newlines = VisibleBreaks(source, previousEnd + 1, block.Span.Start, metadata, index == 0);
            int tail = index == parsed.Length - 1 ? VisibleBreaks(source, block.Span.End + 1, source.Length, metadata, true) : 0;
            int firstImage = ordinal;
            ordinal = paragraph.PlanImages(block, ordinal);
            var key = new Key(signature, citationRevision, newlines, firstImage == ordinal ? -1 : firstImage);
            if (Mount(index, key, block, source, tail))
            {
                // An attachment callback can synchronously retire the view.
                if (_mounted.Count <= index) return false;
                pendingBlocks++;
                pendingCharacters += Math.Max(1, block.Span.Length);
            }
            previousEnd = Math.Max(previousEnd, block.Span.End);
            // Markdig may include the terminal newline in a list's span.
            if (block is ListBlock)
                while (previousEnd >= block.Span.Start && previousEnd < source.Length &&
                    source[previousEnd] is '\r' or '\n') previousEnd--;
            if (bulk && index < parsed.Length - 1 &&
                (pendingBlocks >= BulkChunkBlocks || pendingCharacters >= BulkChunkCharacters))
            {
                pendingBlocks = pendingCharacters = 0;
                if (TopLevel.GetTopLevel(owner) is not null)
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                if (!canPublish() || owner.HorizontalGestures.Active) return false;
            }
        }
        if (!canPublish()) return false;
        for (int index = owner.Children.Count - 1; index >= parsed.Length; index--) owner.Children.RemoveAt(index);
        if (_mounted.Count > parsed.Length) _mounted.RemoveRange(parsed.Length, _mounted.Count - parsed.Length);
        return true;
    }

    private bool Mount(int index, Key key, Block block, string source, int tail)
    {
        if (index < _mounted.Count && _mounted[index].Key == key)
        {
            var previous = _mounted[index];
            // Trailing newlines change the margin without replacing the content.
            if (tail != previous.Tail)
            {
                previous.Control.Margin += new Thickness(0, 0, 0, (tail - previous.Tail) * gap);
                _mounted[index] = previous with { Tail = tail };
            }
            return false;
        }
        if (index < _mounted.Count) formulas.CollectFormulaInlines(_mounted[index].Control);
        Control control;
        try { control = render(block, source); }
        finally { formulas.ClearReuse(); }
        control.Margin += new Thickness(0, (1 + key.Breaks) * gap, 0, tail * gap);
        var entry = new Entry(key, control, tail);
        if (index < _mounted.Count) _mounted[index] = entry;
        else _mounted.Add(entry);
        if (index < owner.Children.Count) owner.Children.RemoveAt(index);
        owner.Children.Insert(index, control);
        return true;
    }

    private static int VisibleBreaks(string source, int start, int end, LinkReferenceDefinition[] metadata, bool outer)
    {
        // Keep the original source and indices for copy/search. Only the separators
        // between visible blocks should contribute height around hidden definitions.
        if (metadata.Length > 0 && end > start)
        {
            int lo = 0, hi = metadata.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (metadata[mid].Span.Start < start) lo = mid + 1;
                else hi = mid;
            }
            if (lo < metadata.Length && metadata[lo].Span.Start < end)
            {
                if (outer) return 0;
                end = metadata[lo].Span.Start;
            }
        }
        int count = 0;
        for (int i = start; i < Math.Min(end, source.Length); i++)
            if (source[i] == '\n' || source[i] == '\r' && (i + 1 == source.Length || source[i + 1] != '\n')) count++;
        return count;
    }
}
