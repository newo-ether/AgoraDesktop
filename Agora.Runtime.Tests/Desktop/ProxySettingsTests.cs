using System.Net;
using System.Net.Sockets;
using System.Text;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProxySettingsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DesktopProxySettings Route(LoopbackProviderServer proxy) =>
        new(true, Port: proxy.Endpoint.Port.ToString(), Bypass: "");

    private static Task Ok(NetworkStream stream, CancellationToken token) =>
        LoopbackProviderServer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 2\r\n\r\nOK", token);

    [Theory]
    [InlineData("*.example.invalid", "example.invalid", true)]
    [InlineData("  a.invalid,\n *.Example.invalid ", "API.example.invalid", true)]
    [InlineData("*.example.invalid", "anotherexample.invalid", false)]
    [InlineData("example.invalid", "a.example.invalid", false)]
    [InlineData("10.0.0.0/8", "10.128.64.1", true)]
    [InlineData("172.16.0.0/12", "172.31.255.255", true)]
    [InlineData("172.16.0.0/12", "172.32.0.0", false)]
    [InlineData("127.0.0.1/32", "127.0.0.2", false)]
    [InlineData("192.0.2.1/0", "10.0.0.2", true)]
    [InlineData("192.0.2.1/0", "example.invalid", false)]
    [InlineData("192.0.0.0/33", "192.0.0.1", false)]
    [InlineData("192.0.0.257/8", "192.0.0.1", false)]
    [InlineData("::1", "[::1]", true)]
    public void BypassUsesExactHostsWildcardSuffixesAndIPv4Cidrs(string rules, string host, bool expected)
        => Assert.Equal(expected, new DesktopProxySettings(Bypass: rules).IsBypassed(host));

    [Fact]
    public async Task PasswordLivesOutsideSettingsAndIsBoundToEndpointAndAccount()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = runtime.ReadProxySettings();
        Assert.False(config.Enabled);
        Assert.Equal("127.0.0.1", config.Host);
        Assert.Equal("7890", config.Port);
        Assert.True(config.IsBypassed("192.168.2.3"));
        config = config with { Username = "test", Enabled = true };
        runtime.ConfigureProxy(config);
        runtime.SaveProxyPassword(config, "synthetic-password");
        Assert.Equal(config, runtime.ReadProxySettings());
        Assert.Equal("synthetic-password", runtime.ReadProxyPassword(config));
        Assert.Empty(runtime.ReadProxyPassword(config with { Host = "another.invalid" }));
        Assert.Empty(runtime.ReadProxyPassword(config with { Username = "another" }));
        Assert.Empty(runtime.ReadProxyPassword(config with { Port = "123" }));
        Assert.Empty(runtime.ReadProxyPassword(config with { Type = "socks5" }));
        Assert.DoesNotContain("synthetic-password", runtime.Settings.Read().Json);
        Assert.DoesNotContain("proxyPassword", runtime.Settings.Read().Json);
        runtime.SaveProxyPassword(config, "");
        Assert.Empty(runtime.ReadProxyPassword(config));
    }

    [Fact]
    public async Task ExistingClientRechecksLiveRoutingBypassAndRedirectPolicy()
    {
        await using var origin = new LoopbackProviderServer(Ok);
        await using var proxy = new LoopbackProviderServer((stream, token) => LoopbackProviderServer.WriteAsync(stream,
            $"HTTP/1.1 302 Found\r\nLocation: {origin.Endpoint}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        using var client = runtime.CreateNetworkClient();
        Assert.Equal("OK", await client.GetStringAsync(origin.Endpoint, Token));
        var config = Route(proxy);
        runtime.ConfigureProxy(config);
        using (var response = await client.GetAsync(origin.Endpoint, Token))
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var request = await proxy.NextRequestAsync(Token);
        Assert.Equal(origin.Endpoint.AbsoluteUri, request.Target);
        Assert.Equal(1, origin.RequestCount);
        runtime.ConfigureProxy(config with { Bypass = "127.0.0.0/8" });
        Assert.Equal("OK", await client.GetStringAsync(origin.Endpoint, Token));
        runtime.ConfigureProxy(config with { Enabled = false });
        Assert.Equal("OK", await client.GetStringAsync(origin.Endpoint, Token));
        runtime.ConfigureProxy(config with { Port = "65536" });
        Assert.Equal("OK", await client.GetStringAsync(origin.Endpoint, Token));
        Assert.Equal(4, origin.RequestCount);
        Assert.Equal(1, proxy.RequestCount);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    public async Task ModelSyncUsesConfiguredProxyAndRespondsOnlyToItsAuthenticationChallenge(string type)
    {
        int requests = 0;
        await using var proxy = new LoopbackProviderServer((stream, token) => LoopbackProviderServer.WriteAsync(stream,
            Interlocked.Increment(ref requests) == 1 ?
            "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"fixture\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" :
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n{\"data\":[{\"id\":\"demo\"}]}", token));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = Route(proxy) with { Type = type, Username = "test" };
        runtime.ConfigureProxy(config);
        runtime.SaveProxyPassword(config, "fixture");
        runtime.SaveProvider(new("Demo", ProviderProtocol.OpenAiChat, "http://example.invalid/v1", false, []));
        var result = await runtime.SyncProviderModelsAsync("Demo", Token);
        Assert.Equal(["demo"], result.Models);
        var first = await proxy.NextRequestAsync(Token);
        Assert.Equal("http://example.invalid/v1/models", first.Target);
        Assert.False(first.Headers.ContainsKey("Proxy-Authorization"));
        var authenticated = await proxy.NextRequestAsync(Token);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test:fixture")), authenticated.Headers["Proxy-Authorization"]);
        Assert.False(authenticated.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task PublicWebFetchRejectsPrivateDestinationsEvenThroughAProxy()
    {
        await using var proxy = new LoopbackProviderServer(Ok);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.ConfigureProxy(Route(proxy));
        using var publicWeb = runtime.CreateNetworkClient(web: true, publicOnly: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => publicWeb.GetStringAsync("http://127.0.0.1/test", Token));
        Assert.Equal(0, proxy.RequestCount);
        using var search = runtime.CreateNetworkClient(web: true);
        Assert.Equal("OK", await search.GetStringAsync("http://127.0.0.1/test", Token));
        Assert.Equal(1, proxy.RequestCount);
    }

    [Fact]
    public async Task Socks5AuthenticatesAndForwardsTheRequestWithoutResolvingTheDestinationLocally()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var config = new DesktopProxySettings(true, "socks5", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port.ToString(), "user");
        runtime.ConfigureProxy(config);
        runtime.SaveProxyPassword(config, "test");
        using var client = runtime.CreateNetworkClient();
        var pending = client.GetStringAsync("http://example.invalid/hello", token);
        using var connection = await listener.AcceptTcpClientAsync(token);
        var stream = connection.GetStream();
        async Task<byte[]> Read(int size)
        {
            var bytes = new byte[size];
            await stream.ReadExactlyAsync(bytes, token);
            return bytes;
        }
        var intro = await Read(2);
        Assert.Equal(5, intro[0]);
        Assert.Contains((byte)2, await Read(intro[1]));
        await stream.WriteAsync(new byte[] { 5, 2 }, token);
        Assert.Equal(new byte[] { 1, 4 }, await Read(2));
        Assert.Equal("user", Encoding.ASCII.GetString(await Read(4)));
        Assert.Equal("test", Encoding.ASCII.GetString(await Read((await Read(1))[0])));
        await stream.WriteAsync(new byte[] { 1, 0 }, token);
        Assert.Equal(new byte[] { 5, 1, 0, 3 }, await Read(4));
        Assert.Equal("example.invalid", Encoding.ASCII.GetString(await Read((await Read(1))[0])));
        Assert.Equal(new byte[] { 0, 80 }, await Read(2));
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 }, token);
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("GET /hello HTTP/1.1", await reader.ReadLineAsync(token));
        await Ok(stream, token);
        Assert.Equal("OK", await pending);
    }
}
