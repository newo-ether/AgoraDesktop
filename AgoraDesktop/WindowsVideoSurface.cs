using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AgoraDesktop;

internal sealed class WindowsVideoSurface(string path, string root, bool muted) : Image
{
    private WindowsMediaPlayer? _player;
    private WriteableBitmap? _bitmap;
    private long _attachment;
    public event Action<int, int>? Changed;
    public WindowsMediaPlayer? Player => _player;
    public long FrameCount { get; private set; }
    public Task Release { get; private set; } = Task.CompletedTask;

    protected override async void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs args)
    {
        base.OnAttachedToVisualTree(args);
        long attachment = ++_attachment;
        Stretch = Stretch.Uniform;
        WindowsMediaPlayer? player = null;
        try
        {
            await Release;
            if (VisualRoot is null || attachment != _attachment) return;
            player = new WindowsMediaPlayer(path, root, async (bytes, version) =>
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_player, player) || player?.IsCurrentFrame(version) != true) return;
                    _bitmap ??= new WriteableBitmap(new PixelSize(WindowsMediaPlayer.Width, WindowsMediaPlayer.Height),
                        new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                    using (var pixels = _bitmap.Lock())
                        for (int row = 0; row < WindowsMediaPlayer.Height; row++)
                            Marshal.Copy(bytes, row * WindowsMediaPlayer.Width * 4,
                                pixels.Address + row * pixels.RowBytes, WindowsMediaPlayer.Width * 4);
                    Source = _bitmap; FrameCount++; InvalidateVisual();
                });
            });
            _player = player; player.Mute(muted); player.Changed += OnChanged;
            await player.OpenAsync();
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Text.Json.JsonException or OperationCanceledException or OverflowException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(_player, player)) Changed?.Invoke(10, error.HResult);
        }
    }
    private void OnChanged(int type, int result)
    {
        var player = _player;
        Dispatcher.UIThread.Post(() => { if (player is not null && ReferenceEquals(_player, player)) Changed?.Invoke(type, result); });
    }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        _attachment++;
        var player = _player; _player = null;
        if (player is not null) { player.Changed -= OnChanged; Release = player.DisposeAsync().AsTask(); }
        Source = null; _bitmap?.Dispose(); _bitmap = null;
        base.OnDetachedFromVisualTree(args);
    }
}
