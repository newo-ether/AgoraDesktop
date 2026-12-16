using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void ComposerPasting(object? sender, RoutedEventArgs e)
    {
        if (_windowClosed || ComposerLocked || Clipboard is null) return;
        string owner = _draftOwner;
        _ = PasteComposerImagesAsync(owner, Clipboard);
    }

    private async Task PasteComposerImagesAsync(string owner, IClipboard clipboard)
    {
        try
        {
            using var data = await clipboard.TryGetDataAsync();
            if (data is null || _windowClosed) return;
            var files = await data.TryGetFilesAsync();
            var paths = files?.OfType<IStorageFile>().Select(file => file.TryGetLocalPath()).Where(path => path is not null &&
                Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp").ToArray();
            if (paths is { Length: > 0 })
            {
                await _runtime.AddComposerImagesAsync(owner, paths!); return;
            }
            var bitmaps = await data.TryGetValuesAsync(DataFormat.Bitmap);
            if (bitmaps is null || _windowClosed) return;
            foreach (var bitmap in bitmaps)
            {
                using var bytes = new MemoryStream();
                bitmap.Save(bytes, PngBitmapEncoderOptions.Default); bytes.Position = 0;
                await _runtime.AddComposerImageAsync(owner, "Clipboard.png", bytes);
            }
        }
        catch (Exception error) { if (!_windowClosed) Notice("Could not paste image: " + error.GetType().Name); }
    }
}
