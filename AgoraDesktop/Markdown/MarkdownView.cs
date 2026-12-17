using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;

namespace AgoraDesktop;

// One presenter owns answer, Thought and Compact Markdown through streaming and settlement.
public sealed partial class MarkdownView : StackPanel
{
    private static readonly MarkdownPipeline Pipeline = CreatePipeline(false);
    private static readonly MarkdownPipeline DollarPipeline = CreatePipeline(true);
    private static MarkdownPipeline CreatePipeline(bool dollar)
    {
        var builder = new MarkdownPipelineBuilder().UsePreciseSourceLocation().UsePipeTables().UseEmphasisExtras().UseAutoLinks().UseTaskLists();
        builder.Extensions.Add(new MarkdownMathExtension(dollar));
        return builder.Build();
    }
    private readonly bool _thought;
    private string _source = "";
    private bool _streaming;
    private bool _wrapCode = true;
    private bool _inlineDollar;
    public void SetInlineDollarMath(bool enabled)
    {
        if (_inlineDollar == enabled) return;
        _inlineDollar = enabled; _blocks.Clear(); _revision++;
        if (!_parsing) RenderCompletion = ParseLatestAsync();
    }
    public void SetCodeWrapping(bool wrap)
    {
        if (_wrapCode == wrap) return;
        _wrapCode = wrap; _blocks.Clear(); _revision++;
        if (!_parsing) RenderCompletion = ParseLatestAsync();
    }
    private bool _parsing;
    private long _revision;
    private readonly List<(string Signature, Control Control, int Tail)> _blocks = new();
    private readonly List<SelectableTextBlock> _text = new();
    public string Source => _source;
    public bool IsStreaming => _streaming;
    public event Action? Rendered;
    public Task RenderCompletion { get; private set; } = Task.CompletedTask;

    public MarkdownView(bool thought = false)
    {
        _thought = thought;
        _fadeClock = new FrameTimer(this, PaintStream);
        DetachedFromVisualTree += (_, _) => _fadeClock.Stop();
        AttachedToVisualTree += (_, _) =>
        {
            if (_fading.Count > 0) _fadeClock.Start();
            if ((TopLevel.GetTopLevel(this) as MainWindow) is { } window)
            { SetCodeWrapping(window.FindCodeWrapping()); SetInlineDollarMath(window.FindInlineDollarMath()); }
        };
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        Classes.Add(thought ? "thoughtMarkdown" : "answerMarkdown");
    }

