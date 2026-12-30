using System;
using System.IO;
using System.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private Control VideoCard(string link) => new MarkdownVideoCard(this, Media!, link);
}

internal sealed class MarkdownVideoCard : Decorator
{
    private CancellationTokenSource? mount;

    internal MarkdownVideoCard(MarkdownView owner, MarkdownMediaBinding media, string link)
    {
        var name = Uri.UnescapeDataString(link.Split('?', '#')[0].Replace('\\', '/').Split('/')[^1]);
        var cover = new Grid { Background = Brushes.Black, ClipToBounds = true };
        var play = new MaterialIcon
        {
            Width = 32, Height = 32, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Data = StreamGeometry.Parse("M8 5 L19 12 L8 19 Z")
        };
        var spinner = new MaterialCircularProgress(28, 3, media.ReducedMotion)
        {
            IsPaused = true, IsVisible = false, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        cover.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(72, 0, 0, 0)) });
        cover.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(116, 0, 0, 0)), Width = 56, Height = 56,
            CornerRadius = new CornerRadius(28), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Child = new Grid { Children = { play, spinner } }
        });
        cover.Children.Add(new TextBlock
        {
            Text = name, FontSize = 12, Foreground = Brushes.White, Margin = new Thickness(12, 0, 12, 8),
            VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis
        });
        var button = new MaterialButton
        {
            Name = "MarkdownVideo", Padding = default, MinWidth = 0, MinHeight = 0, Content = cover,
            CornerRadius = new CornerRadius(16), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        AutomationProperties.SetName(button, name);
        var web = MarkdownUrlParser.SafeLink(link);
        bool Current(CancellationToken token) => !token.IsCancellationRequested && ReferenceEquals(owner.Media, media);

        button.AttachedToVisualTree += async (_, _) =>
        {
            mount = new CancellationTokenSource();
            var token = mount.Token;
            if (media.Poster == null || web != null || cover.Children[0] is AttachmentPreviewImage || !Current(token)) return;
            try
            {
                var path = await media.Poster(link, token);
                if (path == null || !Current(token) || cover.Children[0] is AttachmentPreviewImage) return;
                string root = path.StartsWith(media.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? media.Root : Path.Combine(Path.GetDirectoryName(media.Root)!, "media");
                cover.Children.Insert(0, new AttachmentPreviewImage(path, root, false, media.ReducedMotion, managedPresentation: true)
                    { Opacity = 1 });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        };
        button.DetachedFromVisualTree += (_, _) =>
        {
            var previous = mount;
            mount = null;
            previous?.Cancel();
            previous?.Dispose();
            play.IsVisible = spinner.IsPaused = true;
            spinner.IsVisible = false;
        };
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            if (spinner.IsVisible || mount == null) return;
            var token = mount.Token;
            if (!Current(token)) return;
            play.IsVisible = spinner.IsPaused = false;
            spinner.IsVisible = true;
            try
            {
                if (web == null) await media.OpenLocal(link, token);
                else if (owner.OpenExternal != null) await owner.OpenExternal(web);
                else if (TopLevel.GetTopLevel(this) is { } top) await top.Launcher.LaunchUriAsync(web);
            }
            catch (Exception) { if (Current(token)) AutomationProperties.SetName(button, UiText.Get("Retry")); }
            finally
            {
                if (Current(token))
                {
                    play.IsVisible = spinner.IsPaused = true;
                    spinner.IsVisible = false;
                }
            }
        };
        HorizontalAlignment = HorizontalAlignment.Left;
        MaxWidth = 300;
        Child = button;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = Math.Min(300, availableSize.Width);
        var size = new Size(width, width * 9 / 16);
        Child?.Measure(size);
        return size;
    }
}
