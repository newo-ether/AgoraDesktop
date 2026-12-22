using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private string _draftOwner = "new-chat";
    private string? _attachmentOwner;
    private bool _loadingDraft;
    private readonly Dictionary<string, WebComposerAttachmentTile> _attachmentTiles = new(StringComparer.Ordinal);
    private ComposerDraft _composerDraft = ComposerDraft.Empty;
    private sealed class ComposerSubmission(FrozenComposerInput input, string conversationId)
    {
        public FrozenComposerInput Input { get; } = input;
        public string ConversationId { get; } = conversationId;
        public CancellationTokenSource Cancel { get; } = new();
        public bool Waiting { get; set; } = true;
    }
    private readonly Dictionary<string, ComposerSubmission> _composerSends = new(StringComparer.Ordinal);
    private bool ComposerLocked => _composerSends.ContainsKey(_draftOwner) || _submitting.Contains(_conversationId);

    private void InitializeComposerAttachments()
    {
        _runtime.ConfigureImagePreparer(_runtime.PrepareDraftImageAsync);
        DraftInput.PastingFromClipboard += ComposerPasting;
        InitializeAttachmentDrop();
        _runtime.ComposerDraftChanged += OnComposerDraftChanged;
        Closed += (_, _) => _runtime.ComposerDraftChanged -= OnComposerDraftChanged;
    }
    private void OnComposerDraftChanged(string owner) => Dispatcher.UIThread.Post(() =>
    {
        if (_windowClosed || owner != _draftOwner) return;
        RenderComposerAttachments(); UpdateCommands(); TryOpenMediaEditor();
    });
    private void DraftSaveFailed(string owner, Exception error) => Dispatcher.UIThread.Post(() =>
    {
        if (!_windowClosed) Notice(UiText.Detail(UiText.Get("Draft save failed"), error.GetType().Name));
    });

    private void RestoreComposerDraft(string owner)
    {
        _draftOwner = owner; _loadingDraft = true;
        try
        {
            _draftEpoch = _runtime.Store.CaptureDraftEpoch(owner);
            var text = _runtime.DraftWriter.PendingText(owner, _draftEpoch) ?? _runtime.ReadComposerDraft(owner).Text;
            if (DraftInput.Text != text) DraftInput.Text = text;
        }
        finally { _loadingDraft = false; }
        _runtime.OpenComposerDraft(owner); RenderComposerAttachments();
        Dispatcher.UIThread.Post(TryOpenMediaEditor, DispatcherPriority.Background);
    }
    private const string AttachGeometry = WebChatIcons.AttachFile;
    private void ShowAttachmentMenu(object? sender, RoutedEventArgs e)
    {
        OpenMessageMenu(sender as Button ?? AttachButton,
        [new("PickPhotos", UiText.Get("Photos"), WebChatIcons.Image, async () => await PickComposerImagesAsync(), !ComposerLocked),
         new("PickVideos", UiText.Get("Videos"), WebChatIcons.Video,
             async () => await PickComposerImagesAsync(video: true), !ComposerLocked),
         new("PickFiles", UiText.Get("Files"), AttachGeometry,
             async () => await PickComposerImagesAsync(true), !ComposerLocked)], true);
    }
    private async Task PickComposerImagesAsync(bool ordinaryFile = false, bool video = false)
    {
        string owner = _draftOwner; long epoch = _selectionEpoch;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = video ? UiText.Get("Videos") : ordinaryFile ? UiText.Get("Files") : UiText.Get("Photos"), AllowMultiple = true,
                FileTypeFilter = video ? [new FilePickerFileType(UiText.Get("Videos")) { Patterns = ["*.mp4", "*.webm", "*.mov", "*.mkv", "*.m4v", "*.avi", "*.3gp"] }] : ordinaryFile ? null : [new FilePickerFileType(UiText.Get("Photos")) { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] }] });
            if (epoch != _selectionEpoch || owner != _draftOwner) return;
            var sources = files.Select(file => file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select local files.")));
            if (ordinaryFile || video) await _runtime.AddComposerFilesAsync(owner, sources);
            else await _runtime.AddComposerImagesAsync(owner, sources);
        }
        catch (Exception error) { Notice(UiText.Detail(UiText.Get("Could not import attachment"), error.GetType().Name)); }
    }
    private void RenderComposerAttachments()
    {
        if (_windowClosed) return;
        var draft = _runtime.ReadComposerDraft(_draftOwner);
        _composerDraft = _runtime.DraftWriter.WithPendingText(_draftOwner, _draftEpoch, draft);
        ComposerAttachmentScroll.IsVisible = draft.Attachments.Count > 0;
        string owner = _draftOwner;
        if (_attachmentOwner != owner)
        {
            ComposerAttachmentStrip.Children.Clear(); _attachmentTiles.Clear(); _attachmentOwner = owner;
        }
        var retained = draft.Attachments.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string id in _attachmentTiles.Keys.Where(id => !retained.Contains(id)).ToArray())
        {
            ComposerAttachmentStrip.Children.Remove(_attachmentTiles[id]); _attachmentTiles.Remove(id);
        }
        for (int position = 0; position < draft.Attachments.Count; position++)
        {
            var item = draft.Attachments[position];
            if (!_attachmentTiles.TryGetValue(item.Id, out var tile))
            {
                tile = new WebComposerAttachmentTile(item.Id, System.IO.Path.Combine(_runtime.Paths.Root, "media"), ReducedMotion,
                    async () => await PreviewComposerAttachmentAsync(owner, item.Id),
                    () => _runtime.RetryComposerImage(owner, item.Id), () => _runtime.RemoveComposerImage(owner, item.Id));
                _attachmentTiles.Add(item.Id, tile);
            }
            tile.Update(item, !ComposerLocked);
            int current = ComposerAttachmentStrip.Children.IndexOf(tile);
            if (current == position) continue;
            if (current >= 0) ComposerAttachmentStrip.Children.Move(current, position);
            else ComposerAttachmentStrip.Children.Insert(position, tile);
        }
    }

    private async Task PreviewComposerAttachmentAsync(string owner, string id)
    {
        var draft = _runtime.ReadComposerDraft(owner);
        if (draft.Attachments.Any(value => value.Id == id && value.State == "selecting")) { TryOpenMediaEditor(); return; }
        var file = draft.Attachments.SingleOrDefault(value => value.Id == id && value.Type == "file" && value.State == "ready");
        if (file?.Text is { } text) { await OpenAttachmentViewerAsync([new("", file.FileName, "file", false, text)], 0, ""); return; }
        var items = new List<MessageAttachment>(); int index = -1;
        foreach (var attachment in draft.Attachments.Where(value => (!value.AsFile || value.Type == "image") && value.Type != "file" && value.State == "ready" && value.Path is not null))
        {
            if (attachment.Id == id) index = items.Count;
            if (attachment.Type == "video") items.Add(new(attachment.StagedPath, attachment.FileName, "video", false, VideoPath: attachment.StagedPath));
            else foreach (string path in attachment.Artifacts ?? [attachment.Path!]) items.Add(new(path, attachment.FileName, "image", false));
        }
        await OpenAttachmentViewerAsync(items.ToArray(), index, System.IO.Path.Combine(_runtime.Paths.Root, "media"));
    }
}
