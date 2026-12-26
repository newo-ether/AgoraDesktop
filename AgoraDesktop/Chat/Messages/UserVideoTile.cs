using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AgoraDesktop;

// A sandbox video has no model input frames. Read a local display receipt on
// mount, request missing bytes only on click, and never keep a decoder running.
internal sealed class UserVideoTile : MaterialButton
{
    private readonly Image _poster = new() { Stretch = Stretch.UniformToFill };
    private readonly Border _badge = Badge(true);
    private Bitmap? _bitmap;
    private CancellationTokenSource? _life;
    private string? _path;

    internal static Border Badge(bool download) => new()
    {
        Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
        Width = 36, Height = 36, CornerRadius = new CornerRadius(18),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Child = Icon(download)
    };

    private static WebIcon Icon(bool download) => new()
    {
        Data = StreamGeometry.Parse(download ? RoundedIcons.Download : RoundedIcons.PlayArrow),
        Foreground = Brushes.White, Width = 20, Height = 20,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    public UserVideoTile(string name, string root, bool reduced,
        Func<bool, CancellationToken, Task<string?>> resolve, Func<string, Task> open)
    {
        Name = "UserAttachment";
        Width = 160; Height = 90;
        Padding = default;
        Classes.Add("attachmentThumbnail");
        CornerRadius = new CornerRadius(15);
        AutomationProperties.SetName(this, name);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = new Border
        {
            CornerRadius = CornerRadius, ClipToBounds = true, Background = Brushes.Black,
            Child = new Grid { Children = { _poster, _badge } }
        };
        AttachedToVisualTree += async (_, _) =>
        {
            var token = (_life = new()).Token;
            var file = await resolve(true, token);
            if (file != null && !token.IsCancellationRequested && _path == null)
                await PresentAsync(file, root, token);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _life?.Cancel(); _life?.Dispose(); _life = null;
            _poster.Source = null; _bitmap?.Dispose(); _bitmap = null; _path = null;
            _badge.Child = Icon(true); IsEnabled = true;
        };
        Click += async (_, e) =>
        {
            e.Handled = true;
            if (_life == null || !IsEnabled) return;
            var token = _life.Token;
            if (_path == null)
            {
                IsEnabled = false;
                _badge.Child = new WebCircularProgress(18, 2, reduced) { Foreground = Brushes.White };
                var file = await resolve(false, token);
                if (token.IsCancellationRequested) return;
                IsEnabled = true;
                if (file == null)
                {
                    _badge.Child = Icon(true);
                    Failed?.Invoke();
                    return;
                }
                if (_path == null) _ = PresentAsync(file, root, token);
            }
            if (_path != null) await open(_path);
        };
    }

    internal event Action? Failed;

    private async Task PresentAsync(string path, string root, CancellationToken token)
    {
        _path = path;
        _badge.Child = Icon(false);
        try
        {
            using var owned = MessageAttachments.OpenOwned(path, root, video: true);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            using var process = WindowsMediaPlayer.Start("ffmpeg", ["-nostdin", "-v", "error",
                "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,avi",
                "-i", path, "-frames:v", "1", "-an", "-vf", "scale=320:180:force_original_aspect_ratio=increase,crop=320:180",
                "-f", "image2pipe", "-vcodec", "png", "pipe:1"]);
            using var stop = deadline.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            });
            using var bytes = new MemoryStream();
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(bytes, deadline.Token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token), process.WaitForExitAsync(deadline.Token));
            if (token.IsCancellationRequested || process.ExitCode != 0 || bytes.Length == 0) return;
            bytes.Position = 0;
            _poster.Source = _bitmap = new Bitmap(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException
            or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        { /* A missing poster must not prevent opening the player. */ }
    }
}
