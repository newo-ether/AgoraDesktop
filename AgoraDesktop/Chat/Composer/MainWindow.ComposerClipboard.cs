using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Agora.Execution;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

public partial class MainWindow
{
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
