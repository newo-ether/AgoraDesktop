using System.Text.Json;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using SkiaSharp;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    public static async Task CheckMarkdownMediaAsync()
    {
        var temp = Directory.CreateTempSubdirectory("Agora-Markdown-");
        try
        {
            var root = temp.CreateSubdirectory("media").FullName;
            var file = Path.Combine(root, "example image.png");
            using var bitmap = new SKBitmap(32, 16);
            bitmap.Erase(SKColors.Teal);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(file, data.ToArray());
            StoredMessage[] branch = [new("u", "c", null, "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
                payload: new JsonObjectPayload(JsonSerializer.Serialize(new { images = new[] { file } })))];
            Check(MainWindow.FindMarkdownAttachment(temp.FullName, file, branch)?.Path == file &&
                MainWindow.FindMarkdownAttachment(temp.FullName, file, []) == null &&
                MainWindow.FindMarkdownAttachment(temp.FullName, Path.Combine(root, "unrelated.png"), branch) == null,
                "Only a managed picture already on the branch opens from a bare path");
            await CheckMarkdownDocumentAsync(root, file, 420);
            await CheckMarkdownDocumentAsync(root, file, 219);
        }
        finally { temp.Delete(true); }
    }

    private static async Task CheckMarkdownDocumentAsync(string root, string file, int width)
    {
        var opened = new List<string>();
        var view = new MarkdownView { OpenExternal = url => { opened.Add(url.OriginalString); return Task.CompletedTask; } };
        view.Resources["Primary"] = Avalonia.Media.Brushes.Teal;
        var host = new Window { Width = width, Height = 760, ShowInTaskbar = false,
            Content = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } };
        var first = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<int>();
        int attempts = 0;
        var gallery = (-1, -1);
        view.SetMedia(new MarkdownMediaBinding(root, "c", "m", "answer", 0, true,
            (i, url) =>
            {
                requests.Add(i);
                if (url.EndsWith("/retry.png") && attempts++ == 0) return Task.FromResult<string?>(null);
                return i == 0 ? first.Task : second.Task;
            },
            (items, index) => { gallery = (items.Length, index); return Task.CompletedTask; },
            link => { opened.Add(link); return Task.FromResult(true); }));
        host.Show();
        host.Activate();
        try
        {
            async Task Render(string value, bool stream = false)
            {
                view.Update(value, stream);
                await view.RenderCompletion;
                host.UpdateLayout();
            }
            MarkdownImageSlot[] Slots() => view.GetVisualDescendants().OfType<MarkdownImageSlot>().ToArray();
            WebSearchText[] Texts() => view.GetVisualDescendants().OfType<WebSearchText>().ToArray();
            Rect[] Layout()
            {
                host.UpdateLayout();
                return [view.Bounds, .. Slots().Select(s => new Rect(s.TranslatePoint(default, view)!.Value, s.Bounds.Size))];
            }
            const string picture = "![red](https://example.org/red.png)";
            const string body = "Before **" + picture + " after**\n\n" + picture + "\n\nEnd";
            await Render(body, true);
            if (width < 300)
                foreach (var text in Texts()) { text.FontSize = 23; text.LineHeight = 32; }
            var initial = Layout();
            Check(requests.SequenceEqual([0, 1]) && initial.Length == 3 &&
                initial.Skip(1).All(rect => rect.Width == rect.Height && rect.Width == Math.Min(300, view.Bounds.Width)),
                $"{width}px duplicate Markdown pictures reserve square slots before loading");
            async Task Wait(Func<bool> condition)
            {
                long start = Environment.TickCount64;
                while (!condition() && Environment.TickCount64 - start < 3000) await Task.Delay(20);
            }
            first.SetResult(file);
            await Wait(() => Slots()[0].LoadedPath != null);
            Check(Slots()[0].LoadedPath == file && initial.SequenceEqual(Layout()),
                $"{width}px first real raster decode retains both image rectangles and full document size");
            second.SetResult(file);
            await Wait(() => Slots()[1].LoadedPath != null);
            Check(Slots()[1].LoadedPath == file && initial.SequenceEqual(Layout()),
                $"{width}px second decode and narrow reflow leave the entire document fixed");
            await Slots()[1].OpenAsync();
            Check(gallery == (2, 1), "Opening the second image pages the document gallery from that occurrence");
            var mounted = Slots();
            await Render(body + "\n\nlast", true);
            Check(mounted.SequenceEqual(Slots()), "Streaming retains prior image slots");
            await Render("![alt][later]\n\n" + picture);
            await Render("![alt][later]\n\n" + picture + "\n\n[later]: https://example.org/later.png");
            Check(Slots().Length == 2 && requests.TakeLast(2).SequenceEqual([0, 1]),
                "Late image references update downstream ordinals");
            await Render("![retry](https://example.org/retry.png)");
            await Wait(() => Slots()[0].Failed);
            var broken = Layout();
            Check(Slots()[0].Failed, "An unavailable source shows a retryable failure");
            Slots()[0].GetVisualDescendants().OfType<Button>().Single()
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Wait(() => Slots()[0].LoadedPath != null);
            Check(attempts == 2 && Slots()[0].LoadedPath == file && broken.SequenceEqual(Layout()),
                "Retry loads a real image without changing the reserved rectangle");

            void Tap(WebSearchText text, bool drag = false)
            {
                var pointer = new Pointer(35, PointerType.Mouse, true);
                var point = text.TranslatePoint(new Point(4, 10), host)!.Value;
                text.RaiseEvent(new PointerPressedEventArgs(text, pointer, host, point, 1,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
                if (drag) text.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, text, pointer, host, point + new Vector(40, 0), 2,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
                text.RaiseEvent(new PointerReleasedEventArgs(text, pointer, host, point, 3,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
            }
            await Render("[Web](https://example.org)\n\n<mail@example.org>\n\nhttps://example.org/test\n\n" +
                "[Denied](javascript:alert)\n\n[File](file:///C:/data.txt)\n\nC:/media/test.png.");
            foreach (var text in Texts()) Tap(text);
            Check(opened.SequenceEqual(["https://example.org", "mailto:mail@example.org", "https://example.org/test", "C:/media/test.png"]),
                $"Text, email, bare URL and managed path open once while unsafe schemes stay inert [{string.Join(", ", opened)}]");
            Tap(Texts()[0], true);
            Check(opened.Count == 4, "Dragging across a link does not activate it");

            var pictureItem = new MessageAttachment(file, "image", "image", false);
            var viewer = new WebAttachmentViewer([pictureItem, pictureItem, pictureItem], 1, root, width < 300, true);
            host.Content = viewer;
            host.UpdateLayout();
            var viewport = viewer.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "AttachmentImageViewport");
            var pictures = viewport.GetVisualDescendants().OfType<WebAttachmentImage>().ToArray();
            await Wait(() => pictures.All(image => image.IsImageLoaded));
            Check(pictures.Length == 3 && pictures.All(image => image.IsImageLoaded),
                "The full-size viewer mounts both neighbours for a middle image");
            void Swipe(double distance, ulong duration)
            {
                var pointer = new Pointer(36, PointerType.Mouse, true);
                var start = viewport.TranslatePoint(new Point(viewport.Bounds.Width * .8, 250), host)!.Value;
                var end = start + new Vector(distance, 0);
                viewport.RaiseEvent(new PointerPressedEventArgs(viewport, pointer, host, start, 1,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
                viewport.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, viewport, pointer, host, end, 1 + duration,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
                viewport.RaiseEvent(new PointerReleasedEventArgs(viewport, pointer, host, end, 2 + duration,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
            }
            Swipe(-viewport.Bounds.Width * .65, 700);
            await Wait(() => viewer.Index == 2);
            Check(viewer.Index == 2 && pictures[2].IsImageLoaded && pictures[2].IsAttachedToVisualTree(),
                "A slow half-page drag settles onto the existing next picture");
            Swipe(25, 20);
            await Wait(() => viewer.Index == 1);
            Check(viewer.Index == 1 && pictures[1].IsImageLoaded,
                "A short quick flick returns to the previous picture");
            viewer.Close();
            await viewer.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { host.Close(); }
    }
}
