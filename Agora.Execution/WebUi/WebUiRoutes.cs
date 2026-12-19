using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Agora.Execution;

public sealed partial class WebUiService
{
    private const string Cookie = "agora_session";
    private readonly ConcurrentDictionary<string, WebBrowserSession> clients = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Assets = typeof(WebUiService).Assembly.GetManifestResourceNames()
        .Select(name => (name, key: name.Replace('\\', '/')))
        .Where(asset => asset.key.StartsWith("WebUi/", StringComparison.Ordinal))
        .ToDictionary(asset => asset.key[6..], asset => asset.name, StringComparer.Ordinal);

    private static bool SameSite(HttpContext context)
    {
        var request = context.Request;
        var host = request.Host;
        // The browser uses one of the displayed numeric URLs. Reject DNS rebinding,
        // cross-site subresources and ports other than the actual accepted endpoint.
        if (host.Port != context.Connection.LocalPort ||
            !(IPAddress.TryParse(host.Host, out var ip) && ip.Equals(context.Connection.LocalIpAddress)
                || host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                   context.Connection.LocalIpAddress is { } local && IPAddress.IsLoopback(local))) return false;
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site.ToString() is not ("none" or "same-origin")) return false;
        return !request.Headers.TryGetValue("Origin", out var origin) ||
            string.Equals(origin.ToString(), request.Scheme + "://" + host.Value, StringComparison.OrdinalIgnoreCase);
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
        var path = request.Path.Value ?? "";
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
                    var client = new WebBrowserSession(runtime, socket, session!);
                    clients.TryAdd(client.Id, client);
                    try { await client.ServeAsync(linked.Token).ConfigureAwait(false); }
                    finally { clients.TryRemove(client.Id, out _); }
                }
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
            // The desktop shell publishes the app palette; the trailing rule stays here because the
            // phone shows the shell-trust checkbox while the desktop never asks for it.
            await response.WriteAsync(runtime.WebUiThemeCss + ".interaction-trust{display:none!important}", context.RequestAborted).ConfigureAwait(false);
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
