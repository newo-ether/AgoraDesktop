using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// composer.js AttachmentTile retains one decoder, loading delay and 200ms layer crossfade per occurrence.
internal sealed class WebComposerAttachmentTile : Grid
{
    private readonly Grid _layers = new() { Width = 64, Height = 64 };
    private readonly TextBlock _caption = new() { Name = "ComposerAttachmentName", FontSize = 11, LineHeight = 15, FontWeight = FontWeight.Medium,
        TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 2, 0, 0), IsVisible = false };
    private readonly Button _preview, _remove;
    private readonly string _root;
    private readonly bool _reduced;
    private readonly Action _retry, _open;
    private readonly FrameTimer _clock;
    private readonly DispatcherTimer _delay;
    private readonly List<(Control Layer, double From, double Target)> _motion = new();
    private static readonly SplineEasing Ease = MotionClock.Standard;
    private DraftAttachment? _item;
    private WebAttachmentImage? _decoder;
    private Control? _current;
    private string? _decodePath, _key;
    private long _started;
    private bool _busy, _loading, _attached, _editable, _retryable;
    public string Presentation { get; private set; } = "initial";
    public bool IsTransitioning => _clock.IsEnabled;
    public bool LoadingVisible => _loading && _busy;

    public WebComposerAttachmentTile(string id, string root, bool reduced, Action open, Action retry, Action remove)
    {
        Name = "ComposerAttachmentTile"; Tag = id; Width = 64;
        RowDefinitions = new RowDefinitions("64,Auto");
        _root = root; _reduced = reduced; _open = open; _retry = retry;
        var visual = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = _layers, IsHitTestVisible = false };
        visual.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceVariant"));
        Children.Add(visual);
        _preview = new Button { Name = "PreviewComposerAttachment", Tag = id, Width = 64, Height = 64,
            CornerRadius = new CornerRadius(8), Classes = { "preview", "attachmentThumbnail" } };
        _preview.Click += (_, _) => { if (_retryable) _retry(); else _open(); };
        Children.Add(_preview);
        Grid.SetRow(_caption, 1); Children.Add(_caption);
        _caption.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        _remove = new Button { Name = "RemoveComposerAttachment", Tag = id, Width = 18, Height = 18, CornerRadius = new CornerRadius(9),
            Classes = { "preview" }, Background = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0)), Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -5, -5, 0),
            Content = new WebIcon { Data = StreamGeometry.Parse("M18.3 5.71 C17.91 5.32 17.28 5.32 16.89 5.71 L12 10.59 L7.11 5.7 C6.72 5.31 6.09 5.31 5.7 5.7 C5.31 6.09 5.31 6.72 5.7 7.11 L10.59 12 L5.7 16.89 C5.31 17.28 5.31 17.91 5.7 18.3 C6.09 18.69 6.72 18.69 7.11 18.3 L12 13.41 L16.89 18.3 C17.28 18.69 17.91 18.69 18.3 18.3 C18.69 17.91 18.69 17.28 18.3 16.89 L13.41 12 L18.3 7.11 C18.68 6.73 18.68 6.09 18.3 5.71 z"), Width = 10, Height = 10 } };
        _remove.Click += (_, _) => remove();
        ToolTip.SetTip(_remove, "Remove"); Children.Add(_remove);
        _clock = new FrameTimer(this, Advance);
        _delay = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Render, (sender, _) =>
        {
            if (sender is DispatcherTimer timer) timer.Stop();
            _loading = true; Present();
        });
        AttachedToVisualTree += (_, _) => { _attached = true; _busy = false; _key = null; Present(); };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false; _delay.Stop(); _clock.Stop(); _busy = false; _loading = false;
        };
    }

    public void Update(DraftAttachment item, bool editable)
    {
        _item = item; _editable = editable;
        _caption.Text = item.FileName; _caption.IsVisible = item.Type is "file" or "pdf";
        _remove.IsEnabled = editable; AutomationProperties.SetName(_remove, "Remove " + item.FileName);
        string? source = item.State is "ready" or "selecting" && item.Type != "file" ? item.Path : null;
        if (source != _decodePath)
        {
            _decodePath = source;
            if (_decoder is { } previous && !ReferenceEquals(previous, _current)) _layers.Children.Remove(previous);
            _decoder = null;
            if (source is not null)
            {
                var decoder = new WebAttachmentImage(source, _root, false, _reduced, managedPresentation: true) { Opacity = 0, IsHitTestVisible = false };
                _decoder = decoder;
                decoder.Completed += _ => { if (ReferenceEquals(_decoder, decoder) && _attached) Present(); };
                _layers.Children.Add(decoder);
            }
        }
        Present();
    }

    private void Present()
    {
        if (_item is not { } item) return;
        string state = item.State == "processing" ? "import-loading" : item.State == "failed" ? "import-failed" :
            item.Type == "file" ? "file" : item.Type == "pdf" ? "pdf" : _decoder?.Failed == true ? "media-error" : _decoder?.IsImageLoaded == true ? "media-success" : "media-loading";
        bool busy = state is "import-loading" or "media-loading";
        if (!busy) { _delay.Stop(); _loading = false; }
        else if (!_busy && _attached) { _loading = false; _delay.Start(); }
        _busy = busy;
        _retryable = state is "import-failed" or "media-error";
        _preview.IsEnabled = _retryable ? _editable : state is "media-success" or "pdf" || state == "file" && item.Text is not null;
        ToolTip.SetTip(_preview, _retryable ? "Retry" : item.FileName);
        AutomationProperties.SetName(_preview, _retryable ? "Retry " + item.FileName : item.FileName);
        Presentation = state;
        string key = state + ":" + _loading + ":" + _decodePath + ":" + item.FileName + ":" + item.Type;
        if (_key == key) return;
        _key = key;
        Control layer;
        if (state == "media-success") layer = _decoder!;
        else
        {
            var body = new Grid();
            if (state is "import-loading" or "import-failed" or "file" or "pdf")
            {
                string label = Path.GetExtension(item.FileName).TrimStart('.').ToUpperInvariant();
                if (label.Length == 0) label = "IMAGE";
                if (label.Length > 4) label = label[..4];
                var placeholder = new Border { Opacity = item.Type == "pdf" ? .15 : .4 };
                if (item.Type == "pdf") placeholder.Background = new SolidColorBrush(Color.Parse("#e53935"));
                else placeholder.Bind(BackgroundProperty, this.GetResourceObservable("PrimaryContainer"));
                body.Children.Add(placeholder);
                var text = new TextBlock { Text = label, MaxWidth = 56, FontSize = 12, LineHeight = 16, FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                if (item.Type == "pdf") text.Foreground = new SolidColorBrush(Color.Parse("#e53935"));
                else text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary")); body.Children.Add(text);
            }
            if (_retryable)
            {
                body.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(64, 0, 0, 0)) });
                body.Children.Add(new WebIcon { Name = "ComposerAttachmentError", Data = StreamGeometry.Parse("M21 5 V11.59 L18.71 9.29 C18.32 8.9 17.68 8.9 17.29 9.29 L14 12.59 L10.71 9.3 C10.32 8.91 9.69 8.91 9.3 9.3 L6 12.59 L3 9.58 L3 5 C3 3.9 3.9 3 5 3 H19 C20.1 3 21 3.9 21 5 z M18 11.42 L21 14.43 L21 19 C21 20.1 20.1 21 19 21 L5 21 C3.9 21 3 20.1 3 19 V12.42 L5.29 14.71 C5.68 15.1 6.31 15.1 6.7 14.71 L10 11.41 L13.29 14.7 C13.68 15.09 14.31 15.09 14.7 14.7 L18 11.42 z"),
                    Width = 28, Height = 28, Foreground = new SolidColorBrush(Color.Parse("#b0b0b0")),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }
            else if (busy && (_loading || item.Type != "image"))
            {
                if (state == "import-loading") body.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(102, 0, 0, 0)) });
                var progress = new WebCircularProgress(24, 3, _reduced) { Name = "ComposerAttachmentProgress",
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                progress.Bind(WebCircularProgress.ForegroundProperty, this.GetResourceObservable("Primary")); body.Children.Add(progress);
            }
            layer = body;
        }
        Crossfade(layer);
    }

    private void Crossfade(Control layer)
    {
        Advance();
        if (!_layers.Children.Contains(layer)) { layer.Opacity = 0; _layers.Children.Add(layer); }
        _current = layer; _motion.Clear();
        foreach (Control child in _layers.Children) _motion.Add((child, child.Opacity, ReferenceEquals(child, layer) ? 1 : 0));
        _started = Stopwatch.GetTimestamp();
        if (_attached) _clock.Start();
    }

    private void Advance()
    {
        if (_motion.Count == 0) return;
        double elapsed = Math.Clamp(Stopwatch.GetElapsedTime(_started).TotalMilliseconds / 200, 0, 1);
        double progress = Ease.Ease(elapsed);
        foreach (var (layer, from, target) in _motion) layer.Opacity = from + (target - from) * progress;
        if (elapsed < 1) return;
        _clock.Stop();
        foreach (var (layer, _, target) in _motion)
            if (target == 0 && !ReferenceEquals(layer, _decoder)) _layers.Children.Remove(layer);
        _motion.Clear();
    }
}
