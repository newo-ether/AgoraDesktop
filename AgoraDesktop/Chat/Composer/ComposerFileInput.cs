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

internal sealed class ComposerFileInput(
    ChatComposer ComposerHost, ConversationMedia media, AttachmentEditor editor, string dataRoot,
    Func<bool> locked, Func<bool> closed, Func<bool> closing, Func<bool> acceptsDrop, Action<string> Notice,
    Func<string, IEnumerable<string>, Task> addFiles, Func<string, IEnumerable<string>, Task> addImages,
    Func<string, string, Stream, Task> addBitmap)
{
    private bool ComposerLocked => locked();
    private IClipboard? Clipboard => TopLevel.GetTopLevel(ComposerHost)?.Clipboard;
    private IStorageProvider StorageProvider => TopLevel.GetTopLevel(ComposerHost)!.StorageProvider;

    internal async Task PickComposerImagesAsync(ComposerSession composer, bool ordinaryFile = false, bool video = false)
    {
        if (!composer.Current || ComposerLocked) return;
        string owner = composer.Owner;
        bool Current() => composer.Current && !closed() && !closing() && !ComposerLocked;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = video ? UiText.Get("Videos") : ordinaryFile ? UiText.Get("Files") : UiText.Get("Photos"), AllowMultiple = true,
                FileTypeFilter = video ? [new FilePickerFileType(UiText.Get("Videos")) { Patterns = ["*.mp4", "*.webm", "*.mov", "*.mkv", "*.m4v", "*.avi", "*.3gp"] }] : ordinaryFile ? null : [new FilePickerFileType(UiText.Get("Photos")) { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] }] });
            if (!Current()) return;
            var sources = files.Select(file => file.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select local files.")));
            if (ordinaryFile || video) await addFiles(owner, sources);
            else await addImages(owner, sources);
        }
        catch (Exception error) { if (Current()) Notice(UiText.Detail(UiText.Get("Could not import attachment"), error.GetType().Name)); }
    }
    internal async void PreviewComposerAttachment(DraftAttachment item)
    {
        string id = item.Id;
        var draft = ComposerHost.Session.Draft;
        if (item.State == "selecting") { editor.TryOpen(); return; }
        if (item is { Type: "file", State: "ready", Text: { } text }) { await media.OpenAttachmentViewerAsync([new("", item.FileName, "file", false, text)], 0, ""); return; }
        var items = new List<MessageAttachment>(); int index = -1;
        foreach (var attachment in draft.Attachments.Where(value => (!value.AsFile || value.Type == "image") && value.Type != "file" && value.State == "ready" && value.Path is not null))
        {
            if (attachment.Id == id) index = items.Count;
            if (attachment.Type == "video") items.Add(new(attachment.StagedPath, attachment.FileName, "video", false, VideoPath: attachment.StagedPath));
            else foreach (string path in attachment.Artifacts ?? [attachment.Path!]) items.Add(new(path, attachment.FileName, "image", false));
        }
        await media.OpenAttachmentViewerAsync(items.ToArray(), index, System.IO.Path.Combine(dataRoot, "media"));
    }

    internal void InitializeAttachmentDrop(Panel Chat)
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
            bool allowed = !closing() && !closed() && acceptsDrop();
            e.DragEffects = allowed ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
            if (e.DragEffects == DragDropEffects.None || !dropping) return;

            // Consume the platform transfer before the first await. A file may also advertise a bitmap.
            string owner = composer.Owner;
            if (files)
            {
                var paths = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
                    .Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
                if (paths is not { Length: > 0 }) { e.DragEffects = DragDropEffects.None; return; }
                await addFiles(owner, paths);
            }
            else if (e.DataTransfer.TryGetValue(DataFormat.Bitmap) is { } image)
            {
                using var bytes = new MemoryStream();
                image.Save(bytes, PngBitmapEncoderOptions.Default);
                bytes.Position = 0;
                await addBitmap(owner, "Image.png", bytes);
            }
            else e.DragEffects = DragDropEffects.None;
        }
        catch (Exception error)
        {
            if (!closed() && !closing() && dropping && composer?.Current == true)
                Notice(UiText.Detail(UiText.Get("Could not import attachment"), error.GetType().Name));
        }
    }

    internal void ComposerPasting(object? sender, RoutedEventArgs e)
    {
        if (closed() || ComposerLocked || Clipboard is null) return;
        _ = PasteComposerImagesAsync(ComposerHost.Session, Clipboard);
    }

    private async Task PasteComposerImagesAsync(ComposerSession composer, IClipboard clipboard)
    {
        bool Current() => composer.Current && !closed() && !closing() && !ComposerLocked;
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
                await addImages(owner, paths!); return;
            }
            var bitmaps = await data.TryGetValuesAsync(DataFormat.Bitmap);
            if (bitmaps is null) return;
            foreach (var bitmap in bitmaps)
            {
                if (!Current()) return;
                using var bytes = new MemoryStream();
                bitmap.Save(bytes, PngBitmapEncoderOptions.Default); bytes.Position = 0;
                await addBitmap(owner, "Clipboard.png", bytes);
            }
        }
        catch (Exception error) { if (Current()) Notice(UiText.Detail(UiText.Get("Could not paste image"), error.GetType().Name)); }
    }
}
