using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Markdig.Syntax;

namespace AgoraDesktop;

// One presenter owns answer, Thought and Compact Markdown through streaming and settlement.
public sealed partial class MarkdownView : StackPanel
{
    private readonly MarkdownDocumentParser _parser = new();
    private const int BulkPublishCharacters = 24000;
    private const int BulkChunkCharacters = 12000;
    private const int BulkChunkBlocks = 32;
    private readonly bool _thought;
    private string _source = "";
    private bool _streaming;
    private bool _wrapCode = true;
    private int _codeSize = 14;
    private bool _inlineDollar;
    public void SetInlineDollarMath(bool enabled)
    {
        if (_inlineDollar == enabled) return;
        _inlineDollar = enabled; _blocks.Clear(); _revision++;
        HorizontalGestures.Invalidate();
        if (!_parsing) RenderCompletion = ParseLatestAsync();
    }
    internal void SetDisplayOptions(Agora.Execution.DesktopAppearanceOptions options)
    {
        if (_wrapCode == options.AutoWrapCodeBlocks && _codeSize == options.CodeBlockFontSizeSp &&
            _inlineDollar == options.ParseInlineDollarMath) return;
        _wrapCode = options.AutoWrapCodeBlocks;
        _codeSize = options.CodeBlockFontSizeSp;
        _inlineDollar = options.ParseInlineDollarMath;
        _blocks.Clear(); _revision++;
        HorizontalGestures.Invalidate();
        if (!_parsing) RenderCompletion = ParseLatestAsync();
    }
    private bool _parsing;
    private long _revision;
    private readonly List<(string Signature, Control Control, int Tail)> _blocks = new();
    private readonly MarkdownStreamFade _fade;
    internal MarkdownHorizontalGestures HorizontalGestures { get; }
    internal MarkdownSelection Selection { get; }
    public string Source => _source;
    public bool IsStreaming => _streaming;
    public event Action? Rendered;
    public Task RenderCompletion { get; private set; } = Task.CompletedTask;

