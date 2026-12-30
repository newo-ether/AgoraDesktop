using System.Net;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class HtmlPreviewTests
{
    [DllImport("user32.dll")] private static extern int GetWindowRgn(nint hwnd, nint region);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern bool PtInRegion(nint region, int x, int y);
    [DllImport("gdi32.dll", EntryPoint = "DeleteObject")] private static extern bool DeleteTestRegion(nint region);

    private static void CheckPreviewClip(HtmlCanvas canvas, Window window)
    {
        if (OperatingSystem.IsLinux()) { PreviewShape.CheckPreviewShape(canvas, window); return; }
        var region = CreateRectRgn(0, 0, 1, 1);
        try
        {
            int width = (int)Math.Round(canvas.Bounds.Width * window.RenderScaling);
            int height = (int)Math.Round(canvas.Bounds.Height * window.RenderScaling);
            int radius = (int)Math.Round(24 * window.RenderScaling);
            Check(GetWindowRgn(canvas.BrowserHost, region) > 1 && PtInRegion(region, 1, 1) &&
                !PtInRegion(region, 1, height - 2) && !PtInRegion(region, width - 2, height - 2) &&
                PtInRegion(region, radius, height - 2), "The native browser follows the 24 dp card corners below its header");
        }
        finally { DeleteTestRegion(region); }
    }

    private static async Task CheckPreviewCaptureAsync()
    {
        static MemoryStream Frame()
        {
            using var bitmap = new SkiaSharp.SKBitmap(16, 8);
            bitmap.Erase(SkiaSharp.SKColors.Teal);
            using var encoded = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return new MemoryStream(encoded.ToArray(), writable: false);
        }

        var image = new Image();
        var waiting = new TaskCompletionSource<MemoryStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var first = new HtmlFrameCapture(image, () => { calls++; return waiting.Task; });
        var pending = first.RefreshAsync();
        Check(ReferenceEquals(pending, first.RefreshAsync()) && calls == 1 && !pending.IsCompleted,
            "Scrolling and closing share a browser capture and both wait for the frame");
        first.Dispose();
        using var current = new HtmlFrameCapture(image, () => Task.FromResult(Frame()));
        await current.RefreshAsync().WaitAsync(Limit);
        var active = image.Source;
        Check(active != null, "Replacement browser publishes its own decoded frame");
        var late = Frame();
        waiting.SetResult(late);
        await pending.WaitAsync(Limit);
        first.Dispose();
        Check(!late.CanRead && ReferenceEquals(image.Source, active),
            "A late capture closes its stream without repainting the replacement browser");
        current.Dispose();
        Check(image.Source == null, "Retiring the current browser releases the frame");
    }

    public static async Task CheckHtmlPreviewAsync()
    {
        await CheckPreviewCaptureAsync();
        await CheckPreviewAssetsAsync();
        var view = new MarkdownView { AllowHtmlPreview = true };
        var viewer = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var window = new Window { Width = 440, Height = 550, ShowInTaskbar = false, Content = viewer,
            RequestedThemeVariant = ThemeVariant.Dark };
        window.Resources["Surface"] = new SolidColorBrush(Color.Parse("#102132"));
        window.Resources["OnSurface"] = new SolidColorBrush(Color.Parse("#F0E1D2"));
        window.Show();
        window.Activate();
        try
        {
            async Task Render(string value, bool live = false)
            {
                view.Update(value, live);
                await view.RenderCompletion;
                window.UpdateLayout();
            }
            T? Child<T>(string name) where T : Control =>
                view.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
            Button? Action(string name) => Child<Button>("Html" + name);
            HtmlCanvas? Canvas() => Child<HtmlCanvas>("HtmlPreviewCanvas");
            async Task<HtmlCanvas> Loaded()
            {
                var canvas = Canvas() ?? throw new InvalidDataException("No HTML canvas");
                var start = Environment.TickCount64;
                var restoredFocus = false;
                while (!canvas.Ready && canvas.Failure == null && Environment.TickCount64 - start < 24000)
                {
                    // Closing an HWND during Reload can deliver Deactivated after Reload returns.
                    // Verify the inactive card was retired before restoring the test window once.
                    if (!window.IsActive && !restoredFocus)
                    {
                        restoredFocus = true;
                        await ExpectWindowAsync(() => !canvas.Hosting || window.IsActive,
                            "Interrupted load releases its browser while inactive");
                        if (!window.IsActive)
                            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.Activate,
                                Avalonia.Threading.DispatcherPriority.Loaded);
                        await ExpectWindowAsync(() => window.IsActive, "Preview test host has focus");
                    }
                    await Task.Delay(20);
                }
                Check(canvas.Ready, $"WebView renders HTML ({canvas.Failure ?? "no error"}, active {window.IsActive}, hosted {canvas.Hosting})");
                return canvas;
            }
            const string html = "<main id='label'>before</main><script>document.querySelector('#label').textContent='after'</script>";
            await Render("~~~cs\nint size;\n~~~");
            view.SetDisplayOptions(new(CodeBlockFontSizeSp: 20));
            await view.RenderCompletion;
            window.UpdateLayout();
            Check(Child<SearchableTextBlock>("MarkdownCode") is { FontSize: 20, LineHeight: > 31 and < 33 }, "Code font and line height update in place");
            view.SetDisplayOptions(new());
            await view.RenderCompletion;
            window.UpdateLayout();
            Check(Child<SearchableTextBlock>("MarkdownCode") is { FontSize: 14, LineHeight: 22 }, "Default code metrics restored");
            foreach (string language in new[] { "html", "csharp", "html-preview" })
            {
                foreach (int count in new[] { 1, 2, 14, 30 })
                {
                    var lines = string.Join("\n", Enumerable.Range(1, count).Select(i => $"<div>line {i}</div>"));
                    await Render($"~~~{language}\n{lines}", true);
                    var body = Child<SearchableTextBlock>("MarkdownCode");
                    Check(body?.Text == lines && body.Bounds.Height >= count * 20 &&
                        Child<Border>("MarkdownCodeBlock")!.Margin.Bottom < 16 && Canvas() == null,
                        $"Live {language} fence renders {count} lines without blank tail");
                }
            }
            string start = "~~~html-preview\n" + html;
            await Render(start);
            Check(Canvas() == null && Action("Run") == null, "Unclosed HTML never runs");
            await Render(start + "\n~~~", true);
            Check(Canvas() == null, "Live closing fence requires a complete line");
            await Render(start + "\n~~~\n", true);
            var loaded = await Loaded();
            Check(loaded.Bounds.Height == 360, "Inline HTML uses a fixed viewport");
            CheckPreviewClip(loaded, window);
            Check(await loaded.EvaluateFixtureAsync("document.querySelector('#label').textContent") == "\"after\"",
                "Generated inline JavaScript executes");
            Check(await loaded.EvaluateFixtureAsync("self.origin") == "\"null\"", "Frame has an opaque origin");
            Check(await loaded.EvaluateFixtureAsync(
                "document.featurePolicy ? ['camera','microphone','display-capture'].every(k=>!document.featurePolicy.allowsFeature(k)) : " +
                "typeof navigator.mediaDevices?.getUserMedia !== 'function' && typeof navigator.mediaDevices?.getDisplayMedia !== 'function'") == "true",
                "Generated previews never inherit voice chat capture permissions");
            Check(await loaded.EvaluateFixtureAsync("(()=>{try{void parent.document;return false}catch{return true}})()") == "true",
                "Frame has no access to the parent document");
            Check(await loaded.EvaluateFixtureAsync("(()=>{try{void localStorage;return false}catch{return true}})()") == "true",
                "Generated content cannot access storage");
            Check(await loaded.EvaluateFixtureAsync("typeof window.chrome?.webview?.postMessage") == "\"undefined\"",
                "Generated content has no WebView host messaging");
            Check(await loaded.EvaluateFixtureAsync("(()=>{try{return window.open('about:blank')===null}catch{return true}})()") == "true",
                "Sandbox blocks popups");
            await loaded.EvaluateFixtureAsync("fetch('https://not-a-service.invalid/').catch(()=>window.blocked=true);void 0");
            await Task.Delay(120);
            Check(await loaded.EvaluateFixtureAsync("window.blocked") == "true", "CSP rejects script fetch");
            Check(await loaded.EvaluateFixtureAsync("innerHeight > 0") == "true", "Sandbox frame has a viewport");
            await Render(start + "\n~~~\n\n" + string.Join("\n\n", Enumerable.Repeat("tail", 64)), true);
            Check(ReferenceEquals(Canvas(), loaded) && loaded.Ready, "Appending Markdown retains the running card");
            await ExpectWindowAsync(() => loaded.Live && loaded.HasStill,
                "An inline preview has a frame for in-tree scrolling");
            await loaded.EvaluateFixtureAsync("""
                document.body.innerHTML="<div id='box' style='height:130px;overflow-y:auto'><div style='height:600px'>Nested</div></div>";
                window.stateBeforeScroll=17
                """);
            await Task.Delay(100);
            await loaded.WheelFixtureAsync(100);
            await Task.Delay(340);
            Check(await loaded.EvaluateFixtureAsync("document.querySelector('#box').scrollTop>0") == "true" &&
                viewer.Offset.Y == 0, "Scrollable HTML owns the wheel before reaching its edge");
            await loaded.EvaluateFixtureAsync("document.querySelector('#box').scrollTop=600");
            await Task.Delay(80);
            await loaded.WheelFixtureAsync(100);
            for (int i = 0; i < 60 && viewer.Offset.Y == 0; i++) await Task.Delay(16);
            window.UpdateLayout();
            Check(viewer.Offset.Y > 0 && !loaded.Live && loaded.HasStill,
                $"Wheel at the HTML edge moves chat with an in-tree frame (offset {viewer.Offset.Y}, live {loaded.Live})");
            for (int i = 0; i < 60 && !loaded.Live; i++) await Task.Delay(16);
            Check(loaded.Live && await loaded.EvaluateFixtureAsync("window.stateBeforeScroll") == "17",
                "Live preview resumes without losing script state");
            var before = viewer.Offset.Y;
            await loaded.EvaluateFixtureAsync("dispatchEvent(new WheelEvent('wheel',{deltaY:100}))");
            await Task.Delay(120);
            Check(viewer.Offset.Y == before, "Generated wheel events cannot scroll chat");
            await loaded.EvaluateFixtureAsync("document.body.innerHTML='flat';void 0");
            await loaded.WheelFixtureAsync(-100, 200);
            for (int i = 0; i < 60 && viewer.Offset.Y == before; i++) await Task.Delay(16);
            Check(viewer.Offset.Y < before, "Short HTML hands upward scrolling back to chat");
            viewer.Offset = new Vector(0, 900);
            window.UpdateLayout();
            await Task.Delay(80);
            Check(!loaded.Hosting, "Offscreen card releases its WebView");
            viewer.Offset = default;
            view.HtmlSearchActive = true;
            window.UpdateLayout();
            Check(Canvas() == null && Action("Run") is { IsEnabled: false } &&
                Child<SearchableTextBlock>("MarkdownCode")?.Text == html, "Search forces source and disables Run");
            view.HtmlSearchActive = false;
            await Render("~~~html\n" + html + "\n~~~");
            Check(Canvas() == null && Action("Run") is { IsEnabled: true }, "Plain HTML requires explicit Run");
            Action("Run")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var manual = await Loaded();
            await manual.EvaluateFixtureAsync("window.interaction=42");
            manual.Reload();
            manual = await Loaded();
            Check(await manual.EvaluateFixtureAsync("typeof window.interaction") == "\"undefined\"", "Reload replaces the browsing context");
            Action("FullScreen")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(120);
            var dialog = window.OwnedWindows.Single();
            var fullscreen = dialog.GetVisualDescendants().OfType<HtmlCanvas>().Single();
            Console.WriteLine($"Fullscreen {dialog.ClientSize} bounds {fullscreen.Bounds} active {dialog.IsActive} visible {fullscreen.IsEffectivelyVisible} showing {fullscreen.Hosting}");
            var since = Environment.TickCount64;
            while (!fullscreen.Ready && fullscreen.Failure == null && Environment.TickCount64 - since < 23500)
                await Task.Delay(25);
            Check(fullscreen.Ready && !manual.Hosting,
                $"Fullscreen replaces the inline browser (active={dialog.IsActive}, hosted={fullscreen.Hosting}, inline={manual.Hosting}, error={fullscreen.Failure})");
            CheckPreviewClip(fullscreen, dialog);
            Check(dialog.Content is Border { ClipToBounds: true } shell && shell.CornerRadius == new CornerRadius(24)
                && shell.Margin == new Thickness(8), "Fullscreen uses the inset rounded code surface");
            var commands = dialog.GetVisualDescendants().OfType<Button>().Select(b => b.Name).ToArray();
            Check(commands.SequenceEqual(["HtmlReload", "HtmlSaveHTML", "HtmlClose"]), "Fullscreen only offers reload, save and close");
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "HtmlClose")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            manual = await Loaded();
            Check(!fullscreen.Hosting, "Closing fullscreen returns to inline preview");
            Check(manual.Live && await manual.EvaluateFixtureAsync("document.querySelector('#label').textContent") == "\"after\"",
                "Closing fullscreen restores the inline document without forced activation");
            // Exercise the same callback as a transient WebView2 process failure.
            manual.BrowserFailed();
            await Loaded();
            Check(manual.Live, "Inline browser retries a transient failure");
            manual.BrowserFailed();
            Check(!manual.Hosting, "Repeated failure is bounded during one visible lifetime");
            Action("FullScreen")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var second = window.OwnedWindows.Single();
            var next = second.GetVisualDescendants().OfType<HtmlCanvas>().Single();
            await CheckPreviewTheme(next, true);
            window.RequestedThemeVariant = ThemeVariant.Light;
            await CheckPreviewTheme(next, false);
            window.RequestedThemeVariant = ThemeVariant.Dark;
            await CheckPreviewTheme(next, true);
            second.Close();
            await CheckPreviewTheme(await Loaded(), true);
            // Keep a second test window available for focus transfer. Minimizing the last
            // window can hand foreground ownership to an unrelated process on Windows.
            static async Task ExpectWindowAsync(Func<bool> condition, string label)
            {
                long start = Environment.TickCount64;
                while (!condition() && Environment.TickCount64 - start < 3000) await Task.Delay(20);
                Check(condition(), label);
            }
            var sibling = new Window { Width = 240, Height = 140, ShowInTaskbar = false };
            try
            {
                // A reload can race deactivation while the replacement browser is starting.
                // The old page must stay retired and the new document needs an active owner.
                await manual.EvaluateFixtureAsync("window.beforeDeactivate = 42");
                manual.Reload();
                // An owned dialog transfers focus and returns it on close. Activate() on a
                // non-activating sibling can be ignored by the window manager.
                Check(manual.Hosting && !manual.Ready, "Replacement browser is starting before the focus transfer");
                var transfer = sibling.ShowDialog(window);
                await ExpectWindowAsync(() => sibling.IsActive && !window.IsActive && !manual.Hosting,
                    "Focus transfer retires the in-flight browser");
                manual.Reload();
                window.UpdateLayout();
                Check(!manual.Hosting && !manual.Ready, "Reload while inactive waits for activation");
                sibling.Close();
                await transfer;
                await ExpectWindowAsync(() => window.IsActive, "Reload regains its active owner");
                manual = await Loaded();
                Check(await manual.EvaluateFixtureAsync("typeof window.beforeDeactivate") == "\"undefined\"",
                    "Reactivate shows a fresh document after an interrupted reload");
                window.WindowState = WindowState.Minimized;
                await ExpectWindowAsync(() => window.WindowState == WindowState.Minimized && !manual.Hosting,
                    "Minimizing the chat releases the browser");
                sibling = new Window { Width = 240, Height = 140, ShowInTaskbar = false };
                var restore = sibling.ShowDialog(window);
                await ExpectWindowAsync(() => sibling.IsActive && !window.IsActive && !manual.Hosting,
                    "Minimized preview remains retired when the other window activates");
                window.WindowState = WindowState.Normal;
                sibling.Close();
                await restore;
                await ExpectWindowAsync(() => window.WindowState == WindowState.Normal && window.IsActive,
                    "Restored preview window receives focus");
                await CheckPreviewTheme(await Loaded(), true);
            }
            finally
            {
                if (sibling.IsVisible) sibling.Close();
            }
            window.RequestedThemeVariant = ThemeVariant.Light;
            // Closing the secondary top-level and replacing the theme can retire the HWND.
            // Wait for the owning window and its replacement document before sampling colors.
            await CheckPreviewTheme(await Loaded(), false);
            Action("Source")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Canvas() == null && !manual.Hosting, "Source releases the active browser");
            await Render(start + "\n~~~", true);
            await Render(start + "\n~~~");
            Check(Canvas() != null, "Settlement admits a complete fence without trailing newline");
            await Render("~~~html-preview\n" + new string('a', HtmlPreviewResources.MaxSource+1) + "\n~~~");
            Check(Canvas() is { Hosting: false, Failure: not null } && Action("Source")!.IsVisible,
                "Over-budget preview remains recoverable as source");
        }
        finally { window.Close(); }
    }

    private sealed class PreviewHandler : HttpMessageHandler
    {
        public int Count;
        public HttpStatusCode Code = HttpStatusCode.OK;
        public string Mime = "application/javascript";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return Task.FromResult(new HttpResponseMessage(Code) { Content = new StringContent("script", null, Mime) });
        }
    }

    private static async Task CheckPreviewTheme(HtmlCanvas canvas, bool dark)
    {
        const string script = """
            [getComputedStyle(document.body).backgroundColor, getComputedStyle(document.body).color,
             matchMedia('(prefers-color-scheme: dark)').matches, document.getElementById('label').textContent].join('|')
            """;
        var start = Environment.TickCount64;
        string actual = "inactive";
        var restoredFocus = false;
        do
        {
            await Task.Delay(60);
            if (!restoredFocus && !canvas.Hosting &&
                TopLevel.GetTopLevel(canvas) is Window { IsActive: false, WindowState: WindowState.Normal } owner)
            {
                // A theme change recreates the native host after this loop can already have started.
                restoredFocus = true;
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(owner.Activate,
                    Avalonia.Threading.DispatcherPriority.Loaded);
            }
            if (!canvas.Live || !canvas.Ready) continue;
            actual = await canvas.EvaluateFixtureAsync(script);
            if (actual == $"\"rgb(16, 33, 50)|rgb(240, 225, 210)|{(dark ? "true" : "false")}|after\"") break;
        } while (canvas.Failure == null && Environment.TickCount64 - start < 8500);
        Check(actual == $"\"rgb(16, 33, 50)|rgb(240, 225, 210)|{(dark ? "true" : "false")}|after\"",
            $"Preview paints using the owner palette and dark={dark} ({actual}, {canvas.Failure}, " +
            $"active={(TopLevel.GetTopLevel(canvas) as Window)?.IsActive}, hosted={canvas.Hosting}, ready={canvas.Ready})");
    }

    private static async Task CheckPreviewAssetsAsync()
    {
        var handler = new PreviewHandler();
        Check(HtmlBrowser.ExternalLink("https://example.org", true, false) != null &&
            HtmlBrowser.ExternalLink("https://example.org", false, false) == null &&
            HtmlBrowser.ExternalLink("https://example.org", true, true) == null &&
            HtmlBrowser.ExternalLink("https://user@example.org", true, false) == null &&
            HtmlBrowser.ExternalLink("https://card.invalid/frame", true, false) == null &&
            HtmlBrowser.ExternalLink("file:///c:/test.html", true, false) == null,
            "Only explicit HTTP(S) links can leave the preview");
        using var resources = new HtmlPreviewResources("", "#fff", "#000", handler);
        var uri = new Uri("https://cdn.jsdelivr.net/npm/example/index.js");
        Check(await resources.LoadAsync(uri, default) != null, "Allowed script response passes bounded loader");
        handler.Code = HttpStatusCode.Redirect;
        Check(await resources.LoadAsync(uri, default) == null, "Redirect is rejected");
        handler.Code = HttpStatusCode.OK;
        handler.Mime = "text/html";
        Check(await resources.LoadAsync(uri, default) == null, "Script content type is checked");
        foreach (string denied in new[] { "file:///test.js", "https://unpkg.com:444/test.js", "https://unpkg.com/test.js?token",
            "https://user@unpkg.com/test.js", "https://unpkg.com/test.htm", "http://unpkg.com/test.js", "https://localhost/test.js" })
            Check(!HtmlPreviewResources.Allowed(new Uri(denied)), "Blocked HTML resource " + denied);
        Check(new[] { "127.0.0.1", "::1", "169.254.0.1", "10.0.0.1", "192.168.1.2", "::ffff:127.0.0.1", "fd00::1" }
            .All(ip => !HtmlPreviewResources.Public(IPAddress.Parse(ip))), "HTML network rejects private destinations");
        handler.Mime = "application/javascript";
        for (int i = 0; i < 125; i++) await resources.LoadAsync(uri, default);
        Check(await resources.LoadAsync(uri, default) == null && handler.Count == 128, "Refused responses count against request budget");
    }
}
