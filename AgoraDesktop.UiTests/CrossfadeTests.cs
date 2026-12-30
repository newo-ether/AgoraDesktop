using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class CrossfadeTests
{
    internal static async Task CheckCrossfadeAsync()
    {
        var left = new Border { Background = Brushes.Red, Opacity = .5 };
        var right = new Border { Background = Brushes.Blue, Opacity = .5 };
        var blend = new CrossfadeSurface(new Grid { Children = { left, right } }) { Width = 16, Height = 16 };
        var backdrop = new Border { Width = 16, Height = 16, Background = Brushes.Lime, Child = blend };
        const string title = "Thinking for 5s...";
        var label = new CrossfadeText(title, 13, 18, FontWeight.SemiBold, durationMs: 500)
            { Width = 320, Height = 24 };
        var host = new Window
        {
            Width = 360, Height = 100, ShowInTaskbar = false, Foreground = Brushes.White,
            FontFamily = new FontFamily("fonts:Agora#Mi Outfit"),
            Content = new StackPanel { Children = { label, backdrop } }
        };
        host.Show();
        try
        {
            await Task.Delay(100);
            host.UpdateLayout();
            Check(blend.IsBlending, "overlapping controls enter isolated compositing");
            var pixel = Sample(backdrop, 1.25);
            Check(Math.Abs(pixel[0] - 128) <= 1 && pixel[1] == 0 && Math.Abs(pixel[2] - 128) <= 1 && pixel[3] == 255,
                "opaque red and blue midpoint has equal weights and no green background");
            blend.Opacity = .5;
            pixel = Sample(backdrop, 1.25);
            Check(Math.Abs(pixel[0] - 64) <= 1 && Math.Abs(pixel[1] - 127) <= 1 && Math.Abs(pixel[2] - 64) <= 1,
                "external opacity applies once to the blended result");
            left.Opacity = 0;
            right.Opacity = 1;
            Check(!blend.IsBlending, "endpoints return to the live visual tree");

            double[] scales = [1, 1.25, 1.5, 1.75, 2];
            var before = scales.Select(scale => Sample(label, scale)).ToArray();
            // A trailing space changes the title without changing any visible ink.
            label.Update(title + " ");
            await Task.Delay(160);
            Check(label.IsBlending, "title is in the middle of the actual timed transition");
            for (int i = 0; i < scales.Length; i++)
            {
                var during = Sample(label, scales[i]);
                int error = 0, coverage = 0;
                for (int p = 3; p < during.Length; p += 4)
                {
                    error = Math.Max(error, Math.Abs(before[i][p] - during[p]));
                    coverage += during[p];
                }
                Check(coverage > 30000 && error <= 2,
                    $"stationary title at {scales[i]:P0} keeps every glyph in place (max alpha error {error})");
            }
            using var frozen = new TransitionPicture(label);
            frozen.Measure(label.Bounds.Size);
            frozen.Arrange(new Rect(label.Bounds.Size));
            label.Update("正在思考 6 秒");
            label.Width = 98;
            host.UpdateLayout();
            await Task.Delay(80);
            Check(label.IsBlending && label.Bounds.Width < 100 && Sample(label, 1.25).Any(x => x > 0),
                "rapid title replacement still paints in a shrinking header");
            for (int i = 0; i < scales.Length; i++)
            {
                var replay = Sample(frozen, scales[i]);
                Check(replay.Length == before[i].Length &&
                    Enumerable.Range(0, replay.Length / 4).All(p => Math.Abs(replay[p * 4 + 3] - before[i][p * 4 + 3]) <= 2),
                    $"outgoing page retains its original text after reuse at {scales[i]:P0}");
            }
            label.Update(title, crossfade: false);
            Check(!label.IsBlending && !label.IsTransitioning && label.Current.Opacity == 1,
                "interrupting with reduced motion leaves one live title");
        }
        finally { host.Close(); }
    }

    internal static byte[] Sample(Control target, double scale)
    {
        var size = PixelSize.FromSize(target.Bounds.Size, scale);
        using var frame = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        frame.Render(target);
        var pixels = new byte[size.Width * size.Height * 4];
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { frame.CopyPixels(new PixelRect(size), pinned.AddrOfPinnedObject(), pixels.Length, size.Width * 4); }
        finally { pinned.Free(); }
        return pixels;
    }
}