    public MarkdownView(bool thought = false)
    {
        _thought = thought;
        _fade = new MarkdownStreamFade(this);
        Selection = new MarkdownSelection(this);
        HorizontalGestures = new MarkdownHorizontalGestures(this);
        AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is MainWindow window)
                SetDisplayOptions(window.MarkdownOptions);
        };
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        Classes.Add(thought ? "thoughtMarkdown" : "answerMarkdown");
    }

    public void Update(string source, bool streaming = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        Dispatcher.UIThread.VerifyAccess();
        bool changed = _source != source || _citationsChanged ||
            _withholdWrapper && _streaming && !streaming && StreamingPrefix(source) != source;
        bool append = source.StartsWith(_source, StringComparison.Ordinal);
        if (!append) _lastParseAt = 0;
        _citationsChanged = false;
        _source = source;
        _streaming = streaming;
        Selection.UpdateHitTesting();
        if (!changed)
        {
            // Settlement can race the final parse. Keep pending births until publication.
            if (!streaming && !_parsing)
            {
                RefreshHtmlCards();
                _fade.Settle();
            }
            return;
        }
        _fade.SourceChanged(streaming, append);
        _revision++;
        HorizontalGestures.Invalidate();
        if (!_parsing) RenderCompletion = ParseLatestAsync();
    }

    // A long answer keeps every earlier block unchanged; re-parsing it for every
    // delta only burns background CPU, so the tail follows a length-scaled cadence.
    private static int StreamingParseIntervalMs(int length) => length >= 48000 ? 300 : length >= 24000 ? 200 : length >= 8192 ? 120 : 0;
    private long _lastParseAt;
    private LinkReferenceDefinition[] _publishedDefinitions = [];

    private async Task ParseLatestAsync()
    {
        _parsing = true;
        try
        {
            while (true)
            {
                long revision = _revision;
                string source = _withholdWrapper && _streaming ? StreamingPrefix(_source) : _source;
                bool wrapCode = _wrapCode;
                int codeSize = _codeSize, citationRevision = _citationRevision;
                var media = Media;
                bool inlineDollar = _inlineDollar;
                int interval = _streaming ? StreamingParseIntervalMs(source.Length) : 0;
                if (interval > 0 && _lastParseAt != 0)
                {
                    long wait = interval - (Environment.TickCount64 - _lastParseAt);
                    if (wait > 0)
                    {
                        await Task.Delay((int)wait);
                        continue;
                    }
                }
                _lastParseAt = Environment.TickCount64;
                var (parsed, metadata) = await Task.Run(() =>
                    _parser.Parse(source, inlineDollar, wrapCode, citationRevision));
                // Publish valid prefixes during a fast stream. A branch change,
                // correction or rendering option change always supersedes them.
                if (revision != _revision && (!_streaming || !_source.StartsWith(source, StringComparison.Ordinal)
                    || wrapCode != _wrapCode || codeSize != _codeSize || citationRevision != _citationRevision
                    || !ReferenceEquals(media, Media) || inlineDollar != _inlineDollar)) continue;
                if (HorizontalGestures.Active)
                {
                    if (revision != _revision) continue;
                    await HorizontalGestures.WaitAsync();
                    if (revision != _revision || HorizontalGestures.Active) continue;
                }
                if (!await PublishAsync(parsed, source, revision, metadata)) continue;
                if (revision == _revision) return;
            }
        }
        finally { _parsing = false; }
    }

    private async Task<bool> PublishAsync((Block Block, string Signature)[] parsed, string source, long revision,
        LinkReferenceDefinition[] metadata)
    {
        _publishedDefinitions = metadata;
        PlanCitations(parsed.Select(p => p.Block), source);
        int ordinal = 0;
        int previousEnd = -1;
        // A large settled document builds thousands of controls. Attach it in
        // chunks across dispatcher turns so the cover spinner and input keep
        // breathing instead of one long UI-thread stall.
        bool bulk = source.Length >= BulkPublishCharacters;
        var previousBlocks = bulk ? new List<(string Signature, Control Control, int Tail)>(_blocks) : _blocks;
        var next = new List<(string Signature, Control Control, int Tail)>(parsed.Length);
        int applied = 0, pendingBlocks = 0, pendingCharacters = 0;
        double gap = _thought ? 5 : 8;
        for (int index = 0; index < parsed.Length; index++)
        {
            var (block, signature) = parsed[index];
            int newlines = VisibleBreaks(source, previousEnd + 1, block.Span.Start, metadata, index == 0);
            int tail = index == parsed.Length - 1 ? VisibleBreaks(source, block.Span.End + 1, source.Length, metadata, true) : 0;
            _imageOrdinals.Clear();
            int firstImage = ordinal;
            ordinal = PlanImages(block, ordinal);
            signature = $"{_citationRevision}:{newlines}:{(firstImage == ordinal ? -1 : firstImage)}:{signature}";
            Control control;
            if (index < previousBlocks.Count && previousBlocks[index].Signature == signature)
            {
                control = previousBlocks[index].Control;
                // Trailing newlines belong to the layout, not the content. Starting
                // the next paragraph must not remount the one that just finished.
                int difference = tail - previousBlocks[index].Tail;
                if (difference != 0) control.Margin += new Thickness(0, 0, 0, difference * gap);
            }
            else
            {
                if (index < previousBlocks.Count) CollectFormulaInlines(previousBlocks[index].Control);
                try { control = BlockControl(block, source); }
                finally { _reusableMath.Clear(); }
                control.Margin += new Thickness(0, (1 + newlines) * gap, 0, tail * gap);
                pendingBlocks++;
                pendingCharacters += Math.Max(1, block.Span.Length);
            }
            next.Add((signature, control, tail));
            previousEnd = Math.Max(previousEnd, block.Span.End);
            // Markdig can include the terminal newline in a list's span. WebUI counts
            // separators from the last visible character when sizing the next block.
            if (block is ListBlock)
                while (previousEnd >= block.Span.Start && previousEnd < source.Length &&
                    source[previousEnd] is '\r' or '\n') previousEnd--;
            if (bulk && pendingBlocks > 0 && index < parsed.Length - 1 &&
                (pendingBlocks >= BulkChunkBlocks || pendingCharacters >= BulkChunkCharacters))
            {
                ApplyPublishedRange(next, applied, next.Count);
                applied = next.Count;
                pendingBlocks = 0;
                pendingCharacters = 0;
                if (TopLevel.GetTopLevel(this) is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                    if (revision != _revision) return false;
                }
            }
        }
        ApplyPublishedRange(next, applied, next.Count);
        for (int index = Children.Count - 1; index >= next.Count; index--) Children.RemoveAt(index);
        _blocks.Clear(); _blocks.AddRange(next);
        var blocks = Selection.Rebuild();
        _fade.Publish(source, blocks);
        RefreshHtmlCards();
        Rendered?.Invoke();
        return true;
    }

    private void ApplyPublishedRange(List<(string Signature, Control Control, int Tail)> next, int from, int to)
    {
        for (int index = from; index < to; index++)
        {
            var control = next[index].Control;
            if (index < Children.Count && ReferenceEquals(Children[index], control)) continue;
            if (index < Children.Count) Children.RemoveAt(index);
            Children.Insert(index, control);
        }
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

    private Control BlockControl(Block block, string source)
    {
        switch (block)
        {
            case HeadingBlock heading:
                if (heading.IsSetext)
                {
                    // A delta ending just after a line-leading "=" or "-" inside
                    // unfinished display math is not a Markdown heading.
                    string raw = MarkdownDocumentParser.Slice(source, heading.Span.Start, heading.Span.End);
                    if (HasOpenDisplayMath(raw))
                        return PlainText(raw.Replace('\r', ' ').Replace('\n', ' '), heading.Span.Start);
                }
                if (ContainsImages(heading.Inline)) return MathParagraph(heading.Inline, source);
                var title = InlineText(heading.Inline, source);
                int level = Math.Clamp(heading.Level, 1, 6) - 1;
                title.Name = "MarkdownHeading";
                title.FontSize = (_thought ? new double[] { 18, 16, 15, 14, 13, 13 } : new double[] { 22, 19, 17, 16, 15, 15 })[level];
                title.LineHeight = (_thought ? new double[] { 25.3, 23.1, 22, 20.9, 20.9, 20.9 } : new double[] { 30.8, 27.5, 25.3, 24.2, 24.2, 24.2 })[level];
                title.FontWeight = level < 4 ? FontWeight.Bold : FontWeight.Medium;
                return title;
            case ParagraphBlock { Inline.FirstChild: Markdig.Syntax.Inlines.LinkInline { IsImage: false, NextSibling: null } link }
                when Media != null && Agora.Execution.MarkdownMedia.IsVideo(link.Url):
                return VideoCard(link.Url!);
            case ParagraphBlock or HtmlBlock when Media != null && block.Span.Start >= 0 &&
                block.Span.End < source.Length && Agora.Execution.MarkdownMedia.VideoBlock(
                    source[block.Span.Start..(block.Span.End + 1)]) is { } video:
                return VideoCard(video);
            case ParagraphBlock paragraph: return MathParagraph(paragraph.Inline, source);
            case CodeBlock code: return CodeControl(code);
            case ListBlock list: return ListControl(list, source);
            case QuoteBlock quote:
                var quoted = new Grid { ColumnDefinitions = new ColumnDefinitions("2,11,*"), Margin = new Thickness(3, 2, 0, 2) };
                var rule = new Border(); rule.Bind(BackgroundProperty, this.GetResourceObservable("OnSurface")); quoted.Children.Add(rule);
                var inside = ContainerControl(quote, source); inside.Margin = new Thickness(0, 4, 16, 4);
                Grid.SetColumn(inside, 2); quoted.Children.Add(inside); return quoted;
            case ThematicBreakBlock:
                var line = new Border { Height = 1 }; line.Bind(BackgroundProperty, this.GetResourceObservable("OutlineVariant")); return line;
            case Markdig.Extensions.Tables.Table table: return TableControl(table, source);
            case HtmlBlock html: return PlainText(html.Lines.ToString(), html.Span.Start);
            case ContainerBlock container: return ContainerControl(container, source);
            default: return PlainText(MarkdownDocumentParser.Slice(source, block.Span.Start, block.Span.End), block.Span.Start);
        }
    }

    private StackPanel ContainerControl(ContainerBlock container, string source)
    {
        var panel = new StackPanel { Spacing = _thought ? 5 : 8 };
        foreach (var child in container)
            if (!MarkdownDocumentParser.MetadataOnly(child, _publishedDefinitions)) panel.Children.Add(BlockControl(child, source));
        return panel;
    }

    private SearchableTextBlock PlainText(string text, int sourceStart = -1)
    {
        var body = new SearchableTextBlock { Text = text, FontSize = _thought ? 13 : 16,
            LineHeight = _thought ? 20.9 : 26.4, TextWrapping = TextWrapping.Wrap, Classes = { "body" } };
        if (sourceStart >= 0) body.SetSourcePositions(Enumerable.Range(sourceStart, text.Length).ToArray());
        return body;
    }
}
