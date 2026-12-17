using System.Net;

namespace Agora.Execution;

internal sealed record ProxyRoute(Uri Address, string Username, string Password)
{
    public override string ToString() => Address.Scheme;
}

// Select the route per request. Pool only sockets for the same endpoint and credentials.
// Neither shared HttpClient instances nor ongoing streams are replaced when the settings change.
internal sealed class ProxyHttpHandler(Func<Uri, ProxyRoute?> resolve, bool web, bool publicOnly) : HttpMessageHandler
{
    private readonly object gate = new();
    private Pool? direct;
    private Pool? proxied;
    private bool disposed;

    private sealed class Pool(ProxyRoute? route, HttpMessageInvoker invoker)
    {
        public ProxyRoute? Route { get; } = route;
        public HttpMessageInvoker Invoker { get; } = invoker;
        public int Pending;
        public bool Retired;
        public void Retire()
        {
            Retired = true;
            if (Pending == 0) Invoker.Dispose();
        }
    }

    private Pool Create(ProxyRoute? route)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = web ? DecompressionMethods.All : DecompressionMethods.None,
            UseProxy = route is not null
        };
        if (route is not null)
        {
            handler.Proxy = new WebProxy(route.Address)
            {
                Credentials = route.Username.Length == 0 ? null : new NetworkCredential(route.Username, route.Password)
            };
        }
        else if (publicOnly) handler.ConnectCallback = WebTransport.ConnectPublicAsync;
        return new Pool(route, new HttpMessageInvoker(handler));
    }

    private Pool Rent(ProxyRoute? route)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Pool pool;
            if (route is null) pool = direct ??= Create(null);
            else
            {
                if (proxied?.Route != route)
                {
                    proxied?.Retire();
                    proxied = Create(route);
                }
                pool = proxied;
            }
            pool.Pending++;
            return pool;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var target = request.RequestUri!;
        var route = resolve(target);
        var originalHost = request.Headers.Host;
        if (publicOnly && route is not null)
        {
            // Preserve web_fetch's anti-rebinding rule with a proxy. Give the proxy only a
            // vetted destination IP, retaining the original hostname for Host and TLS SNI.
            var addresses = await WebTransport.PublicAddressesAsync(target.IdnHost, token).ConfigureAwait(false);
            request.Headers.Host = target.Authority;
            request.RequestUri = new UriBuilder(target) { Host = addresses[0].ToString() }.Uri;
        }
        var pool = Rent(route);
        try
        {
            return await pool.Invoker.SendAsync(request, token).ConfigureAwait(false);
        }
        finally
        {
            if (publicOnly && route is not null)
            {
                request.RequestUri = target;
                request.Headers.Host = originalHost;
            }
            lock (gate)
            {
                if (--pool.Pending == 0 && pool.Retired) pool.Invoker.Dispose();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        lock (gate)
        {
            if (!disposed && disposing)
            {
                disposed = true;
                direct?.Retire();
                proxied?.Retire();
                direct = proxied = null;
            }
        }
        base.Dispose(disposing);
    }
}
