using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Controls;
using Avalonia.Threading;
using Markdig.Syntax;

namespace AgoraDesktop;

// One presenter owns answer, Thought and Compact Markdown through streaming and settlement.
public sealed class MarkdownView : StackPanel
{
    private readonly MarkdownDocumentParser _parser = new();
    private readonly MarkdownCitations _citations;
    private readonly MarkdownBlockRenderer _renderer;
    private readonly MarkdownParagraph _paragraph;
    private readonly MarkdownStreamCadence _cadence = new();
    private readonly MarkdownPublication _publication;
    private readonly MarkdownStreamFade _fade;
    private string _source = "";
    private bool _streaming;
    private bool _inlineDollar;
    private bool _renderInputsChanged;
    private bool _parsing;
    private long _revision;
    private long _generation;

    public void SetInlineDollarMath(bool enabled)
    {
        if (_inlineDollar == enabled) return;
        _inlineDollar = enabled;
        RefreshOptions();
    }

    internal void SetDisplayOptions(Agora.Execution.DesktopAppearanceOptions options)
    {
        if (_renderer.WrapCode == options.AutoWrapCodeBlocks && _renderer.CodeSize == options.CodeBlockFontSizeSp &&
            _inlineDollar == options.ParseInlineDollarMath) return;
        _renderer.WrapCode = options.AutoWrapCodeBlocks;
        _renderer.CodeSize = options.CodeBlockFontSizeSp;
        _inlineDollar = options.ParseInlineDollarMath;
        RefreshOptions();
    }

    private void RefreshOptions()
    {
        _publication.Invalidate();
        _cadence.Wake();
        _generation++;
        QueuePublication();
    }

    internal MarkdownHorizontalGestures HorizontalGestures { get; }
    internal MarkdownSelection Selection { get; }
    public string Source => _source;
    public bool IsStreaming => _streaming;
    public event Action? Rendered;
    public Task RenderCompletion { get; private set; } = Task.CompletedTask;

    public MarkdownView(bool thought = false)
    {
        _citations = new MarkdownCitations(this);
        var formulas = new MarkdownFormulaPresenter(this, thought);
        var inlines = new MarkdownInlines(thought, formulas, _citations, new MarkdownLinks(this));
        _paragraph = new MarkdownParagraph(this, thought, inlines.InlineText);
        _renderer = new MarkdownBlockRenderer(this, thought, _paragraph, inlines);
        _publication = new MarkdownPublication(this, _paragraph, formulas, _renderer.BlockControl, thought ? 5 : 8);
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

    internal MarkdownMediaBinding? Media { get; private set; }

    internal void SetMedia(MarkdownMediaBinding binding)
    {
        if (Media is { } current && current.Start == binding.Start && current.ReducedMotion == binding.ReducedMotion &&
            current.SameDocument(binding)) return;
        Media = binding;
        _fade.Settle();
        _publication.Invalidate();
        _renderInputsChanged = true;
    }

    public void Update(string source, bool streaming = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        Dispatcher.UIThread.VerifyAccess();
        bool changed = _source != source || _renderInputsChanged ||
            _citations.WithholdWrapper && _streaming && !streaming && MarkdownCitations.StreamingPrefix(source) != source;
        bool append = source.StartsWith(_source, StringComparison.Ordinal);
        _source = source;
        if (_streaming != streaming)
        {
            _streaming = streaming;
            Selection.UpdateHitTesting();
        }
        if (!streaming || !append || _renderInputsChanged) _cadence.Wake();
        if (!append || _renderInputsChanged) _generation++;
        _renderInputsChanged = false;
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
        QueuePublication();
    }

    private void QueuePublication()
    {
        _revision++;
        HorizontalGestures.Invalidate();
        if (!_parsing) RenderCompletion = ParseLatestAsync();
    }

    private async Task ParseLatestAsync()
    {
        _parsing = true;
        try
        {
            while (true)
            {
                long revision = _revision, generation = _generation;
                string source = _citations.WithholdWrapper && _streaming ? MarkdownCitations.StreamingPrefix(_source) : _source;
                bool wrapCode = _renderer.WrapCode;
                int codeSize = _renderer.CodeSize, citationRevision = _citations.Revision;
                var media = Media;
                bool inlineDollar = _inlineDollar;
                if (!await _cadence.TryBeginAsync(_streaming, source.Length)) continue;
                var (parsed, metadata) = await Task.Run(() =>
                    _parser.Parse(source, inlineDollar, wrapCode, citationRevision));
                // Publish valid prefixes during a fast stream. A branch change,
                // correction or rendering option change always supersedes them.
                bool CanPublish() => generation == _generation && wrapCode == _renderer.WrapCode && codeSize == _renderer.CodeSize &&
                    citationRevision == _citations.Revision && ReferenceEquals(media, Media) &&
                    inlineDollar == _inlineDollar && (revision == _revision ||
                        _streaming && _source.StartsWith(source, StringComparison.Ordinal));
                if (!CanPublish()) continue;
                if (HorizontalGestures.Active)
                {
                    if (revision != _revision) continue;
                    await HorizontalGestures.WaitAsync();
                    if (revision != _revision || HorizontalGestures.Active || !CanPublish()) continue;
                }
                _renderer.Definitions = metadata;
                _citations.PlanCitations(parsed.Select(p => p.Block), source);
                try
                {
                    if (!await _publication.PublishAsync(parsed, metadata, source, citationRevision, CanPublish)) continue;
                }
                finally
                {
                    _renderer.Definitions = [];
                    _paragraph.ClearImages();
                }
                _fade.Publish(source, Selection.Rebuild());
                RefreshHtmlCards();
                _cadence.Finish();
                if (revision == _revision) Rendered?.Invoke();
                if (revision == _revision) return;
            }
        }
        finally { _parsing = false; }
    }

    internal static string CodeCss(int size) => MarkdownBlockRenderer.CodeCss(size);
    internal Func<Uri, Task>? OpenExternal { get; init; }
    internal HtmlImageSet? HtmlImages { get; init; }
    internal void SetCitations(CitationRecord[] sources, int offset, Action<CitationRecord[]> click, bool withholdWrapper = false)
    {
        if (_citations.SetCitations(sources, offset, click, withholdWrapper)) _renderInputsChanged = true;
    }

    internal static IEnumerable<(int Start, int End, CitationRecord Source)> CitationRuns(
        IEnumerable<Block> blocks, string text, CitationRecord[] sources, int offset) =>
        MarkdownCitations.CitationRuns(blocks, text, sources, offset);

    internal bool AllowHtmlPreview { get; init; }
    private bool _htmlSearchActive;
    internal bool HtmlSearchActive
    {
        get => _htmlSearchActive;
        set
        {
            if (_htmlSearchActive == value) return;
            _htmlSearchActive = value;
            RefreshHtmlCards();
        }
    }

    internal event Action? HtmlChanged;
    private void RefreshHtmlCards() => HtmlChanged?.Invoke();
}
