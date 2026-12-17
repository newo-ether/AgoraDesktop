using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;

namespace Agora.Execution;

public sealed partial class WebUiService
{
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
}
