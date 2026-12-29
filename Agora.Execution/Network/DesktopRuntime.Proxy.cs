using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed record DesktopProxySettings(bool Enabled = false, string Type = "http", string Host = "127.0.0.1",
    string Port = "7890", string Username = "",
    string Bypass = "localhost\n127.0.0.1\n10.0.0.0/8\n172.16.0.0/12\n192.168.0.0/16\n::1")
{
    // A settings import or an edit of the endpoint must never forward the previous proxy's password.
    internal string CredentialId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new[] { Type, Host.Trim().ToLowerInvariant(), Port.Trim(), Username }))));

    internal static DesktopProxySettings Read(JsonElement root)
    {
        var defaults = new DesktopProxySettings();
        string Read(string key, string fallback) =>
            root.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString()! : fallback;
        return new(
            root.TryGetProperty("proxyEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.True,
            Read("proxyType", defaults.Type).ToLowerInvariant(),
            Read("proxyHost", defaults.Host), Read("proxyPort", defaults.Port),
            Read("proxyUsername", defaults.Username), Read("proxyBypass", defaults.Bypass));
    }

    internal void Write(JsonObject root)
    {
        if (Type is not ("http" or "https" or "socks5")) throw new ArgumentException("Invalid proxy type.");
        root["proxyEnabled"] = Enabled;
        root["proxyType"] = Type;
        root["proxyHost"] = Host;
        root["proxyPort"] = Port;
        root["proxyUsername"] = Username;
        root["proxyBypass"] = Bypass;
    }

    internal bool IsBypassed(string host)
    {
        host = host.Trim('[', ']');
        if (host.Length == 0) return true;
        foreach (string entry in Bypass.Split(['\n', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Contains('/'))
            {
                var parts = entry.Split('/');
                if (parts.Length == 2 && int.TryParse(parts[1], out int bits) && bits is >= 0 and <= 32 &&
                    Ipv4(host, out uint ip) && Ipv4(parts[0], out uint network) &&
                    (bits == 0 || (ip ^ network) >> (32 - bits) == 0)) return true;
            }
            else if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                if (host.Equals(entry[2..], StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith(entry[1..], StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (host.Equals(entry, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool Ipv4(string address, out uint value)
    {
        value = 0;
        var parts = address.Split('.');
        if (parts.Length != 4) return false;
        foreach (var part in parts)
        {
            if (!byte.TryParse(part, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out byte octet)) return false;
            value = value << 8 | octet;
        }
        return true;
    }
}

public sealed partial class DesktopRuntime
{
    private CredentialVault? proxyVault;
    private CredentialVault ProxyVault => LazyInitializer.EnsureInitialized(ref proxyVault,
        () => new CredentialVault(ScopedVault("AgoraDesktop.NetworkProxy.")));

    public DesktopProxySettings ReadProxySettings() => DesktopProxySettings.Read(Settings.Read().Element);

    public void ConfigureProxy(DesktopProxySettings proxy) => Settings.Update(proxy.Write);

    bool IProxySettings.TryConfigureProxy(DesktopProxySettings expected, DesktopProxySettings next)
    {
        try
        {
            Settings.Update(root =>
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

    ICredentialEdit? IProxySettings.OpenProxyPassword(DesktopProxySettings endpoint)
    {
        var revision = Settings.ProxyCredentialVersion;
        if (!endpoint.Enabled || ReadProxySettings() is not { Enabled: true } selected ||
            selected.CredentialId != endpoint.CredentialId) return null;
        return ProxyVault.Open(endpoint.CredentialId, () => revision == Settings.ProxyCredentialVersion);
    }

    public string ReadProxyPassword(DesktopProxySettings proxy) => ProxyVault.Read(proxy.CredentialId);

    public void SaveProxyPassword(DesktopProxySettings proxy, string password) => ProxyVault.Save(proxy.CredentialId, password);

    private ProxyRoute? ReadProxyRoute(Uri destination)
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

    internal HttpClient CreateNetworkClient(bool web = false, bool publicOnly = false) =>
        new(new ProxyHttpHandler(ReadProxyRoute, web, publicOnly)) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await SyncProviderModelsAsync(name, http, timeout.Token).ConfigureAwait(false);
    }
}
