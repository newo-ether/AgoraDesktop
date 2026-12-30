using Agora.Storage;

namespace Agora.Execution;

// Test and embedding clients are borrowed. Active web search receives a
// separately routed client only when the profile owns the transport.
internal sealed class DesktopNetwork : IDisposable
{
    private readonly DesktopSettingsStore settings;
    private readonly bool systemVault;
    private readonly bool ownsClient;
    private ProxyConfiguration? proxy;

    internal DesktopNetwork(DesktopSettingsStore settings, bool systemVault, HttpClient? borrowed)
    {
        this.settings = settings;
        this.systemVault = systemVault;
        ownsClient = borrowed == null;
        Client = borrowed ?? CreateClient();
    }

    internal HttpClient Client { get; }
    internal ProxyConfiguration Proxy => LazyInitializer.EnsureInitialized(ref proxy,
        () => new ProxyConfiguration(settings, systemVault));

    internal HttpClient CreateClient(bool web = false, bool publicOnly = false) =>
        new(new ProxyHttpHandler(Proxy.Route, web, publicOnly)) { Timeout = Timeout.InfiniteTimeSpan };

    internal Func<bool, HttpClient>? WebClient => ownsClient ? publicOnly => CreateClient(true, publicOnly) : null;

    public void Dispose()
    {
        if (ownsClient) Client.Dispose();
    }
}
