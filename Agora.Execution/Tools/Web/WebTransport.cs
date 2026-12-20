using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Agora.Execution;

internal static class WebTransport
{
    internal const string PublicAddressRequired = "Web addresses must be public.";

    internal static Uri Validate(string url, bool publicOnly)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length != 0 || string.IsNullOrWhiteSpace(uri.Host) ||
            publicOnly && (uri.IsLoopback || IPAddress.TryParse(uri.IdnHost, out var ip) && !Public(ip)))
            throw new ArgumentException("Invalid web URL.");
        return uri;
    }

    private static bool Public(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Length == 16)
            return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 2) &&
                !(b[0] == 0x20 && b[1] == 1 && b[2] == 0 && b[3] == 0);
        // 198.18.0.0/15 stays allowed. Clash/mihomo fake-ip DNS hands out addresses from this
        // benchmark range, and it is not routable on the public internet, so keeping it blocked
        // would break every fake-ip proxy environment without adding real SSRF protection.
        return b[0] is not (0 or 10 or 127 or >= 224) &&
            !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
            !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
            !(b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] == 0));
    }

    internal static async Task<IPAddress[]> PublicAddressesAsync(string host, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        var allowed = addresses.Where(Public).ToArray();
        if (allowed.Length == 0) throw new InvalidDataException(PublicAddressRequired);
        return allowed;
    }

    // Only a user-configured SearXNG endpoint may be private. Resolve and dial the
    // same address, including after redirects, so model-supplied URLs cannot rebind.
    internal static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext ctx, CancellationToken token)
    {
        var endpoint = ctx.DnsEndPoint;
        var allowed = await PublicAddressesAsync(endpoint.Host, token).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, endpoint.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static Task<string> ReadAsync(HttpClient client, Func<HttpRequestMessage> create,
        CancellationToken token, bool followRedirects = false) =>
        ReadAsync(client, create, token, static body => body, followRedirects);

    // Decode search responses inside the existing retry budget. Some providers
    // signal a temporary upstream failure in an otherwise successful HTTP response.
    internal static async Task<T> ReadAsync<T>(HttpClient client, Func<HttpRequestMessage> create,
        CancellationToken token, Func<string, T> decode, bool followRedirects = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                Uri? next = null;
                for (int redirect = 0; redirect <= 6; redirect++)
                {
                    using var request = next is null ? create() : new HttpRequestMessage(HttpMethod.Get, next);
                    request.Headers.TryAddWithoutValidation("User-Agent",
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                    if (followRedirects) request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*");
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (followRedirects && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                        response.Headers.Location is { } location)
                    {
                        next = Validate(new Uri(request.RequestUri!, location).AbsoluteUri, true);
                        continue;
                    }
                    if (!response.IsSuccessStatusCode) throw ToolHttpRetry.Status(response);
                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
                    var encoding = Encoding.UTF8;
                    if (!string.IsNullOrWhiteSpace(charset))
                        try { encoding = Encoding.GetEncoding(charset); } catch (ArgumentException) { }
                    using var reader = new StreamReader(stream, encoding, true);
                    int max = followRedirects ? 600_000 : 4_194_304;
                    var text = new StringBuilder();
                    var buffer = new char[8192];
                    while (text.Length < max)
                    {
                        int n = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, max - text.Length)), timeout.Token).ConfigureAwait(false);
                        if (n == 0) return decode(text.ToString());
                        text.Append(buffer, 0, n);
                    }
                    if (followRedirects) return decode(text.ToString());
                    throw new SearchFailure("response_too_large", "Search response exceeded the size limit.");
                }
                throw new InvalidDataException("Too many redirects.");
            }
            catch (Exception error) when (attempt < 3 && !token.IsCancellationRequested && ToolHttpRetry.Transient(error))
            {
                await ToolHttpRetry.DelayAsync(error, token).ConfigureAwait(false);
            }
        }
    }
}
