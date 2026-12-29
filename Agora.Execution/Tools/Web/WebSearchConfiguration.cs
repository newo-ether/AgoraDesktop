using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public sealed class WebSearchConfiguration
{
    private readonly DesktopSettingsStore settings;
    private readonly CredentialVault keys;
    public WebSearchPreferences Preferences { get; }

    internal WebSearchConfiguration(DesktopSettingsStore settings, bool system)
    {
        this.settings = settings;
        Preferences = settings.WebSearch;
        // A model provider can have the same name. Never share its vault.
        keys = new(system, "AgoraDesktop.WebSearch.", trim: true);
    }

    public static IReadOnlyList<string> WebProviders { get; } =
        Array.AsReadOnly(new[] { "duckduckgo", "brave", "kagi", "serper", "tavily", "exa", "searxng" });

    public static string WebProviderName(string provider) => provider switch
    {
        "duckduckgo" => "DuckDuckGo", "brave" => "Brave", "kagi" => "Kagi",
        "serper" => "Serper", "tavily" => "Tavily", "searxng" => "SearXNG", _ => "Exa"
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
        return keys.Open(provider, () => revision == settings.WebCredentialVersion);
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
