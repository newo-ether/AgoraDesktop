using System.Collections.Generic;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Platform.Storage;
using System.IO;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using System;
using System.Linq;
using Avalonia;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _composerExpanded;
    private FrameTimer? _composerMotion;
    private bool _composerOpening;
    private bool _composerClosing;
    private double _collapsedHeight;

    private void InitializeComposer()
    {
        _loopBackdrop.Attach(LoopGlyph, StopLoopGlyph, LoopStop);
        _runtime.LoopChanged += _loopBackdrop.LoopChanged;
        _runtime.AutomationFailed += _loopBackdrop.ShowAutomationFailure;
        Closed += (_, _) =>
        {
            _runtime.LoopChanged -= _loopBackdrop.LoopChanged;
            _runtime.AutomationFailed -= _loopBackdrop.ShowAutomationFailure;
            _loopBackdrop.Close();
        };
        ComposerHost.SizeChanged += (_, _) => PositionComposerLayers();
        ComposerAttachmentScroll.SizeChanged += (_, _) => PositionComposerLayers();
        QueueHost.SizeChanged += (_, _) => PositionComposerLayers();
        LoopRise.SizeChanged += (_, _) => PositionComposerLayers();
        Chat.SizeChanged += (_, _) => PositionComposerLayers();
        DraftInput.AddHandler(KeyDownEvent, ComposerKeyDown, RoutingStrategies.Tunnel);
        DraftInput.AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Enter) _enterDown = false; }, RoutingStrategies.Tunnel, true);
        DraftInput.LostFocus += (_, _) => _enterDown = false;
        Closed += (_, _) => _composerMotion?.Stop();
        PositionComposerLayers();
    }

    private void ExpandComposerClick(object? sender, RoutedEventArgs e) => SetComposerExpanded(true);
    private void CollapseComposerClick(object? sender, RoutedEventArgs e) => SetComposerExpanded(false);

    private bool _enterDown;
    private void ComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            bool repeat = _enterDown;
            _enterDown = true;
            if (e.KeyModifiers != KeyModifiers.None ||
                DraftInput.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>()
                    .Any(p => !string.IsNullOrEmpty(p.PreeditText))) return;
            e.Handled = true;
            if (!repeat && SendButton.IsEnabled && !ComposerLocked && !ShouldStop)
                SendOrStop(DraftInput, e);
            return;
        }
        if (e.Key == Key.Escape && _composerExpanded)
        {
            SetComposerExpanded(false);
            e.Handled = true;
        }
    }

    private void SetComposerExpanded(bool expanded)
    {
        if (_composerExpanded == expanded || _composerOpening) return;
        _composerMotion?.Stop();
        double fromHeight = DraftInput.Bounds.Height;
        _composerClosing = !expanded && !ReducedMotion;
        ComposerTravel.SetExpanded(expanded || _composerClosing);
        DraftInput.Height = double.NaN;
        _composerExpanded = expanded;
        ComposerHost.VerticalAlignment = expanded ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
        ComposerHost.Margin = expanded ? new Thickness(0, 68, 0, 0) : default;
        ComposerHost.Padding = new Thickness(8, expanded ? 8 : 12, 8, 8);
        ComposerBackdrop.IsVisible = expanded;
        ComposerLayout.RowDefinitions = new RowDefinitions(expanded ? "Auto,Auto,*,Auto" : "Auto,Auto,Auto,Auto");
        ComposerField.RowDefinitions = new RowDefinitions(expanded ? "Auto,*" : "Auto,Auto");
        DraftInput.MaxHeight = expanded ? double.PositiveInfinity : 162;
        double toHeight = 0;
        if (_composerClosing)
        {
            DraftInput.Measure(new Size(Math.Max(1, DraftInput.Bounds.Width), double.PositiveInfinity));
            toHeight = DraftInput.DesiredSize.Height;
            DraftInput.MaxHeight = double.PositiveInfinity;
            DraftInput.Height = fromHeight;
        }
        ExpandComposer.IsVisible = !expanded;
        ExpandComposer.Opacity = 0;
        CollapseComposer.IsVisible = true;
        ExpandComposer.IsHitTestVisible = !expanded;
        CollapseComposer.IsHitTestVisible = expanded;
        double headerFrom = ComposerHeaderSpacer.Height;
        double collapseFrom = CollapseComposer.Opacity;
        ComposerHeaderSpacer.Height = expanded ? 44 : headerFrom;
        if (ReducedMotion)
        {
            ComposerOuterSpacer.Height = 0;
            ComposerHeaderSpacer.Height = expanded ? 44 : 0;
            ExpandComposer.Opacity = expanded ? 0 : 1;
            CollapseComposer.Opacity = expanded ? 1 : 0;
            CollapseComposer.IsVisible = expanded;
            PositionComposerLayers();
            DraftInput.Focus();
            return;
        }

        _composerOpening = expanded;
        ComposerOuterSpacer.Height = expanded ? 44 : 0;
        long started = Stopwatch.GetTimestamp();
        var expansion = MotionClock.Bezier(.15, .5, .25, 1);
        var fading = MotionClock.Standard;
        _composerMotion = new FrameTimer(this, () =>
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            double fade = fading.Ease(Math.Min(1, elapsed / 250));
            if (expanded) { ComposerOuterSpacer.Height = 44 * (1 - expansion.Ease(Math.Min(1, elapsed / 400))); PositionComposerLayers(); }
            else
            {
                double shrink = fading.Ease(Math.Min(1, elapsed / 400));
                DraftInput.Height = fromHeight + (toHeight - fromHeight) * shrink;
                ComposerHeaderSpacer.Height = headerFrom * (1 - shrink);
                ExpandComposer.Opacity = fade;
            }
            CollapseComposer.Opacity = collapseFrom + ((expanded ? 1 : 0) - collapseFrom) * fade;
            if (elapsed < 400) return;
            if (!expanded)
            {
                _composerClosing = false;
                DraftInput.Height = double.NaN;
                DraftInput.MaxHeight = 162;
                ComposerTravel.SetExpanded(false);
            }
            _composerMotion?.Stop();
            _composerOpening = false;
            ComposerOuterSpacer.Height = 0;
            ComposerHeaderSpacer.Height = expanded ? 44 : 0;
            CollapseComposer.IsVisible = expanded;
            PositionComposerLayers();
        });
        _composerMotion.Start();
        PositionComposerLayers();
        DraftInput.Focus();
    }

    private void PositionComposerLayers()
    {
        if (ComposerHost is null || MessageColumn is null) return;
        bool expanded = _composerExpanded;
        double top = TopBar.Bounds.Bottom > 0 ? TopBar.Bounds.Bottom + 8 : 68;
        if (expanded)
        {
            ComposerHost.Margin = new Thickness(0, top, 0, 0);
            double rows = ComposerHost.Padding.Top + ComposerHost.Padding.Bottom + ComposerCard.Padding.Top + ComposerCard.Padding.Bottom +
                ComposerHeaderSpacer.Height + ComposerOuterSpacer.Height + QueueHost.Bounds.Height +
                (LoopRise.IsVisible ? LoopRise.Bounds.Height : 0) +
                (ComposerAttachmentScroll.IsVisible ? ComposerAttachmentScroll.Bounds.Height : 0) +
                VoiceComposerHost.Margin.Top + VoiceComposerHost.Margin.Bottom + Math.Max(48, VoiceComposerHost.Bounds.Height);
            DraftInput.MaxHeight = Math.Max(DraftInput.MinHeight, Chat.Bounds.Height - top - rows);
        }
        bool covering = expanded || _composerClosing;
        if (!covering) _collapsedHeight = ComposerHost.Bounds.Height;
        InteractionHost.ZIndex = covering ? 0 : 3;
        ScrollBottomSlot.ZIndex = covering ? 0 : 2;
        ComposerBackdrop.Margin = new Thickness(0, top, 0, 0);
        double bottom = _collapsedHeight + 8;
        // Keep wide layouts centered and carve out a separate hit lane in narrow windows.
        double railInset = MessageRail.Inset;
        double left = Math.Clamp(Chat.Bounds.Width - MessageColumn.MaxWidth - railInset, 8, railInset);
        MessageColumn.Margin = new Thickness(left, 140, railInset, bottom + InteractionHost.Inset);
        Snackbar.Margin = new Thickness(0, 0, 0, bottom - 8 + 2);
        InteractionHost.Margin = new Thickness(4, 0, 4, Math.Max(0, _collapsedHeight - 12));
        // ChatWelcomeContent positions the top of the headline using half the 64dp app bar.
        double welcomeTop = Math.Max(0, (Chat.Bounds.Height + 32 - ComposerHost.Bounds.Height) / 2);
        Welcome.Margin = new Thickness(24, welcomeTop, 24, 0);
        UpdateScrollBottom();
    }

    private void ShowAttachmentMenu(object? sender, RoutedEventArgs e)
    {
        var composer = ComposerHost.Session;
        OpenMessageMenu(sender as Button ?? AttachButton,
        [new("PickPhotos", UiText.Get("Photos"), ChatIcons.Image, async () => await PickComposerImagesAsync(composer), !ComposerLocked),
         new("PickVideos", UiText.Get("Videos"), ChatIcons.Video,
             async () => await PickComposerImagesAsync(composer, video: true), !ComposerLocked),
         new("PickFiles", UiText.Get("Files"), ChatIcons.AttachFile,
             async () => await PickComposerImagesAsync(composer, true), !ComposerLocked)], true);
    }
    private async Task PickComposerImagesAsync(ComposerSession composer, bool ordinaryFile = false, bool video = false)
    {
        if (!composer.Current || ComposerLocked) return;
        string owner = composer.Owner;
        bool Current() => composer.Current && !_windowClosed && !_closingRuntime && !ComposerLocked;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = video ? UiText.Get("Videos") : ordinaryFile ? UiText.Get("Files") : UiText.Get("Photos"), AllowMultiple = true,
                FileTypeFilter = video ? [new FilePickerFileType(UiText.Get("Videos")) { Patterns = ["*.mp4", "*.webm", "*.mov", "*.mkv", "*.m4v", "*.avi", "*.3gp"] }] : ordinaryFile ? null : [new FilePickerFileType(UiText.Get("Photos")) { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] }] });
            if (!Current()) return;
            var sources = files.Select(file => file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select local files.")));
            if (ordinaryFile || video) await _runtime.AddComposerFilesAsync(owner, sources);
            else await _runtime.AddComposerImagesAsync(owner, sources);
        }
        catch (Exception error) { if (Current()) Notice(UiText.Detail(UiText.Get("Could not import attachment"), error.GetType().Name)); }
    }
    private async void PreviewComposerAttachment(DraftAttachment item)
    {
        string id = item.Id;
        var draft = ComposerHost.Session.Draft;
        if (item.State == "selecting") { _attachmentEditor.TryOpen(); return; }
        if (item is { Type: "file", State: "ready", Text: { } text }) { await OpenAttachmentViewerAsync([new("", item.FileName, "file", false, text)], 0, ""); return; }
        var items = new List<MessageAttachment>(); int index = -1;
        foreach (var attachment in draft.Attachments.Where(value => (!value.AsFile || value.Type == "image") && value.Type != "file" && value.State == "ready" && value.Path is not null))
        {
            if (attachment.Id == id) index = items.Count;
            if (attachment.Type == "video") items.Add(new(attachment.StagedPath, attachment.FileName, "video", false, VideoPath: attachment.StagedPath));
            else foreach (string path in attachment.Artifacts ?? [attachment.Path!]) items.Add(new(path, attachment.FileName, "image", false));
        }
        await OpenAttachmentViewerAsync(items.ToArray(), index, System.IO.Path.Combine(_runtime.Paths.Root, "media"));
    }

    private void InitializeAttachmentDrop()
    {
        // Empty parts of a new chat also need a hit surface. The drawer and dialogs are siblings.
        Chat.Background ??= Avalonia.Media.Brushes.Transparent;
        DragDrop.SetAllowDrop(Chat, true);
        Chat.AddHandler(DragDrop.DragEnterEvent, ComposerFileDrag, handledEventsToo: true);
        Chat.AddHandler(DragDrop.DragOverEvent, ComposerFileDrag, handledEventsToo: true);
        Chat.AddHandler(DragDrop.DropEvent, ComposerFileDrag, handledEventsToo: true);
    }

    private async void ComposerFileDrag(object? sender, DragEventArgs e)
    {
        var composer = ComposerHost.Session;
        bool dropping = e.RoutedEvent == DragDrop.DropEvent;
        try
        {
            bool files = e.DataTransfer.Contains(DataFormat.File);
            if (!files && !e.DataTransfer.Contains(DataFormat.Bitmap)) return;
            e.Handled = true;
            bool allowed = !_closingRuntime && !_windowClosed && ActiveOverlay == null && !ConversationSwitching &&
                !ComposerLocked && AttachButton.IsEffectivelyEnabled && AttachButton.IsEffectivelyVisible;
            e.DragEffects = allowed ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
            if (e.DragEffects == DragDropEffects.None || !dropping) return;

            // Consume the platform transfer before the first await. A file may also advertise a bitmap.
            string owner = composer.Owner;
            if (files)
            {
                var paths = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
                    .Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
                if (paths is not { Length: > 0 }) { e.DragEffects = DragDropEffects.None; return; }
                await _runtime.AddComposerFilesAsync(owner, paths);
            }
            else if (e.DataTransfer.TryGetValue(DataFormat.Bitmap) is { } image)
            {
                using var bytes = new MemoryStream();
                image.Save(bytes, PngBitmapEncoderOptions.Default);
                bytes.Position = 0;
                await _runtime.AddComposerImageAsync(owner, "Image.png", bytes);
            }
            else e.DragEffects = DragDropEffects.None;
        }
        catch (Exception error)
        {
            if (!_windowClosed && !_closingRuntime && dropping && composer?.Current == true)
                Notice(UiText.Detail(UiText.Get("Could not import attachment"), error.GetType().Name));
        }
    }

    private void ComposerPasting(object? sender, RoutedEventArgs e)
    {
        if (_windowClosed || ComposerLocked || Clipboard is null) return;
        _ = PasteComposerImagesAsync(ComposerHost.Session, Clipboard);
    }

    private async Task PasteComposerImagesAsync(ComposerSession composer, IClipboard clipboard)
    {
        bool Current() => composer.Current && !_windowClosed && !_closingRuntime && !ComposerLocked;
        string owner = composer.Owner;
        try
        {
            using var data = await clipboard.TryGetDataAsync();
            if (data is null || !Current()) return;
            var files = await data.TryGetFilesAsync();
            if (!Current()) return;
            var paths = files?.OfType<IStorageFile>().Select(file => file.TryGetLocalPath()).Where(path => path is not null &&
                Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp").ToArray();
            if (paths is { Length: > 0 })
            {
                await _runtime.AddComposerImagesAsync(owner, paths!); return;
            }
            var bitmaps = await data.TryGetValuesAsync(DataFormat.Bitmap);
            if (bitmaps is null) return;
            foreach (var bitmap in bitmaps)
            {
                if (!Current()) return;
                using var bytes = new MemoryStream();
                bitmap.Save(bytes, PngBitmapEncoderOptions.Default); bytes.Position = 0;
                await _runtime.AddComposerImageAsync(owner, "Clipboard.png", bytes);
            }
        }
        catch (Exception error) { if (Current()) Notice(UiText.Detail(UiText.Get("Could not paste image"), error.GetType().Name)); }
    }
}
