using System;
using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private Control VideoCard(string link)
    {
        var media = Media!;
        var name = Uri.UnescapeDataString(link.Split('?', '#')[0].Replace('\\', '/').Split('/')[^1]);
        var cover = new Grid { Background = Brushes.Black, ClipToBounds = true };
        var play = new WebIcon
        {
            Width = 32, Height = 32, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Data = StreamGeometry.Parse("M8 5 L19 12 L8 19 Z")
        };
        var spinner = new WebCircularProgress(28, 3, media.ReducedMotion)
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
        var web = SafeLink(link);
        if (media.Video != null && web == null)
        {
            string managed = Path.Combine(Path.GetDirectoryName(media.Root)!, "media");
            button.AttachedToVisualTree += async (_, _) =>
            {
                if (cover.Children[0] is WebAttachmentImage) return;
                var path = await media.Video(link, true);
                if (path == null || !button.IsAttachedToVisualTree() || cover.Children[0] is WebAttachmentImage) return;
                string root = path.StartsWith(media.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? media.Root : managed;
                cover.Children.Insert(0, new WebAttachmentImage(path, root, false, media.ReducedMotion, managedPresentation: true)
                    { Opacity = 1 });
            };
        }
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            if (spinner.IsVisible) return;
            play.IsVisible = spinner.IsPaused = false;
            spinner.IsVisible = true;
            try
            {
                if (web == null) await media.OpenLocal(link);
                else if (OpenExternal != null) await OpenExternal(web);
                else if (TopLevel.GetTopLevel(this) is { } top) await top.Launcher.LaunchUriAsync(web);
            }
            catch (Exception) { AutomationProperties.SetName(button, UiText.Get("Retry")); }
            finally { play.IsVisible = spinner.IsPaused = true; spinner.IsVisible = false; }
        };
        return new VideoViewport { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 300, Child = button };
    }

    private sealed class VideoViewport : Decorator
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = Math.Min(300, availableSize.Width);
            var size = new Size(width, width * 9 / 16);
            Child?.Measure(size);
            return size;
        }
    }
}
