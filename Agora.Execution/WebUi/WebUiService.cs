using System.Text.Json;
using Agora.Storage;
using Microsoft.AspNetCore.Http;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Agora.Execution;

public sealed class WebUiService
{
    private readonly string root;
    private readonly IConversationSnapshots snapshots;
    private readonly MarkdownMedia media;
    private readonly CancellationToken shutdown;
    private readonly Func<string> theme;
    private readonly Func<WebSocket, string, WebBrowserSession> connect;
    private readonly WebUiIdentity identity;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly bool lan;
    private WebApplication? host;
    private WebUiTlsFront? front;
    private X509Certificate2? cert;
    private CancellationTokenSource? stopping;
    private bool disposed;
    // The loopback port that accepts plaintext HTTP while HTTPS is on: its requests only
    // redirect, the WebUiHttpsGate equivalent. Null whenever the public listener is plain HTTP.
    private int? plainBackendPort;
    private HashSet<IPAddress> localAddresses = [IPAddress.Loopback, IPAddress.IPv6Loopback];
    public int Port => identity.Settings.Port;
    public bool Https => identity.Settings.Https;
    public bool HasPassword => identity.Settings.Hash is not null;
    public bool Enabled => host is not null;
    public string? Fingerprint { get; private set; }
    public string? Error { get; private set; }
    public IReadOnlyList<string> Addresses { get; private set; } = [];
    public Task SetPasswordAsync(string password) => identity.SetPasswordAsync(password);

    internal WebUiService(string root, bool lan, IConversationSnapshots snapshots, MarkdownMedia media,
        CancellationToken shutdown, Func<string> theme, Func<WebSocket, string, WebBrowserSession> connect)
    {
        this.root = root;
        this.snapshots = snapshots;
        this.media = media;
        this.shutdown = shutdown;
        this.theme = theme;
        this.connect = connect;
        this.lan = lan;
        identity = new WebUiIdentity(root, lan ? ExecutionPlatform.Current.CreateVault("AgoraDesktop.WebUI.") : null, TimeProvider.System);
    }

    // WebUiController.ANY_HOST: the listener takes every interface, LAN and tailnet alike.
    private IPAddress[] BindAddresses() => lan ? [IPAddress.Any] : [IPAddress.Loopback];

    // Advertised addresses: certificate SANs and the addresses the settings page lists.
    private IPAddress[] AddressesToBind()
    {
        if (!lan) return [IPAddress.Loopback];
        static bool Private(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            var ip = address.GetAddressBytes();
            return ip[0] == 10 || ip[0] == 192 && ip[1] == 168 ||
                ip[0] == 172 && ip[1] is >= 16 and <= 31 || ip[0] == 100 && ip[1] is >= 64 and <= 127;
        }
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(device => device.OperationalStatus == OperationalStatus.Up)
            .SelectMany(device => device.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).Where(Private).Append(IPAddress.Loopback).Distinct().ToArray();
    }

    public Task SetEnabledAsync(bool enabled) => ConfigureAsync(enabled: enabled);
    public Task SetPortAsync(int port) => ConfigureAsync(port: port);
    public Task SetHttpsAsync(bool enabled) => ConfigureAsync(https: enabled);
    public Task LoadCertificateAsync() => ConfigureAsync(load: true);
    public Task RegenerateCertificateAsync() => ConfigureAsync(regenerate: true);

    /// <summary>WebUiController.startIfEnabled: restores a server the user left enabled.</summary>
    public async Task RestoreAsync()
    {
        if (!identity.Settings.Enabled || !HasPassword) return;
        try { await ConfigureAsync(enabled: true).ConfigureAwait(false); }
        catch (Exception) { /* Error stays visible in Settings, matching the phone's Failed status. */ }
    }

