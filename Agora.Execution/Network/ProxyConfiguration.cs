using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed class ProxyConfiguration
{
    private readonly DesktopSettingsStore settings;
    private readonly CredentialVault passwords;

    internal ProxyConfiguration(DesktopSettingsStore settings, bool system)
    {
        this.settings = settings;
        passwords = new(system, "AgoraDesktop.NetworkProxy.");
    }

    public DesktopProxySettings ReadProxySettings() => DesktopProxySettings.Read(settings.Read().Element);

    internal void ConfigureProxy(DesktopProxySettings proxy) => settings.Update(proxy.Write);

    public bool TryConfigureProxy(DesktopProxySettings expected, DesktopProxySettings next)
    {
        try
        {
            settings.Update(root =>
            {
                if (DesktopProxySettings.Read(JsonSerializer.SerializeToElement(root)) != expected)
                    throw new ProxyChanged();
                next.Write(root);
            });
            return true;
        }
        catch (ProxyChanged) { return false; }
    }

    private sealed class ProxyChanged : Exception { }

    public ICredentialEdit? OpenProxyPassword(DesktopProxySettings endpoint)
    {
        var revision = settings.ProxyCredentialVersion;
        if (!endpoint.Enabled || ReadProxySettings() is not { Enabled: true } selected ||
            selected.CredentialId != endpoint.CredentialId) return null;
        return passwords.Open(endpoint.CredentialId, () => revision == settings.ProxyCredentialVersion);
    }

    internal string ReadProxyPassword(DesktopProxySettings proxy) => passwords.Read(proxy.CredentialId);

    internal void SaveProxyPassword(DesktopProxySettings proxy, string password) => passwords.Save(proxy.CredentialId, password);

    internal ProxyRoute? Route(Uri destination)
    {
        var config = ReadProxySettings();
        string host = config.Host.Trim();
        if (!config.Enabled || host.Length == 0 || !int.TryParse(config.Port, out int port) ||
            port is < 1 or > 65535 || config.IsBypassed(destination.IdnHost)) return null;
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new HttpRequestException("Invalid proxy host.");
        // As in Android's ProxySettingsSynchronizer, HTTPS denotes an HTTP CONNECT proxy.
        string scheme = config.Type == "socks5" ? "socks5" : "http";
        var address = new UriBuilder(scheme, host, port).Uri;
        return string.IsNullOrWhiteSpace(config.Username) ? new ProxyRoute(address, "", "")
            : new ProxyRoute(address, config.Username, ReadProxyPassword(config));
    }
}
