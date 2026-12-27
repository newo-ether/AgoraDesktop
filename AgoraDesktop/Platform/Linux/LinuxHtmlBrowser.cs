using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// The helper owns an ephemeral WebKitGTK context and an X11 child. It never
// accepts commands from HTML. Requests come only from registered URI schemes.
// Real HTTPS retrieval and image authorization stay in the shared policy.
internal sealed class LinuxHtmlBrowser : HtmlBrowser
{
    private readonly Process _process;
    private readonly HtmlPreviewResources _resources;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<string> _send = Channel.CreateBounded<string>(128);
    private readonly Dictionary<int, TaskCompletionSource<string>> _pending = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action _failure;
    private readonly Action<Uri> _external;
    private readonly string _root;
    private Action<double>? _wheel;
    private nint _host;
    private int _next;
    private bool _disposed, _failed;
    internal override nint Host => _host;
    internal static bool EnableFixtures { get; set; }

    internal LinuxHtmlBrowser(nint parent, string html, Color background, Color foreground, bool dark, Action failure,
        Action<Uri> external, HtmlImageSet? images)
    {
        static string Css(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _failure = failure;
        _external = external;
        _resources = new HtmlPreviewResources(html, Css(background), Css(foreground), dark: dark, images: images);
        _root = "agoraview://" + _resources.Root["https://".Length..];
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "agora-preview"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.Environment["GDK_BACKEND"] = "x11";
        start.Environment["GDK_SCALE"] = "1";
        start.Environment.Remove("WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS");
        start.Environment.Remove("WEBKIT_INSPECTOR_SERVER");
        start.Environment.Remove("WEBKIT_INSPECTOR_HTTP_SERVER");
        start.ArgumentList.Add(parent.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(_root);
        start.ArgumentList.Add(Css(background));
        start.ArgumentList.Add(dark ? "1" : "0");
        if (EnableFixtures) start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "fixture-extension"));
        try { _process = Process.Start(start) ?? throw new IOException(); }
        catch { _resources.Dispose(); _stop.Dispose(); throw; }
        _ = ReceiveAsync(_stop.Token);
        _ = WriteAsync(_stop.Token);
    }

    public override async Task StartAsync(Action<double>? wheel)
    {
        _wheel = wheel;
        Stage = "navigation";
        Send("start " + Encode(wheel == null ? "void 0" : WheelScript("*")));
        await _ready.Task;
        Stage = "paint";
    }

    private static string Encode(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
    private static string Decode(string s) => Encoding.UTF8.GetString(Convert.FromBase64String(s));

    private void Send(string line)
    {
        if (!_disposed && !_send.Writer.TryWrite(line)) Failed();
    }

    private async Task WriteAsync(CancellationToken token)
    {
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await foreach (var line in _send.Reader.ReadAllAsync(token).ConfigureAwait(false))
                await _process.StandardInput.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
        }
        catch (Exception) { Dispatcher.UIThread.Post(Failed); }
    }