    private async Task ConfigureAsync(bool? enabled = null, int? port = null, bool? https = null, bool regenerate = false, bool load = false)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || shutdown.IsCancellationRequested, this);
            var active = enabled ?? Enabled;
            if (active && !HasPassword) throw new InvalidOperationException("Set a password below to turn on WebUI.");
            if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            // WebUiController.setEnabled saves the switch before asking the service to start, so a
            // failed start stays enabled and retries on the next launch.
            if (enabled is not null && identity.Settings.Enabled != enabled.Value) identity.SetEnabled(enabled.Value);
            bool changed = port != null && port != Port || https != null && https != Https;
            if (changed) identity.SetEndpoint(port ?? Port, https ?? Https);
            if (active == Enabled && !changed && !regenerate && (!load || cert != null)) return;
            Error = null;
            if (host is not null) await StopHostAsync().ConfigureAwait(false);
            var addresses = AddressesToBind();
            var bind = BindAddresses();
            if (regenerate || cert is null && (load || Https && (changed || active)))
            {
                var next = await Task.Run(() => identity.Certificate(addresses, regenerate)).ConfigureAwait(false);
                cert?.Dispose();
                cert = next;
                Fingerprint = string.Join(':', cert.GetCertHash(HashAlgorithmName.SHA256).Select(b => b.ToString("X2")));
            }
            if (!active) return;
            await StartHostAsync(bind, addresses).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Error = error.GetBaseException().Message;
            throw;
        }
        finally { lifecycle.Release(); }
    }

    private async Task StartHostAsync(IPAddress[] bind, IPAddress[] addresses)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        var port = Port;
        var secure = Https;
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 64;
            options.Limits.MaxConcurrentUpgradedConnections = 16;
            options.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            if (secure)
            {
                // WebUiController.startHttps: two loopback backends and a TLS front on the public
                // port; the front relays decrypted TLS to the first and plain HTTP to the second.
                options.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1;
                    listen.UseHttps(cert!);
                });
                options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            }
            else
            {
                foreach (var ip in bind)
                    options.Listen(ip, port, listen => listen.Protocols = HttpProtocols.Http1);
            }
        });
        var server = builder.Build();
        var cancellation = new CancellationTokenSource();
        WebUiTlsFront? started = null;
        int[]? backendPorts = null;
        try
        {
            server.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(45) });
            server.Run(context => ServeAsync(context, cancellation.Token));
            await server.StartAsync().ConfigureAwait(false);
            if (secure)
            {
                var bound = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                    .Select(address => new Uri(address).Port).ToArray();
                if (bound.Length != 2) throw new InvalidOperationException("The HTTPS backends did not bind.");
                backendPorts = bound;
                started = new WebUiTlsFront(bind[0], port, bound[0], bound[1]);
            }
        }
        catch
        {
            started?.Dispose();
            cancellation.Cancel();
            await server.DisposeAsync().ConfigureAwait(false);
            cancellation.Dispose();
            throw;
        }
        host = server;
        stopping = cancellation;
        front = started;
        plainBackendPort = backendPorts?[1];
        localAddresses = LocalAddresses();
        Addresses = addresses.Select(ip => $"{(secure ? "https" : "http")}://{ip}:{port}/").ToArray();
    }

    private static HashSet<IPAddress> LocalAddresses()
    {
        var set = new HashSet<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        try
        {
            foreach (var device in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (device.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var entry in device.GetIPProperties().UnicastAddresses) set.Add(entry.Address);
            }
        }
        catch (NetworkInformationException) { }
        return set;
    }

    private async Task StopHostAsync()
    {
        if (host is not { } server) return;
        host = null;
        front?.Dispose();
        front = null;
        plainBackendPort = null;
        Addresses = [];
        previews.Clear();
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var current = stopping!;
        stopping = null;
        current.Cancel();
        try { await server.StopAsync(shutdown.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }

    internal async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            await StopHostAsync().ConfigureAwait(false);
            cert?.Dispose();
            cert = null;
        }
        finally { lifecycle.Release(); }
    }

    private async Task MarkdownFileAsync(HttpContext context, string path, CancellationToken token)
    {
        context.Response.StatusCode = 404;
        var query = context.Request.Query;
        if (path.Split('/') is not [_, _, var route, var chat, var id] || query["link"].Count != 1 ||
            chat.Length is 0 or > 256 || id.Length is 0 or > 256 || query["document"].Count > 1 ||
            (query["document"].FirstOrDefault() ?? "answer") != "answer") return;
        int start = 0;
        if (query.ContainsKey("start") && !int.TryParse(query["start"], out start)) return;
        string link = query["link"].ToString();
        if (query["preview"].Count > 1 || link.Length is 0 or > 8192) return;
        var preview = query["preview"].FirstOrDefault();
        var file = await media.WebFileAsync(chat, id, link, start, route == "markdown-videos", token, preview);
        if (file == null) return;
        string? type;
        if (preview == "poster")
        {
            type = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".jpeg" or ".jpg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp", _ => null
            };
            if (type == null) return;
        }
        else if (MarkdownMedia.IsVideo(link))
            type = Path.GetExtension(link.Split('?', '#')[0]).ToLowerInvariant() switch
            {
                ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska",
                ".avi" => "video/x-msvideo", ".3gp" => "video/3gpp", ".ogv" => "video/ogg", _ => "video/mp4"
            };
        else if (!ValidMediaPath(root, file, out type)) return;
        token.ThrowIfCancellationRequested();
        context.Response.StatusCode = 200;
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        context.Response.Headers.CacheControl = "no-store";
        await Results.File(file, type, enableRangeProcessing: true).ExecuteAsync(context);
    }

    private async Task MarkdownImageAsync(HttpContext context, string path, CancellationToken token)
    {
        context.Response.StatusCode = 404;
        var query = context.Request.Query;
        if (path.Split('/') is not [_, _, _, var conversation, var message] ||
            conversation.Length is 0 or > 256 || message.Length is 0 or > 256 ||
            query["link"].Count != 1 || query["document"].Count > 1 ||
            !Number("start", out int start) || !Number("ordinal", out int ordinal)) return;

        bool Number(string name, out int value)
        {
            value = 0;
            return !query.ContainsKey(name) || query[name].Count == 1 &&
                int.TryParse(query[name][0], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        string? file = await media.LoadAsync(conversation, message,
            query["document"].FirstOrDefault() ?? "answer", start, ordinal, query["link"].ToString(), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (file == null) return;
        string? mime = Path.GetExtension(file) switch
        {
            ".jpg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif",
            ".webp" => "image/webp", ".bmp" => "image/bmp", _ => null
        };
        if (mime == null) return;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        context.Response.StatusCode = 200;
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        context.Response.ContentType = mime;
        context.Response.ContentLength = stream.Length;
        await stream.CopyToAsync(context.Response.Body, token).ConfigureAwait(false);
    }

    private async Task HistoryMediaAsync(HttpContext context, string path, CancellationToken token)
    {
        context.Response.StatusCode = 404;
        string[] parts = path.Split('/');
        if (parts.Length is not (6 or 7) || !int.TryParse(parts[^1], out int index) || index < 0 ||
            parts[3].Length is 0 or > 256 || parts[4].Length is 0 or > 256 ||
            snapshots.ReadSnapshot(parts[3]) is not { } graph) return;
        var row = DesktopRuntime.SelectedMessages(graph).FirstOrDefault(message => message.Id == parts[4]);
        if (row == null || !DesktopRuntime.IsVisibleMessage(row)) return;
        string? file = WebBrowserSession.MediaReference(DesktopRuntime.ResolveDisplayMessage(graph, row), parts, index);
        if (!ValidMediaPath(root, file, out string? mime)) return;
        await using var stream = new FileStream(file!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (stream.Length > 20 * 1024 * 1024) return;
        context.Response.StatusCode = 200;
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        context.Response.ContentType = mime;
        context.Response.ContentLength = stream.Length;
        await stream.CopyToAsync(context.Response.Body, token);
    }

    // Neither a request nor an imported message can name an arbitrary local
    // file. Only app-owned raster assets under the private media tree qualify.
    internal static bool ValidMediaPath(string root, string? file, out string? mime)
    {
        mime = null;
        if (string.IsNullOrEmpty(file) || !Path.IsPathFullyQualified(file)) return false;
        string directory = Path.GetFullPath(Path.Combine(root, "media")) + Path.DirectorySeparatorChar;
        try
        {
            string path = Path.GetFullPath(file);
            if (!path.StartsWith(directory, StringComparison.Ordinal) || path[directory.Length..].Contains(':')) return false;
            mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp",
                ".gif" => "image/gif", ".bmp" => "image/bmp", _ => null
            };
            if (mime == null) return false;
            string current = directory;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var part in path[directory.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return File.Exists(path);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    private sealed record Preview(string Session, long Expires);
    private readonly ConcurrentDictionary<string, Preview> previews = new(StringComparer.Ordinal);

    // Match WebUiHtmlPreview's receiver. No remote scripts, fonts, or network
    // resources are fetched on behalf of generated code.
    private const string Receiver = """
        <!doctype html><html><head><meta charset="utf-8"></head><body><script>
        addEventListener('message', function receive(event) {
          if (event.source !== parent || event.origin !== location.origin ||
              typeof event.data?.source !== 'string' || event.data.source.length > 1000000) return;
          removeEventListener('message', receive);
          document.open();
          document.write(event.data.source);
          document.close();
        });
        </script></body></html>
        """;

    private async Task PreviewAsync(HttpContext context, string path, string? session)
    {
        var request = context.Request;
        var response = context.Response;
        long now = Environment.TickCount64;
        foreach (var (key, value) in previews)
            if (value.Expires < now || !identity.Valid(value.Session)) previews.TryRemove(key, out _);
        if (request.Method == "POST" && path == "/api/html-preview" && identity.Valid(session) && request.HasJsonContentType())
        {
            if (request.Query.TryGetValue("release", out var release))
            {
                if (previews.TryGetValue(release.ToString(), out var prior) && prior.Session == session)
                    previews.TryRemove(release.ToString(), out _);
                response.StatusCode = 204;
                return;
            }
            if (previews.Count >= 64) { response.StatusCode = 429; return; }
            string id = Guid.NewGuid().ToString("D");
            previews[id] = new Preview(session!, now + 600000);
            await response.WriteAsJsonAsync(new { id, images = new { } }, context.RequestAborted);
            return;
        }
        if (request.Method != "GET" || path.Split('/') is not ["", "html-preview", var keyId, "frame"] ||
            !previews.TryGetValue(keyId, out var preview) || preview.Session != session || !identity.Valid(session) ||
            request.Headers["Sec-Fetch-Dest"] != "iframe")
        { response.StatusCode = 404; return; }

        var headers = response.Headers;
        headers.XFrameOptions = "SAMEORIGIN";
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
            "img-src data: blob:; font-src data:; connect-src 'none'; frame-src 'none'; worker-src 'none'; " +
            "object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'; sandbox allow-scripts";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), clipboard-read=(), clipboard-write=()";
        response.ContentType = "text/html; charset=utf-8";
        await response.WriteAsync(Receiver, context.RequestAborted);
    }

    private const string Cookie = "agora_session";
    private readonly ConcurrentDictionary<string, WebBrowserSession> clients = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Assets = typeof(WebUiService).Assembly.GetManifestResourceNames()
        .Select(name => (name, key: name.Replace('\\', '/')))
        .Where(asset => asset.key.StartsWith("WebUi/", StringComparison.Ordinal))
        .ToDictionary(asset => asset.key[6..], asset => asset.name, StringComparer.Ordinal);

    private bool SameSite(HttpContext context)
    {
        var request = context.Request;
        var host = request.Host;
        // The browser uses one of the displayed numeric URLs, the machine name that resolves on
        // the tailnet and LAN, or localhost. Reject DNS rebinding, cross-site subresources and
        // ports other than the public endpoint. With the TLS front the connection arrives on a
        // loopback backend port, so the accepted endpoint is the configured public port and the
        // numeric match is against every address this machine owns.
        if (host.Port != Port) return false;
        bool numeric = IPAddress.TryParse(host.Host, out var ip) && localAddresses.Contains(ip);
        bool loopback = host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            context.Connection.LocalIpAddress is { } local && IPAddress.IsLoopback(local);
        bool machine = host.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        if (!(numeric || loopback || machine)) return false;
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site.ToString() is not ("none" or "same-origin")) return false;
        return !request.Headers.TryGetValue("Origin", out var origin) ||
            string.Equals(origin.ToString(), request.Scheme + "://" + host.Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// WebUiServer.WebUiHttpsGate: plaintext HTTP on the public port redirects to the same URL
    /// over HTTPS. Only the plaintext backend runs it; the TLS backend never does. Requests that
    /// cannot produce a safe Location (no single Host, a Host with userinfo/path/query/fragment
    /// or another port, an absolute or fragment-bearing target) get 400 instead.
    /// </summary>
    private void RedirectToHttps(HttpContext context)
    {
        var response = context.Response;
        var authorities = context.Request.Headers.Host;
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        if (authorities.Count != 1 || !TryHttpsOrigin(authorities[0] ?? "", out var origin) ||
            target.Length == 0 || target[0] != '/' || target.StartsWith("//", StringComparison.Ordinal) ||
            target.IndexOf('#') >= 0)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        response.StatusCode = StatusCodes.Status307TemporaryRedirect;
        response.Headers.Location = origin + target;
        response.Headers.CacheControl = "no-store";
    }

    private bool TryHttpsOrigin(string authority, out string origin)
    {
        origin = "";
        if (authority.Length == 0) return false;
        // A Host that would parse as userinfo, path, query, fragment or whitespace is refused.
        foreach (var c in authority)
            if (c is '/' or '\\' or '@' or '?' or '#' or ' ' or '\t' or '\r' or '\n') return false;
        string host;
        int port = -1;
        if (authority[0] == '[')
        {
            int close = authority.IndexOf(']');
            if (close < 0) return false;
            if (!IPAddress.TryParse(authority[1..close], out var literal) ||
                literal.AddressFamily != AddressFamily.InterNetworkV6) return false;
            host = authority[..(close + 1)];
            var rest = authority[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':' || !int.TryParse(rest[1..], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out port)) return false;
            }
        }
        else
        {
            int colon = authority.LastIndexOf(':');
            if (colon >= 0)
            {
                if (!int.TryParse(authority[(colon + 1)..], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out port)) return false;
                host = authority[..colon];
            }
            else host = authority;
            if (host.Length == 0) return false;
            foreach (var c in host)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return false;
        }
        if (port != -1 && port != Port) return false;
        origin = "https://" + host + ":" + Port;
        return true;
    }

    private static void SetCookie(HttpContext context, string token)
    {
        context.Response.Cookies.Append(Cookie, token, new CookieOptions
        {
            Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps,
            MaxAge = token.Length == 0 ? TimeSpan.Zero : TimeSpan.FromDays(400)
        });
    }

    private async Task ServeAsync(HttpContext context, CancellationToken stoppingToken)
    {
        var response = context.Response;
        var request = context.Request;
        var headers = response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
            "connect-src 'self'; frame-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        if (shutdown.IsCancellationRequested)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var path = request.Path.Value ?? "";
        if (!request.IsHttps && plainBackendPort is { } plain && context.Connection.LocalPort == plain)
        {
            RedirectToHttps(context);
            return;
        }
        if (!SameSite(context)) { response.StatusCode = 403; return; }
        if (request.Method is not ("GET" or "POST")) { response.StatusCode = 405; return; }
        string? session = request.Cookies[Cookie];
        if (request.Method == "POST" && path is "/api/login" or "/api/logout")
        {
            if (!request.HasJsonContentType()) { response.StatusCode = 415; return; }
            if (path == "/api/logout")
            {
                identity.Logout(session);
                SetCookie(context, "");
                response.StatusCode = 204;
                return;
            }
            await LoginAsync(context).ConfigureAwait(false);
            return;
        }
        if (request.Method == "GET" && path == "/api/session")
        {
            bool signedIn = identity.Valid(session);
            if (signedIn) SetCookie(context, session!);
            await response.WriteAsJsonAsync(new { signedIn }, context.RequestAborted).ConfigureAwait(false);
            return;
        }
        if (path == "/api/html-preview" || path.StartsWith("/html-preview/", StringComparison.Ordinal))
        {
            await PreviewAsync(context, path, session).ConfigureAwait(false);
            return;
        }
        if (path.StartsWith("/api/", StringComparison.Ordinal))
        {
            if (!identity.Valid(session)) { response.StatusCode = 403; return; }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stoppingToken);
            void Revoked()
            {
                if (identity.Valid(session)) return;
                try { linked.Cancel(); }
                catch (ObjectDisposedException) { /* The HTTP request completed during revocation. */ }
            }
            identity.Revoked += Revoked;
            try
            {
                Revoked();
                if (linked.IsCancellationRequested) { response.StatusCode = 403; return; }
                if (path == "/api/sync" && context.WebSockets.IsWebSocketRequest)
                {
                    SetCookie(context, session!);
                    using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                    var client = connect(socket, session!);
                    clients.TryAdd(client.Id, client);
                    try { await client.ServeAsync(linked.Token).ConfigureAwait(false); }
                    finally { clients.TryRemove(client.Id, out _); }
                }
                else if (request.Method == "GET" && (path.StartsWith("/api/markdown-files/", StringComparison.Ordinal) ||
                    path.StartsWith("/api/markdown-videos/", StringComparison.Ordinal)))
                    await MarkdownFileAsync(context, path, linked.Token).ConfigureAwait(false);
                else if (request.Method == "GET" && path.StartsWith("/api/markdown-images/", StringComparison.Ordinal))
                    await MarkdownImageAsync(context, path, linked.Token).ConfigureAwait(false);
                else if (request.Method == "GET" && (path.StartsWith("/api/message-attachments/", StringComparison.Ordinal) ||
                    path.StartsWith("/api/tool-images/", StringComparison.Ordinal)))
                    await HistoryMediaAsync(context, path, linked.Token).ConfigureAwait(false);
                else if (path.StartsWith("/api/attachments/", StringComparison.Ordinal) &&
                    path.Split('/') is [_, _, _, var id, ..] && clients.TryGetValue(id, out var client) &&
                    client.OwnedBy(session!))
                {
                    await client.AttachmentAsync(context, linked.Token).ConfigureAwait(false);
                }
                else response.StatusCode = 404;
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (WebSocketException) { }
            finally { identity.Revoked -= Revoked; }
            return;
        }
        if (request.Method != "GET") { response.StatusCode = 405; return; }
        if (path == "/theme.css")
        {
            response.ContentType = "text/css; charset=utf-8";
            // Keep shared browser assets intact. Center the 44px hit target in the
            // 52px title cap, preserving the text anchor while the title expands.
            const string desktopStyles = """
                .interaction-trust{display:none!important}
                .title-canvas .title-content{padding-left:4px}
                .title-content .title-labels{margin-left:6px}
                .title-canvas .title-content>.bar-button svg{transform:none}
                .code-header .code-copy{color:var(--md-primary)}
                """;
            await response.WriteAsync(theme() + desktopStyles, context.RequestAborted).ConfigureAwait(false);
            return;
        }
        string? key = path switch
        {
            "/" => "index.html", "/fonts/app" => "Fonts/mioutfit_variable.ttf",
            _ when path.StartsWith("/fonts/mono/", StringComparison.Ordinal) => "Fonts/jetbrains_mono_" + path[12..] + ".ttf",
            _ when path.StartsWith("/assets/", StringComparison.Ordinal) => path[8..], _ => null
        };
        if (key is null || !Assets.TryGetValue(key, out string? resource)) { response.StatusCode = 404; return; }
        response.ContentType = Path.GetExtension(key) switch
        {
            ".html" => "text/html; charset=utf-8", ".css" => "text/css; charset=utf-8",
            ".mjs" or ".js" => "text/javascript; charset=utf-8", ".svg" => "image/svg+xml",
            ".ttf" => "font/ttf", ".woff2" => "font/woff2", _ => "application/octet-stream"
        };
        await using var stream = typeof(WebUiService).Assembly.GetManifestResourceStream(resource)!;
        response.ContentLength = stream.Length;
        await stream.CopyToAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task LoginAsync(HttpContext context)
    {
        var response = context.Response;
        if (context.Request.ContentLength > 4096) { response.StatusCode = 413; return; }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = 4096;
        string? password;
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            password = body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("password", out var field)
                && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        }
        catch (JsonException) { response.StatusCode = 400; return; }
        if (password is null || password.Length > 512) { response.StatusCode = 400; return; }
        var login = await identity.AuthenticateAsync(password, context.RequestAborted).ConfigureAwait(false);
        response.StatusCode = login.Code;
        if (login.Token is not null)
        {
            SetCookie(context, login.Token);
            await response.WriteAsJsonAsync(new { signedIn = true }, context.RequestAborted).ConfigureAwait(false);
        }
        else
        {
            if (login.Code == 429) response.Headers.RetryAfter = login.RetryAfter.ToString();
            await response.WriteAsJsonAsync(new { error = login.Code switch { 401 => "wrong_password", 429 => "locked_out", _ => "not_configured" },
                attemptsLeft = login.Attempts, retryAfterSeconds = login.RetryAfter }, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
