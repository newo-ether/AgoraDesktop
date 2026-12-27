using System;
using System.IO;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace AgoraDesktop;

// A browser per visible card, isolated from the user's normal Edge profile. Chromium's
// own network is disabled. Only synthetic responses and the bounded asset loader are used.
internal sealed class WindowsHtmlBrowser : HtmlBrowser
{
    private static Task<CoreWebView2Environment>? _environment;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HtmlPreviewResources _resources;
    private readonly bool _dark;
    private readonly System.Drawing.Color _background;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action _failure;
    private readonly Action<Uri> _external;
    private CoreWebView2Controller? _controller;
    private CoreWebView2Frame? _frame;
    private nint _host;
    private bool _navigated, _frameNavigated, _disposed;
    private System.Drawing.Rectangle _bounds;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(int style, string type, string title, int flags, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int l, int t, int r, int b, int width, int height);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    private (System.Drawing.Rectangle Bounds, int Radius)? _shape;
    internal override nint Host => _host;

    internal WindowsHtmlBrowser(nint parent, string html, Avalonia.Media.Color background, Avalonia.Media.Color foreground, bool dark, Action failure,
        Action<Uri> external, HtmlImageSet? images = null)
    {
        _dark = dark;
        static string Css(Avalonia.Media.Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _background = System.Drawing.Color.FromArgb(background.R, background.G, background.B);
        _resources = new HtmlPreviewResources(html, Css(background), Css(foreground), images: images, dark: dark);
        _failure = failure;
        _external = external;
        _host = CreateWindowEx(0, "Static", "", 0x46000000, 0, 0, 1, 1, parent, 0, 0, 0);
        if (_host == 0) throw new InvalidOperationException();
    }

    private static Task<CoreWebView2Environment> EnvironmentAsync()
    {
        if (_environment is null or { IsFaulted: true } or { IsCanceled: true })
        {
            var options = new CoreWebView2EnvironmentOptions(
                "--disable-background-networking --disable-quic --disable-sync --disable-extensions " +
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp --proxy-server=127.0.0.1:0 " +
                "--proxy-bypass-list=<-loopback> --host-resolver-rules=\"MAP * ~NOTFOUND\"");
            _environment = CoreWebView2Environment.CreateAsync(null,
                Path.Combine(Path.GetTempPath(), "AgoraDesktop", "HtmlPreview"), options);
        }
        return _environment;
    }

    public override async Task StartAsync(Action<double>? wheel)
    {
        var token = _lifetime.Token;
        var env = await EnvironmentAsync();
        Stage = "controller";
        token.ThrowIfCancellationRequested();
        var options = env.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        options.ProfileName = "Preview";
        var controller = await env.CreateCoreWebView2ControllerAsync(_host, options);
        if (_disposed) { controller.Close(); throw new OperationCanceledException(token); }
        _controller = controller;
        Stage = "settings";
        controller.IsVisible = false;
        controller.DefaultBackgroundColor = _background;
        controller.AllowExternalDrop = false;
        controller.Bounds = _bounds;
        var web = controller.CoreWebView2;
        var settings = web.Settings;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsPinchZoomEnabled = false;
        web.IsMuted = true;
        web.NewWindowRequested += (_, args) => args.Handled = true;
        web.DownloadStarting += (_, args) => args.Cancel = true;
        web.SaveAsUIShowing += (_, args) => args.Cancel = true;
        web.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        web.ScreenCaptureStarting += (_, args) => args.Cancel = true;
        web.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
        web.ClientCertificateRequested += (_, args) => args.Cancel = true;
        web.NavigationStarting += (_, args) =>
        {
            args.Cancel = _navigated || args.Uri != _resources.Root;
            if (!args.Cancel) _navigated = true;
        };
        web.FrameCreated += (_, args) =>
        {
            _frame ??= args.Frame;
            args.Frame.PermissionRequested += (_, p) => p.State = CoreWebView2PermissionState.Deny;
        };
        web.FrameNavigationStarting += (_, args) =>
        {
            args.Cancel = _frameNavigated || args.Uri != _resources.Frame;
            if (!args.Cancel) _frameNavigated = true;
            else if (ExternalLink(args.Uri, args.IsUserInitiated, args.IsRedirected) is { } link)
                Dispatcher.UIThread.Post(() => { if (!_disposed) _external(link); });
        };
        web.ProcessFailed += (_, _) => Dispatcher.UIThread.Post(() => { if (!_disposed) _failure(); });
        web.NavigationCompleted += (_, args) =>
        {
            if (args.IsSuccess && _frameNavigated) _loaded.TrySetResult();
            else _loaded.TrySetException(new InvalidDataException(UiText.Get("Preview load failed.")));
        };
        web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        web.WebResourceRequested += (_, args) => Respond(env, args, token);
        // Edge exposes a chrome.webview stub even with the host bridge disabled.
        // Hide it before page script runs. Host objects and messages stay disabled above.
        await web.AddScriptToExecuteOnDocumentCreatedAsync(
            "if(globalThis.chrome) Object.defineProperty(chrome,'webview',{value:undefined,configurable:false});");
        token.ThrowIfCancellationRequested();
        await web.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":true,\"cancel\":true}");
        await web.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia",
            _dark ? """{"features":[{"name":"prefers-color-scheme","value":"dark"}]}"""
                  : """{"features":[{"name":"prefers-color-scheme","value":"light"}]}""");
        if (wheel != null) await InstallWheelAsync(web, wheel);
        token.ThrowIfCancellationRequested();
        Stage = "navigation";
        web.Navigate(_resources.Root);
        await _loaded.Task.WaitAsync(token);
        // Enable compositing without showing or activating the parent HWND. Chromium can
        // suspend compositing indefinitely when a controller is itself marked invisible.
        Stage = "paint";
        controller.IsVisible = true;
        // A preview bitmap is only needed while the parent moves. It is not
        // a prerequisite for presenting an already navigated interactive page.
    }

    public override async Task<MemoryStream> CaptureAsync()
    {
        var image = new MemoryStream();
        try
        {
            await _controller!.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image)
                .WaitAsync(_lifetime.Token);
            if (image.Length == 0) throw new InvalidDataException();
            image.Position = 0;
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private async Task InstallWheelAsync(CoreWebView2 web, Action<double> wheel)
    {
        web.DocumentTitleChanged += (_, _) => { if (!_disposed) OnTitle(web.DocumentTitle, wheel); };
        await web.AddScriptToExecuteOnDocumentCreatedAsync(WheelScript(_resources.Root));
    }

    internal override Task WheelFixtureAsync(double delta, int y) =>
        _controller!.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
            JsonSerializer.Serialize(new { type = "mouseWheel", x = 35, y, deltaX = 0, deltaY = delta }));

    public override void Show(bool visible)
    {
        if (_controller == null || _disposed) return;
        if (Visible == visible) return;
        Visible = visible;
        ShowWindow(_host, visible ? 4 : 0);
    }

    public override void Position(Rect viewport, Rect clipped, double scale)
    {
        if (_disposed) return;
        int Pixel(double n) => (int)Math.Round(n * scale);
        var bounds = new System.Drawing.Rectangle(Pixel(viewport.X - clipped.X), Pixel(viewport.Y - clipped.Y),
            Pixel(viewport.Width), Pixel(viewport.Height));
        SetWindowPos(_host, 0, Pixel(clipped.X), Pixel(clipped.Y), Pixel(clipped.Width), Pixel(clipped.Height), 0x14);
        // The HWND paints above Avalonia's clip. Round the actual card bottom, never
        // the edge of the scrolling viewport. The header owns both top corners.
        int radius = Math.Min(Pixel(HtmlCodeCard.Radius), Math.Min(bounds.Width / 2, bounds.Height));
        if (_shape != (bounds, radius))
        {
            var region = CreateRoundRectRgn(bounds.Left, bounds.Top - radius, bounds.Right + 1,
                bounds.Bottom + 1, 2 * radius, 2 * radius);
            if (region != 0)
            {
                // Windows owns the region only after a successful call.
                if (SetWindowRgn(_host, region, true) == 0) DeleteObject(region);
                else _shape = (bounds, radius);
            }
        }
        if (_controller != null && bounds != _bounds) _controller.Bounds = bounds;
        _bounds = bounds;
    }

    internal override Task<string> EvaluateFixtureAsync(string script) =>
        _frame?.ExecuteScriptAsync(script) ?? throw new InvalidOperationException();

    private async void Respond(CoreWebView2Environment env, CoreWebView2WebResourceRequestedEventArgs args, CancellationToken token)
    {
        CoreWebView2Deferral? defer = null;
        try
        {
            // Install a denial before any asynchronous work so exceptions never fall back to the network.
            args.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "Cache-Control: no-store");
            if (_disposed || args.Request.Method != "GET") return;
            var url = args.Request.Uri;
            HtmlPreviewResources.Response? response;
            if (args.ResourceContext == CoreWebView2WebResourceContext.Document && (url == _resources.Root || url == _resources.Frame))
                response = _resources.Document(url == _resources.Root);
            else if (args.ResourceContext == CoreWebView2WebResourceContext.Image &&
                url.StartsWith(_resources.Root + "image/", StringComparison.Ordinal))
            {
                defer = args.GetDeferral();
                response = await _resources.ImageAsync(url, token);
            }
            else if (args.ResourceContext is CoreWebView2WebResourceContext.Script or CoreWebView2WebResourceContext.Stylesheet
                     or CoreWebView2WebResourceContext.Font or CoreWebView2WebResourceContext.Image)
            {
                defer = args.GetDeferral();
                response = await _resources.LoadAsync(new Uri(url), token);
            }
            else return;
            if (!_disposed && response != null)
                args.Response = env.CreateWebResourceResponse(new MemoryStream(response.Bytes, false), 200, "OK", response.Headers);
        }
        catch (Exception) { /* A cancelled, malformed or refused resource stays blocked. */ }
        finally { try { defer?.Complete(); } catch (Exception) when (_disposed) { } }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _resources.Dispose();
        try { _controller?.Close(); }
        catch (Exception e) when (e is COMException or InvalidOperationException) { }
        _controller = null; _frame = null;
        DestroyWindow(_host);
        _host = 0;
        _lifetime.Dispose();
    }
}
