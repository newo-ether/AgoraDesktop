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
    private ProxyConfiguration? proxyConfiguration;
    public ProxyConfiguration NetworkProxy => LazyInitializer.EnsureInitialized(ref proxyConfiguration,
        () => new ProxyConfiguration(Settings, vault is ISystemProviderKeyVault));

    public DesktopProxySettings ReadProxySettings() => NetworkProxy.ReadProxySettings();
    public void ConfigureProxy(DesktopProxySettings proxy) => NetworkProxy.ConfigureProxy(proxy);
    public string ReadProxyPassword(DesktopProxySettings proxy) => NetworkProxy.ReadProxyPassword(proxy);
    public void SaveProxyPassword(DesktopProxySettings proxy, string password) => NetworkProxy.SaveProxyPassword(proxy, password);

    internal HttpClient CreateNetworkClient(bool web = false, bool publicOnly = false) =>
        new(new ProxyHttpHandler(NetworkProxy.Route, web, publicOnly)) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<DesktopModelFetchResult> SyncProviderModelsAsync(string name, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await SyncProviderModelsAsync(name, http, timeout.Token).ConfigureAwait(false);
    }
}
