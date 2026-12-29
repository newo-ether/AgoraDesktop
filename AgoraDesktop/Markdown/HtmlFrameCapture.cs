using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// One browser owns the still used while Avalonia animates its parent. A reload
// can reuse the same Image while a capture from the previous browser drains.
internal sealed class HtmlFrameCapture(Image target, Func<Task<MemoryStream>> capture) : IDisposable
{
    private Task _pending = Task.CompletedTask;
    private bool _disposed;

    internal Task RefreshAsync()
    {
        if (_disposed) return Task.CompletedTask;
        if (_pending.IsCompleted) _pending = CaptureAsync();
        return _pending;
    }

    private async Task CaptureAsync()
    {
        try
        {
            // Browser access and publication require the UI thread. Decode only
            // the owned memory stream on a worker and check the owner again before painting.
            using var data = await capture();
            if (_disposed) return;
            var bitmap = await Task.Run(() => new Bitmap(data));
            if (_disposed) bitmap.Dispose();
            else SetStill(bitmap);
        }
        catch (Exception error)
        {
            // Keep the previous frame when Chromium is busy or has retired.
            if (!_disposed) System.Diagnostics.Trace.WriteLine($"HTML frame unavailable ({error.GetType().Name})");
        }
    }

    private void SetStill(Bitmap? frame)
    {
        var previous = target.Source as Bitmap;
        target.Source = frame;
        previous?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SetStill(null);
    }
}
