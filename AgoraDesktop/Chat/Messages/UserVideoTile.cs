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

    private static MaterialIcon Icon(bool download) => new()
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
        async Task ResolveAsync(bool cachedOnly)
        {
            // A click supersedes an in-flight receipt lookup. Only the current
            // request may install a path, display its poster, or open the player.
            var previous = _life;
            var token = (_life = new()).Token;
            previous?.Cancel();
            previous?.Dispose();
            string? file;
            try { file = await resolve(cachedOnly, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            if (token.IsCancellationRequested) return;
            if (!cachedOnly) IsEnabled = true;
            if (file == null)
            {
                if (cachedOnly) return;
                _badge.Child = Icon(true);
                Failed?.Invoke();
                return;
            }
            _path = file;
            _badge.Child = Icon(false);
            _ = PresentAsync(file, root, token);
            if (!cachedOnly) await open(file);
        }

        AttachedToVisualTree += async (_, _) => await ResolveAsync(true);
        DetachedFromVisualTree += async (_, _) =>
        {
            var retiring = _life;
            _life = null;
            _poster.Source = null; _bitmap?.Dispose(); _bitmap = null; _path = null;
            _badge.Child = Icon(true); IsEnabled = true;
            if (retiring == null) return;
            // A running decoder can have a process-tree kill registered on this token.
            using (retiring) await retiring.CancelAsync();
        };
        Click += async (_, e) =>
        {
            e.Handled = true;
            if (_life == null || !IsEnabled) return;
            if (_path != null) { await open(_path); return; }
            IsEnabled = false;
            _badge.Child = new MaterialCircularProgress(18, 2, reduced) { Foreground = Brushes.White };
            await ResolveAsync(false);
        };
    }

    internal event Action? Failed;

    private async Task PresentAsync(string path, string root, CancellationToken token)
    {
        try
        {
            var poster = await Task.Run(() => DecodePosterAsync(path, root, token), token);
            if (poster == null) return;
            if (token.IsCancellationRequested) { poster.Dispose(); return; }
            _poster.Source = _bitmap = poster;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException
            or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            // A missing poster must not prevent opening the player.
            System.Diagnostics.Trace.WriteLine($"Video poster unavailable ({error.GetType().Name})");
        }
    }

    private static async Task<Bitmap?> DecodePosterAsync(string path, string root, CancellationToken token)
    {
        using var owned = MessageAttachments.OpenOwned(path, root, video: true);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var process = DesktopMediaPlayer.Start("ffmpeg", ["-nostdin", "-v", "error",
            "-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,webm,avi",
            "-i", path, "-frames:v", "1", "-an", "-vf", "scale=320:180:force_original_aspect_ratio=increase,crop=320:180",
            "-f", "image2pipe", "-vcodec", "png", "pipe:1"]);
        using var stop = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            { System.Diagnostics.Trace.WriteLine($"Video poster shutdown failed ({error.GetType().Name})"); }
        });
        using var bytes = new MemoryStream();
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(bytes, deadline.Token),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token), process.WaitForExitAsync(deadline.Token));
        if (token.IsCancellationRequested || process.ExitCode != 0 || bytes.Length == 0) return null;
        bytes.Position = 0;
        return new Bitmap(bytes);
    }
}
