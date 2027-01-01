using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed class WebSearchConfiguration
{
    private readonly DesktopSettingsStore settings;
    private readonly CredentialVault keys;
    private readonly ProviderKeyStore models;
    public WebSearchPreferences Preferences { get; }

    internal WebSearchConfiguration(DesktopSettingsStore settings, ProviderKeyStore models)
    {
        this.settings = settings;
        Preferences = settings.WebSearch;
        // A model provider can have the same name. Never share its vault.
        this.models = models;
        keys = new(models.Vault is ISystemProviderKeyVault, "AgoraDesktop.WebSearch.", trim: true);
    }

    public static IReadOnlyList<string> WebProviders { get; } =
        Array.AsReadOnly(new[] { "duckduckgo", "brave", "kagi", "serper", "tavily", "exa", "deepseek", "searxng" });

    public static string WebProviderName(string provider) => provider switch
    {
        "duckduckgo" => "DuckDuckGo", "brave" => "Brave", "kagi" => "Kagi",
        "serper" => "Serper", "tavily" => "Tavily", "deepseek" => "DeepSeek Search", "searxng" => "SearXNG", _ => "Exa"
    };

    public string WebSearchProvider
    {
        get
        {
            var current = WebOption("webSearchProvider");
            return WebProviders.FirstOrDefault(provider =>
                provider.Equals(current, StringComparison.OrdinalIgnoreCase)) ?? "exa";
        }
    }

    internal string WebSearchBaseUrl => WebOption("webSearchBaseUrl").Trim();

    private string WebOption(string key) =>
        settings.Read().Element.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? "" : "";

    public ICredentialEdit? OpenWebKey(string provider)
    {
        var revision = settings.WebCredentialVersion;
        if (provider is "duckduckgo" or "searxng" || !Preferences.Enabled.Enabled || WebSearchProvider != provider) return null;
        if (provider == "deepseek" && Preferences.UseDeepSeekKey.Enabled) return null;
        return keys.Open(provider, () => revision == settings.WebCredentialVersion);
    }

    public bool HasDeepSeekKey() => SharedDeepSeekKey().Length > 0;

    private string SharedDeepSeekKey()
    {
        try
        {
            return models.ReadPublished(settings, root =>
            {
                static bool Official(string? address)
                {
                    var url = address?.Trim().TrimEnd('/');
                    return string.IsNullOrEmpty(url) || url.Equals("https://api.deepseek.com", StringComparison.OrdinalIgnoreCase)
                        || url.Equals("https://api.deepseek.com/v1", StringComparison.OrdinalIgnoreCase);
                }
                const string name = "DeepSeek";
                var provider = ProviderCatalogJson.Read(root).SingleOrDefault(p => p.Name == name);
                if (provider?.BuiltIn != true || !Official(provider.BaseUrl) ||
                    !Official(root["providerBaseUrls"]?[name]?.GetValue<string>())) return "";
                var (entries, active) = models.Read(root, name);
                var entry = active == null ? entries.SingleOrDefault() : entries.SingleOrDefault(x => x.Id == active);
                return entry?.Secret.Trim() ?? "";
            });
        }
        catch (Exception) { return ""; } // Never expose vault errors or fall back to a different credential.
    }

    internal string RequestKey(string provider)
    {
        if (provider != "deepseek") return ReadWebKey(provider);
        var revision = settings.WebCredentialVersion;
        var key = Preferences.UseDeepSeekKey.Enabled ? SharedDeepSeekKey() : ReadWebKey(provider);
        return WebSearchProvider == provider && revision == settings.WebCredentialVersion ? key : "";
    }

    internal string ReadWebKey(string provider)
    {
        if (!WebProviders.Contains(provider) || provider is "duckduckgo" or "searxng") return "";
        return keys.Read(provider);
    }

    internal void SaveWebKey(string provider, string secret)
    {
        if (!WebProviders.Contains(provider) || provider is "duckduckgo" or "searxng") throw new ArgumentException("Invalid search provider.");
        keys.Save(provider, secret);
    }
}