    public void Update(string source, bool streaming = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        Dispatcher.UIThread.VerifyAccess();
        bool changed = _source != source || _citationsChanged;
        _citationsChanged = false;
        _source = source;
        _streaming = streaming;
        foreach (var text in _text) text.IsHitTestVisible = !streaming;
        if (!changed)
        {
            // Settlement may arrive before the final streaming parse publishes.
            // Existing masks keep their own timestamps for the rest of the fade.
            if (!streaming && !_parsing) _births = [];
            return;
        }
        _pendingStream = streaming;
        _revision++;
        if (!_parsing) RenderCompletion = ParseLatestAsync();
    }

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
                var pipeline = _inlineDollar ? DollarPipeline : Pipeline;
                var parsed = await Task.Run(() =>
                {
                    var document = Markdown.Parse(source, pipeline);
                    return document.Where(block => block is not LinkReferenceDefinitionGroup).Select(block =>
                    {
                        using var writer = new StringWriter();
                        var renderer = new HtmlRenderer(writer);
                        pipeline.Setup(renderer);
                        renderer.Render(block);
                        return (Block: block, Signature: $"{block.Span.Start}:{block.Span.End}:{Slice(source, block.Span.Start, block.Span.End)}:{writer}");
                    }).ToArray();
                });
                // Publish valid prefixes during a fast stream. A branch change,
                // correction or rendering option change always supersedes them.
                if (revision != _revision && (!_streaming || !_source.StartsWith(source, StringComparison.Ordinal)
                    || wrapCode != _wrapCode || pipeline != (_inlineDollar ? DollarPipeline : Pipeline))) continue;
                Publish(parsed, source);
                if (revision == _revision) return;
            }
        }
        finally { _parsing = false; }
    }

    private void Publish((Block Block, string Signature)[] parsed, string source)
    {
        PlanCitations(parsed.Select(p => p.Block), source);
        int previousEnd = -1;
        var next = new List<(string Signature, Control Control, int Tail)>();
        for (int index = 0; index < parsed.Length; index++)
        {
            var (block, signature) = parsed[index];
            int newlines = CountBreaks(source, previousEnd + 1, block.Span.Start);
            int tail = index == parsed.Length - 1 ? CountBreaks(source, block.Span.End + 1, source.Length) : 0;
            double gap = _thought ? 5 : 8;
            signature = $"{_citationRevision}:{newlines}:{signature}";
            Control control;
            if (index < _blocks.Count && _blocks[index].Signature == signature)
            {
                control = _blocks[index].Control;
                // Trailing newlines belong to the layout, not the content. Starting
                // the next paragraph must not remount the one that just finished.
                int difference = tail - _blocks[index].Tail;
                if (difference != 0) control.Margin += new Thickness(0, 0, 0, difference * gap);
            }
            else
            {
                if (index < _blocks.Count) CollectFormulaInlines(_blocks[index].Control);
                try { control = BlockControl(block, source); }
                finally { _reusableMath.Clear(); }
                control.Margin += new Thickness(0, (1 + newlines) * gap, 0, tail * gap);
            }
            next.Add((signature, control, tail));
            previousEnd = Math.Max(previousEnd, block.Span.End);
            // Markdig can include the terminal newline in a list's span. WebUI counts
            // separators from the last visible character when sizing the next block.
            if (block is ListBlock)
                while (previousEnd >= block.Span.Start && previousEnd < source.Length &&
                    source[previousEnd] is '\r' or '\n') previousEnd--;
        }
        for (int index = Children.Count - 1; index >= 0; index--)
            if (index >= next.Count || !ReferenceEquals(Children[index], next[index].Control)) Children.RemoveAt(index);
        for (int index = 0; index < next.Count; index++)
            if (index >= Children.Count || !ReferenceEquals(Children[index], next[index].Control)) Children.Insert(index, next[index].Control);
        _blocks.Clear(); _blocks.AddRange(next);
        _text.Clear();
        CollectText(this);
        foreach (var text in _text) text.IsHitTestVisible = !_streaming;
        UpdateStream(source);
        Rendered?.Invoke();
    }

    private static int CountBreaks(string text, int start, int end)
    {
        int count = 0;
        for (int i = start; i < Math.Min(end, text.Length); i++)
            if (text[i] == '\n' || text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')) count++;
        return count;
    }

    private void CollectText(Control control)
    {
        if (control is SelectableTextBlock text) _text.Add(text);
        foreach (var child in Avalonia.LogicalTree.LogicalExtensions.GetLogicalChildren(control).OfType<Control>()) CollectText(child);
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
                    string raw = Slice(source, heading.Span.Start, heading.Span.End);
                    if (HasOpenDisplayMath(raw))
                        return PlainText(raw.Replace('\r', ' ').Replace('\n', ' '), heading.Span.Start);
                }
                var title = InlineText(heading.Inline, source);
                int level = Math.Clamp(heading.Level, 1, 6) - 1;
                title.Name = "MarkdownHeading";
                title.FontSize = (_thought ? new double[] { 18, 16, 15, 14, 13, 13 } : new double[] { 22, 19, 17, 16, 15, 15 })[level];
                title.LineHeight = (_thought ? new double[] { 25.3, 23.1, 22, 20.9, 20.9, 20.9 } : new double[] { 30.8, 27.5, 25.3, 24.2, 24.2, 24.2 })[level];
                title.FontWeight = level < 4 ? FontWeight.Bold : FontWeight.Medium;
                return title;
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
            default: return PlainText(Slice(source, block.Span.Start, block.Span.End), block.Span.Start);
        }
    }

    private StackPanel ContainerControl(ContainerBlock container, string source)
    {
        var panel = new StackPanel { Spacing = _thought ? 5 : 8 };
        foreach (var child in container) panel.Children.Add(BlockControl(child, source));
        return panel;
    }

    private WebSearchText PlainText(string text, int sourceStart = -1)
    {
        var body = new WebSearchText { Text = text, FontSize = _thought ? 13 : 16,
            LineHeight = _thought ? 20.9 : 26.4, TextWrapping = TextWrapping.Wrap, Classes = { "body" } };
        if (sourceStart >= 0) body.SetSourcePositions(Enumerable.Range(sourceStart, text.Length).ToArray());
        return body;
    }

    private static string Slice(string source, int start, int end) => start >= 0 && end >= start && start < source.Length
        ? source.Substring(start, Math.Min(end + 1, source.Length) - start) : "";
}
