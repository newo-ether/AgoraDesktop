using System.IO;
using Avalonia.Media;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed record MarkdownMediaBinding(string Root, string Conversation, string Message,
    string Document, int Start, bool ReducedMotion, Func<int, string, CancellationToken, Task<string?>> Load,
    Func<MessageAttachment[], int, Task> Open, Func<string, CancellationToken, Task<bool>> OpenLocal,
    Func<string, CancellationToken, Task<string?>>? Poster = null)
{
    internal long Epoch { get; init; }
    internal string? Run { get; init; }
    internal string? Parent { get; init; }

    // Timeline chunks can share a gallery, but a reopened page or a replaced
    // run under the same message ID cannot inherit an old loader.
    internal bool SameDocument(MarkdownMediaBinding other) =>
        Root == other.Root && Conversation == other.Conversation && Message == other.Message &&
        Document == other.Document && Epoch == other.Epoch && Run == other.Run && Parent == other.Parent;
}

// Fixed before loading so a decoded image never moves the reading anchor.
// Dispose the decoded bitmap on detachment. Its immutable snapshot belongs to the runtime.
internal sealed class MarkdownImageSlot : Decorator
{
    private readonly MarkdownMediaBinding _media;
    private readonly string _destination, _label;
    private readonly int _ordinal;
    private readonly MaterialButton _button;
    private readonly Border _frame;
    private AttachmentPreviewImage _preview = null!;
    internal string? LoadedPath => _preview.LoadedPath;
    internal bool Failed => _preview.Failed;

    internal MarkdownImageSlot(MarkdownMediaBinding media, string destination, int ordinal, string label)
    {
        Name = "MarkdownImageSlot";
        _media = media; _destination = destination; _label = label; _ordinal = ordinal;
        HorizontalAlignment = HorizontalAlignment.Left;
        MaxWidth = 300;
        _frame = new Border { ClipToBounds = true, CornerRadius = new CornerRadius(16) };
        _frame.Bind(Border.BackgroundProperty, _frame.GetResourceObservable("SurfaceHighest"));
        _button = new MaterialButton
        {
            Name = "MarkdownImage", Padding = default, MinWidth = 0, MinHeight = 0,
            CornerRadius = new CornerRadius(16), HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            ClipToBounds = true, Content = _frame
        };
        Child = _button;
        _button.Click += async (_, e) =>
        {
            e.Handled = true;
            if (!this.IsAttachedToVisualTree() || !ReferenceEquals(this.FindAncestorOfType<MarkdownView>()?.Media, _media)) return;
            if (Failed) Start();
            else if (LoadedPath != null) await OpenAsync();
        };
        Start();
    }

    private void Start()
    {
        _button.Focusable = _button.IsHitTestVisible = false;
        AutomationProperties.SetName(_button, _label);
        var preview = _preview = new AttachmentPreviewImage("", _media.Root, false, _media.ReducedMotion, toolPreview: true,
            squareCrop: true, snapshot: token => _media.Load(_ordinal, _destination, token));
        _preview.Completed += success =>
        {
            if (!ReferenceEquals(preview, _preview)) return;
            AutomationProperties.SetName(_button, success ? _label : UiText.Get("Retry"));
            _button.Focusable = _button.IsHitTestVisible = true;
        };
        _frame.Child = _preview;
    }

    internal Task OpenAsync()
    {
        var view = this.FindAncestorOfType<MarkdownView>();
        if (view == null || !ReferenceEquals(view.Media, _media) || !this.IsAttachedToVisualTree()) return Task.CompletedTask;
        // A timeline can place several Markdown views in the same answer.
        var scope = view.Parent as Control ?? view;
        var slots = scope.GetVisualDescendants().OfType<MarkdownImageSlot>().Where(slot =>
            slot._media.SameDocument(_media) && slot.LoadedPath != null &&
            ReferenceEquals(slot.FindAncestorOfType<MarkdownView>()?.Media, slot._media)).ToArray();
        int selected = Array.IndexOf(slots, this);
        if (selected < 0) return Task.CompletedTask;
        return _media.Open(slots.Select(slot => new MessageAttachment(slot.LoadedPath!, slot._label, "image", false)).ToArray(), selected);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = Math.Min(300, availableSize.Width);
        var size = new Size(width, width);
        Child?.Measure(size);
        return size;
    }
}
