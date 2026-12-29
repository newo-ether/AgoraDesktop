using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void ShowAttachmentMenu(object? sender, RoutedEventArgs e)
    {
        var composer = ComposerHost.Session;
        OpenMessageMenu(sender as Button ?? AttachButton,
        [new("PickPhotos", UiText.Get("Photos"), WebChatIcons.Image, async () => await PickComposerImagesAsync(composer), !ComposerLocked),
         new("PickVideos", UiText.Get("Videos"), WebChatIcons.Video,
             async () => await PickComposerImagesAsync(composer, video: true), !ComposerLocked),
         new("PickFiles", UiText.Get("Files"), WebChatIcons.AttachFile,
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
        if (item.State == "selecting") { TryOpenMediaEditor(); return; }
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
}
