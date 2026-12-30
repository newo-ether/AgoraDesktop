using System.Text.Json;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using SkiaSharp;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class MarkdownMediaTests
{
    private static async Task CheckUserVideoTileAsync(string root)
    {
        string clip = Path.Combine(root, "poster.mp4");
        using var generate = DesktopMediaPlayer.Start("ffmpeg", ["-nostdin", "-v", "error", "-f", "lavfi",
            "-i", "color=c=blue:s=96x96:d=1", "-codec:v", "mpeg4", clip]);
        await generate.WaitForExitAsync();
        Check(generate.ExitCode == 0, "Generated a local video fixture");
        MessageAttachment Parse(bool missing)
        {
            var attachmentMeta = JsonSerializer.Serialize(new
            {
                items = new[] { new { type = "video", storage = "app_private", file_name = "clip.mp4",
                    originalUri = missing ? null : clip, unavailable = missing } }
            });
            var payload = JsonSerializer.Serialize(new { syncHistory = true, attachmentMeta });
            return MessageAttachments.Read(new StoredMessage("video", "chat", null, "legacy", 0,
                StoredMessageRole.User, StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(payload))).Single();
        }
        Check(Parse(false) is { VideoPath: not null, Type: "video", Unavailable: false } &&
            Parse(true) is { VideoSlot: 0, Unavailable: true }, "No-frame and historical sandbox attachments retain their video identity");
        int pulls = 0, opens = 0;
        var tile = new UserVideoTile("clip.mp4", root, true,
            (cached, _) => Task.FromResult<string?>(cached || ++pulls == 1 ? null : clip),
            path => { if (path == clip) opens++; return Task.CompletedTask; });
        var host = new Window { Content = tile, Width = 240, Height = 160, ShowInTaskbar = false };
        host.Show();
        try
        {
            Check(pulls == 0, "Mount never requests a video");
            void ClickTile() => tile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ClickTile();
            Check(pulls == 1 && tile.IsEnabled && opens == 0, "Missing original remains retryable");
            ClickTile();
            var image = tile.GetVisualDescendants().OfType<Image>().Single();
            for (int i = 0; i < 200 && image.Source == null; i++) await Task.Delay(25);
            Check(image.Source != null && opens == 1 && pulls == 2, "Fetched video decodes a poster and opens the original");
            ClickTile();
            Check(pulls == 2 && opens == 2, "Replay uses the cached video");
        }
        finally { host.Close(); }

        await CheckVideoOwnershipAsync(root, clip);
    }

    private static async Task CheckVideoOwnershipAsync(string root, string clip)
    {
        var requests = new List<(bool Cached, CancellationToken Token, TaskCompletionSource<string?> Result)>();
        var opened = new List<string>();
        var tile = new UserVideoTile("clip.mp4", root, true, (cached, token) =>
        {
            var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Add((cached, token, result));
            return result.Task;
        }, path => { opened.Add(path); return Task.CompletedTask; });
        var host = new Window { Content = tile, Width = 240, Height = 160, ShowInTaskbar = false };
        host.Show();
        try
        {
            void Click() => tile.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Click();
            Click();
            Check(requests.Count == 2 && requests[0].Cached && !requests[1].Cached &&
                requests[0].Token.IsCancellationRequested && !requests[1].Token.IsCancellationRequested,
                "A single explicit pull supersedes the cache lookup, ignoring duplicate clicks");
            host.Content = null;
            Check(requests[1].Token.IsCancellationRequested, "Detaching cancels the active video pull");
            host.Content = tile;
            host.UpdateLayout();
            Click();
            Check(requests.Count == 4, "A remounted video tile starts a new request");
            requests[0].Result.SetResult(null);
            requests[1].Result.SetResult(clip);
            requests[2].Result.SetResult(Path.Combine(root, "previous.mp4"));
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(static () => { }, Avalonia.Threading.DispatcherPriority.Background);
            Check(!tile.IsEnabled && opened.Count == 0, "Neither a stale transfer nor the current late cache result can claim the click");
            requests[3].Result.SetResult(clip);
            var image = tile.GetVisualDescendants().OfType<Image>().Single();
            for (int i = 0; i < 200 && image.Source == null; i++) await Task.Delay(25);
            Check(image.Source != null && opened.SequenceEqual([clip]) && tile.IsEnabled,
                "Playback and the poster belong to the explicitly fetched path");
        }
        finally { host.Close(); }
    }

    private static void CheckAttachmentRoots(DirectoryInfo temp, string root)
    {
        string file = Path.Combine(root, "readme.txt");
        File.WriteAllText(file, "attached text");
        var meta = JsonSerializer.Serialize(new { items = new[] { new { type = "file", originalUri = file, storage = "app_private" } } });
        StoredMessage[] branch = [new("u", "c", null, "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
            payload: new JsonObjectPayload(JsonSerializer.Serialize(new { attachmentMeta = meta })))];
        Check(MessageAttachments.FindMarkdownAttachment(temp.FullName, file, branch)?.Text == "attached text" &&
            MessageAttachments.FindMarkdownAttachment(temp.FullName, file, []) == null,
            "A local text link requires a file reference on this branch");

        bool CanOpen(string path)
        {
            try { using var stream = MessageAttachments.OpenOwned(path, root); return stream.CanRead; }
            catch (IOException) { return false; }
        }
        string other = Path.Combine(temp.CreateSubdirectory("media-other").FullName, "readme.txt");
        File.WriteAllText(other, "unrelated");
        Check(!CanOpen(other) && !CanOpen(Path.Combine(root, "..", "media-other", "readme.txt")),
            "A sibling sharing a path prefix is never part of the managed media directory");
        string alternate = Path.Combine(temp.CreateSubdirectory("MEDIA").FullName, "case.txt");
        File.WriteAllText(alternate, "case");
        Check(CanOpen(alternate) == OperatingSystem.IsWindows(), "Managed directory case follows the platform contract");
    }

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
            Check(MessageAttachments.FindMarkdownAttachment(temp.FullName, file, branch)?.Path == file &&
                MessageAttachments.FindMarkdownAttachment(temp.FullName, file, []) == null &&
                MessageAttachments.FindMarkdownAttachment(temp.FullName, Path.Combine(root, "unrelated.png"), branch) == null,
                "Only a managed picture already on the branch opens from a bare path");
            CheckAttachmentRoots(temp, root);
            await CheckUserVideoTileAsync(root);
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
            (i, url, token) =>
            {
                requests.Add(i);
                if (url.EndsWith("/retry.png") && attempts++ == 0) return Task.FromResult<string?>(null);
                return i == 0 ? first.Task : second.Task;
            },
            (items, index) => { gallery = (items.Length, index); return Task.CompletedTask; },
            (link, token) => { opened.Add(link); return Task.FromResult(true); }));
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
            SearchableTextBlock[] Texts() => view.GetVisualDescendants().OfType<SearchableTextBlock>().ToArray();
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
            AttachmentPreviewImage Preview() => Slots()[0].GetVisualDescendants().OfType<AttachmentPreviewImage>().Single();
            Check(requests.SequenceEqual([0, 1]) && initial.Length == 3 &&
                Preview().Bounds.Size == initial[1].Size &&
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
            var preview = Preview();
            var icon = preview.Children.OfType<MaterialIcon>().Single(x => x.Name == "AttachmentFailedIcon");
            var image = preview.Children.OfType<Image>().Single();
            Check(preview.Bounds.Size == broken[1].Size && preview.Bounds.Height == Math.Min(300, view.Bounds.Width) &&
                image.Bounds.Height == preview.Bounds.Height && icon.Bounds.Height == 32,
                $"{width}px missing picture keeps the entire viewport (slot {broken[1].Size}, preview {preview.Bounds.Size}, image {image.Bounds.Size}, icon {icon.Bounds.Size})");
            Check(icon.Foreground is Avalonia.Media.ISolidColorBrush ink && ink.Color == Avalonia.Media.Colors.Gray,
                $"{width}px missing picture has a neutral gray icon");
            Slots()[0].GetVisualDescendants().OfType<Button>().Single()
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Wait(() => Slots()[0].LoadedPath != null);
            Check(attempts == 2 && Slots()[0].LoadedPath == file && broken.SequenceEqual(Layout()) &&
                Preview().Bounds.Size == broken[1].Size && !Preview().Children.OfType<MaterialIcon>().Any(),
                "Retry loads a real image without changing the reserved rectangle");

            await Render("![clip](/home/agora/demo.mp4)\n\n" + picture +
                "\n\n/home/agora/two.mp4\n\n[three](C:/media/clip.webm)\n\n`/home/agora/code.mp4`");
            var videos = view.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "MarkdownVideo").ToArray();
            Check(videos.Length == 3 && videos.All(b => b.Bounds.Width > 0 &&
                Math.Abs(b.Bounds.Width * 9 / 16 - b.Bounds.Height) < 2) && requests.Last() == 0 && Slots().Length == 1,
                $"{width}px video cards preserve 16:9 and picture ordinal [{string.Join(", ", videos.Select(v => v.Bounds))}]");
            videos[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Check(opened.SequenceEqual(["/home/agora/demo.mp4"]), "Only playback requests the original video");
            opened.Clear();
            void Tap(SearchableTextBlock text, bool drag = false, int index = 0)
            {
                host.UpdateLayout();
                var pointer = new Pointer(35, PointerType.Mouse, true);
                var point = text.TranslatePoint(text.TextLayout.HitTestTextPosition(index).Center, host)!.Value;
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

            const string wiki = "https://example.org/Foo_(bar)";
            const string query = "https://example.org/k?x=1&y=2";
            string prose = $"参见（{wiki}），{query}。";
            foreach (bool stream in new[] { true, false })
            {
                opened.Clear();
                await Render(prose, stream);
                var line = Texts().Single();
                Tap(line, index: prose.IndexOf("Foo", StringComparison.Ordinal));
                Tap(line, index: prose.IndexOf('）'));
                Tap(line, index: prose.IndexOf('&'));
                Tap(line, index: prose.IndexOf('。'));
                Check(line.Inlines!.Text == prose && opened.SequenceEqual([wiki, query]),
                    $"{width}px streaming={stream} CJK punctuation is visible but outside both link targets [{string.Join(", ", opened)}]");
            }
            opened.Clear();
            await Render("**https://example.org**正文\n\n[https://label.org](https://target.org/ok。)\n\n" +
                "[https://example.org/z]\n\nWWW.example.org！\n\nhttp://localhost:8080\n\n" +
                "\u0060https://example.org/code\u0060\n\n[https://label.org](javascript:alert)\n\nhttps://a@b.com");
            foreach (var line in Texts()) Tap(line, index: 2);
            Check(opened.SequenceEqual(["https://example.org", "https://target.org/ok", "https://example.org/z",
                "http://WWW.example.org", "http://localhost:8080"]),
                $"Emphasis, explicit destinations, brackets and WWW preserve link ownership and exclusions [{string.Join(", ", opened)}]");

            await CheckMediaRemountAsync(host, view, file, root, opened);

            var pictureItem = new MessageAttachment(file, "image", "image", false);
            var viewer = new AttachmentViewer([pictureItem, pictureItem, pictureItem], 1, root, width < 300, true);
            host.Content = viewer;
            host.UpdateLayout();
            var viewport = viewer.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "AttachmentImageViewport");
            var pictures = viewport.GetVisualDescendants().OfType<AttachmentPreviewImage>().ToArray();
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
            var anchor = new Point(105, 100);
            Check(viewer.WheelZoom(1, anchor) && viewer.WheelZoom(1, anchor), "image accepts accumulated wheel input");
            Check(width < 300 || viewer.Zoom == 1, "wheel waits for animation frame");
            await Wait(() => Math.Abs(viewer.Zoom - 1.44) < .00001);
            Check(Math.Abs(viewer.Zoom - 1.44) < .00001, "two wheel notches land on accumulated target");
            viewer.ToggleZoom(anchor);
            await Wait(() => viewer.Zoom == 1);
            viewer.ToggleZoom(anchor);
            await Wait(() => viewer.Zoom == 3);
            Check(viewer.Zoom == 3 && pictures[1].IsAttachedToVisualTree(), "double-click zoom reuses decoded bitmap");
            viewer.Close();
            await viewer.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { host.Close(); }
    }

    private static async Task CheckMediaRemountAsync(Window host, MarkdownView view, string file, string root, List<string> opened)
    {
        var images = new List<(CancellationToken Token, TaskCompletionSource<string?> Result)>();
        var posters = new List<(CancellationToken Token, TaskCompletionSource<string?> Result)>();
        var plays = new List<(CancellationToken Token, TaskCompletionSource<bool> Result)>();
        Task<T> Begin<T>(List<(CancellationToken Token, TaskCompletionSource<T> Result)> list, CancellationToken token)
        {
            var request = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            list.Add((token, request));
            return request.Task;
        }
        static void ClickButton(Button button) =>
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var binding = new MarkdownMediaBinding(root, "c", "m", "answer", 0, true,
            (_, _, token) => Begin(images, token), (_, _) => Task.CompletedTask,
            (_, token) => Begin(plays, token), (_, token) => Begin(posters, token)) { Epoch = 1, Run = "first" };
        const string input = "![local](/home/agora/fixture.mp4)\n\n![web](https://example.org/movie.mp4)\n\n![image](https://example.org/p.png)";
        view.SetMedia(binding);
        view.Update(input);
        await view.RenderCompletion;
        host.UpdateLayout();
        var buttons = view.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "MarkdownVideo").ToArray();
        Check(buttons.Length == 2 && images.Count == 1 && posters.Count == 1,
            "Remote video never requests a local poster");
        opened.Clear();
        ClickButton(buttons[1]);
        Check(opened.SequenceEqual(["https://example.org/movie.mp4"]) && plays.Count == 0,
            "An HTTPS video stays on the external link path");
        ClickButton(buttons[0]);
        var body = host.Content;
        host.Content = null;
        host.UpdateLayout();
        Check(images[0].Token.IsCancellationRequested && posters[0].Token.IsCancellationRequested &&
            plays[0].Token.IsCancellationRequested, "Detaching cancels the three media consumers");
        host.Content = body;
        host.UpdateLayout();
        ClickButton(buttons[0]);
        Check(images.Count == 2 && posters.Count == 2 && plays.Count == 2,
            "Remounting the same controls starts a fresh visit");
        images[0].Result.SetResult(file);
        posters[0].Result.SetResult(file);
        plays[0].Result.SetResult(true);
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(static () => { }, Avalonia.Threading.DispatcherPriority.Background);
        Check(!buttons[0].GetVisualDescendants().OfType<AttachmentPreviewImage>().Any() &&
            buttons[0].GetVisualDescendants().OfType<MaterialCircularProgress>().Any(p => p.IsVisible),
            "A late poster or play completion cannot change the current video");
        view.SetMedia(binding with { Epoch = 2 });
        view.Update(input);
        await view.RenderCompletion;
        host.UpdateLayout();
        Check(images[1].Token.IsCancellationRequested && posters[1].Token.IsCancellationRequested &&
            plays[1].Token.IsCancellationRequested && images.Count == 3 && posters.Count == 3,
            "Reopening the same conversation and message replaces its media owner");
        ClickButton(buttons[0]);
        Check(plays.Count == 2, "Detached video cannot start playback");
        images[1].Result.SetResult(file);
        posters[1].Result.SetResult(file);
        plays[1].Result.SetResult(true);
        images[2].Result.SetResult(file);
        posters[2].Result.SetResult(file);
        for (int i = 0; i < 150 && view.GetVisualDescendants().OfType<AttachmentPreviewImage>()
            .Count(image => image.IsImageLoaded) != 2; i++) await Task.Delay(20);
        Check(view.GetVisualDescendants().OfType<AttachmentPreviewImage>().Count(image => image.IsImageLoaded) == 2,
            "The active picture and poster decode normally after replacement");
        view.SetMedia(binding with { Epoch = 2 });
        view.Update(input + "\n\nAn appended paragraph", true);
        await view.RenderCompletion;
        Check(images.Count == 3 && posters.Count == 3, "A streaming suffix does not restart unchanged media");
    }
}