    private async Task ReceiveAsync(CancellationToken token)
    {
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            _ = _process.StandardError.BaseStream.CopyToAsync(EnableFixtures ? Console.OpenStandardError() : Stream.Null, token);
            while (await _process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (line.Length > 96_000_000) throw new InvalidDataException();
                var fields = line.Split(' ', 3);
                if (fields.Length != 3 || !int.TryParse(fields[1], out int id)) throw new InvalidDataException();
                if (fields[0] == "resource")
                    _ = RespondAsync(id, Decode(fields[2]), token);
                else
                    await Dispatcher.UIThread.InvokeAsync(() => OnMessage(fields[0], id, fields[2]),
                        DispatcherPriority.Normal, token);
            }
        }
        catch (Exception) { /* Process exit, malformed protocol or retired card. */ }
        finally { Dispatcher.UIThread.Post(Failed); }
    }

    private void OnMessage(string name, int id, string body)
    {
        if (_disposed) return;
        switch (name)
        {
            case "host": _host = nint.Parse(body, CultureInfo.InvariantCulture); break;
            case "ready": _ready.TrySetResult(); break;
            case "title" when _wheel != null: OnTitle(Decode(body), _wheel); break;
            case "link" when Visible:
                if (ExternalLink(Decode(body), true, false) is { } link) _external(link);
                break;
            case "result":
                if (_pending.Remove(id, out var pending)) pending.TrySetResult(body);
                break;
            case "error":
                if (_pending.Remove(id, out var failed)) failed.TrySetException(new InvalidDataException());
                else if (id == 0) Failed();
                break;
        }
    }

    // WebKit registered schemes cannot replace https. Only translate the
    // bounded asset origins. Unknown URLs remain blocked in both processes.
    private HtmlPreviewResources.Response Document(bool wrapper)
    {
        var document = _resources.Document(wrapper);
        string content = Encoding.UTF8.GetString(document.Bytes).Replace(_resources.Root, _root, StringComparison.Ordinal);
        string headers = document.Headers.Replace(_resources.Root, _root, StringComparison.Ordinal);
        foreach (var host in HtmlPreviewResources.Libraries)
        {
            content = content.Replace("https://" + host + "/", "agoraasset://" + host + "/", StringComparison.OrdinalIgnoreCase);
            headers = headers.Replace("https://" + host, "agoraasset:", StringComparison.Ordinal);
        }
        content = content.Replace("https://tile.openstreetmap.org/", "agoratile://tile.openstreetmap.org/", StringComparison.OrdinalIgnoreCase);
        headers = headers.Replace("https://tile.openstreetmap.org", "agoratile:", StringComparison.Ordinal);
        return new(Encoding.UTF8.GetBytes(content), headers);
    }

    private async Task RespondAsync(int id, string url, CancellationToken token)
    {
        try
        {
            HtmlPreviewResources.Response? data = null;
            if (url == _root || url == _root + "frame") data = Document(url == _root);
            else if (url.StartsWith(_root + "image/", StringComparison.Ordinal))
                data = await _resources.ImageAsync(_resources.Root + url[_root.Length..], token).ConfigureAwait(false);
            else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "agoraasset" or "agoratile" &&
                uri.IsDefaultPort && (uri.Scheme == "agoratile") == (uri.IdnHost == "tile.openstreetmap.org"))
                data = await _resources.LoadAsync(new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri, token).ConfigureAwait(false);
            if (data != null && !token.IsCancellationRequested)
            {
                Send($"data {id} {Encode(data.Headers)} {Convert.ToBase64String(data.Bytes)}");
                return;
            }
        }
        catch (Exception) { /* Unknown, refused, or retired. */ }
        if (!token.IsCancellationRequested) Send($"deny {id}");
    }

    private async Task<string> RequestAsync(string type, string data = "-")
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LinuxHtmlBrowser));
        int id = ++_next;
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(id, waiter);
        Send($"{type} {id} {data}");
        try { return await waiter.Task.WaitAsync(TimeSpan.FromSeconds(6), _stop.Token); }
        finally { _pending.Remove(id); }
    }

    public override async Task<MemoryStream> CaptureAsync()
    {
        string result = await RequestAsync("capture");
        var bytes = await Task.Run(() => Convert.FromBase64String(result));
        return new MemoryStream(bytes, false);
    }

    internal override async Task<string> EvaluateFixtureAsync(string script) =>
        Decode(await RequestAsync("evaluate", Encode(script)));

    internal override Task WheelFixtureAsync(double delta, int y) =>
        RequestAsync("wheel", FormattableString.Invariant($"{delta} {y}"));

    public override void Position(Rect viewport, Rect clipped, double scale)
    {
        int P(double n) => (int)Math.Round(n * scale);
        int radius = Math.Min(P(HtmlCodeCard.Radius), Math.Min(P(viewport.Width) / 2, P(viewport.Height)));
        Send(FormattableString.Invariant($"position {P(viewport.X)} {P(viewport.Y)} {P(viewport.Width)} {P(viewport.Height)} {P(clipped.X - viewport.X)} {P(clipped.Y - viewport.Y)} {P(clipped.Width)} {P(clipped.Height)} {radius} {scale}"));
    }

    public override void Show(bool visible)
    {
        if (_disposed || Visible == visible) return;
        Visible = visible;
        Send(visible ? "show" : "hide");
    }

    private void Failed()
    {
        if (_disposed || _failed) return;
        _failed = true;
        if (!_ready.TrySetException(new IOException("Preview process stopped.")) && _ready.Task.IsCompletedSuccessfully)
            _failure();
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Visible = false;
        _ready.TrySetCanceled();
        _send.Writer.TryComplete();
        _stop.Cancel();
        _resources.Dispose();
        _stop.Dispose();
        try { _process.StandardInput.Close(); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        _ = Task.Run(async () =>
        {
            try
            {
                try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { _process.Kill(); }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { _process.Dispose(); }
        });
        _host = 0;
    }
}
