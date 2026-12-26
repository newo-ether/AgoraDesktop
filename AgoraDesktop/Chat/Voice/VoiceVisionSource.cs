using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace AgoraDesktop;

// Trusted capture runs in a private environment separate from all generated HTML previews.
internal sealed partial class VoiceVisionSource : IDisposable
{
    private const string Root = "https://voice.agora.invalid/";
    private static Task<CoreWebView2Environment>? _environment;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenRegistration _registration;
    private CoreWebView2Controller? _controller;
    private Window? _preview;
    private Window? _owner;
    private bool _closed;
    private nint _hwnd;

    internal event Action? Ended;

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hwnd, out System.Drawing.Rectangle rect);

    private static Task<CoreWebView2Environment> EnvironmentAsync()
    {
        if (_environment is null or { IsFaulted: true } or { IsCanceled: true })
        {
            var options = new CoreWebView2EnvironmentOptions(
                "--disable-background-networking --disable-quic --disable-sync --disable-extensions " +
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp --proxy-server=127.0.0.1:0 " +
                "--proxy-bypass-list=<-loopback> --host-resolver-rules=\"MAP * ~NOTFOUND\"");
            _environment = CoreWebView2Environment.CreateAsync(null,
                Path.Combine(Path.GetTempPath(), "AgoraDesktop", "VoiceVision"), options);
        }
        return _environment;
    }

    internal async Task StartAsync(Window owner, bool screen, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (_closed || _preview != null) throw new InvalidOperationException();
        token.ThrowIfCancellationRequested();
        var lifetime = _lifetime.Token;
        _owner = owner;
        _registration = token.Register(() => Dispatcher.UIThread.Post(Stop));
        try
        {
            var preview = _preview = new Window
            {
                Width = 552, Height = 424, MinWidth = 372, MinHeight = 322,
                Title = UiText.Get(screen ? "Share screen" : "Camera"),
                Background = new SolidColorBrush(Role(owner, "Surface")),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                RequestedThemeVariant = owner.ActualThemeVariant, ShowInTaskbar = false
            };
            preview.Closed += (_, _) => { _preview = null; Stop(); };
            preview.Resized += (_, _) => Position();
            preview.PositionChanged += (_, _) => _controller?.NotifyParentWindowPositionChanged();
            preview.Show(owner);
            _hwnd = preview.TryGetPlatformHandle()?.Handle ?? throw new InvalidOperationException();
            var env = await EnvironmentAsync().WaitAsync(lifetime);
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            options.ProfileName = "VoiceCapture";
            var controller = await env.CreateCoreWebView2ControllerAsync(_hwnd, options);
            if (_closed) { controller.Close(); throw new OperationCanceledException(lifetime); }
            _controller = controller;
            controller.AllowExternalDrop = false;
            var surface = Role(owner, "Surface");
            controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb(surface.R, surface.G, surface.B);
            Position();
            controller.IsVisible = true;
            owner.ActualThemeVariantChanged += RefreshTheme;
            Configure(env, controller.CoreWebView2, screen, Document(owner, screen));
            controller.CoreWebView2.Navigate(Root);
            await _started.Task;
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Configure(CoreWebView2Environment env, CoreWebView2 web, bool screen, string html)
    {
        var settings = web.Settings;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreHostObjectsAllowed = false;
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
        web.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
        web.ClientCertificateRequested += (_, args) => args.Cancel = true;
        web.FrameNavigationStarting += (_, args) => args.Cancel = true;
        web.PermissionRequested += (_, args) =>
        {
            args.SavesInProfile = false;
            args.State = !_closed && !screen && web.Source == Root && args.Uri == Root &&
                args.IsUserInitiated && args.PermissionKind == CoreWebView2PermissionKind.Camera
                ? CoreWebView2PermissionState.Default : CoreWebView2PermissionState.Deny;
        };
        web.ScreenCaptureStarting += (_, args) =>
            args.Cancel = _closed || !screen || web.Source != Root || args.OriginalSourceFrameInfo?.Source != Root;
        bool navigated = false, served = false;
        web.NavigationStarting += (_, args) =>
        {
            args.Cancel = _closed || navigated || args.Uri != Root;
            if (!args.Cancel) navigated = true;
        };
        web.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess || web.Source != Root || !served) _started.TrySetException(new InvalidDataException());
        };
        web.ProcessFailed += (_, _) => Dispatcher.UIThread.Post(Stop);
        web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        web.WebResourceRequested += (_, args) =>
        {
            args.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "Cache-Control: no-store");
            if (_closed || served || args.Request.Uri != Root || args.Request.Method != "GET" ||
                args.ResourceContext != CoreWebView2WebResourceContext.Document) return;
            served = true;
            args.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html), false),
                200, "OK", Headers(screen));
        };
        web.WebMessageReceived += (_, args) =>
        {
            if (_closed || !served || args.Source != Root || web.Source != Root) return;
            switch (args.WebMessageAsJson)
            {
                case "\"ready\"": _started.TrySetResult(); break;
                case "\"ended\"": Dispatcher.UIThread.Post(Stop); break;
            }
        };
    }

    private void Position()
    {
        if (_controller != null && GetClientRect(_hwnd, out var bounds) && bounds.Width > 0 && bounds.Height > 0)
            _controller.Bounds = bounds;
    }

    internal async Task<byte[]?> SnapshotAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => SnapshotAsync(token));
        if (_closed || !_started.Task.IsCompletedSuccessfully || _controller == null) return null;
        try
        {
            var web = _controller.CoreWebView2;
            if (web.Source != Root) return null;
            var result = await web.ExecuteScriptAsync("window.currentFrame()").WaitAsync(TimeSpan.FromSeconds(3), token);
            if (_closed || result.Length > 6_000_000) return null;
            var encoded = JsonSerializer.Deserialize<string>(result);
            return string.IsNullOrEmpty(encoded) ? null : Convert.FromBase64String(encoded);
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or JsonException or FormatException or TimeoutException)
        {
            return null;
        }
    }

    private async void RefreshTheme(object? sender, EventArgs args)
    {
        if (_owner == null || _controller == null) return;
        try { await _controller.CoreWebView2.ExecuteScriptAsync(ThemeScript(_owner)); }
        catch (Exception e) when (e is COMException or InvalidOperationException) { }
    }

    private void Stop()
    {
        if (_closed) return;
        Dispose();
        Ended?.Invoke();
    }

    public void Dispose()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(Dispose); return; }
        if (_closed) return;
        _closed = true;
        _registration.Dispose();
        if (_owner != null) _owner.ActualThemeVariantChanged -= RefreshTheme;
        _owner = null;
        try { _controller?.Close(); }
        catch (Exception e) when (e is COMException or InvalidOperationException) { }
        _controller = null;
        _preview?.Close();
        _preview = null;
        // A cancelled startup must never hand control back while the camera is still live.
        _started.TrySetCanceled();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
